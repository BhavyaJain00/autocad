using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Drafting;
using RevitCopilot.Core.Learning;
using RevitCopilot.Core.Json;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.Plugin.ViewModels;

/// <summary>State of one tool call row.</summary>
public enum ActivityState
{
    /// <summary>Spinner.</summary>
    Running,

    /// <summary>Green check.</summary>
    Succeeded,

    /// <summary>Red cross.</summary>
    Failed,

    /// <summary>Stopped before it finished.</summary>
    Cancelled,
}

/// <summary>What a "CAD activity" row shows, decided by the tool.</summary>
public enum ActivityKind
{
    /// <summary>Any other tool: a readable title plus the argument summary.</summary>
    Other,

    /// <summary>run_commands: the call's own title and one line per Revit command the AI typed.</summary>
    Commands,

    /// <summary>capture_view: "Looked at the model" (with the picture when it reached the panel).</summary>
    Look,
}

/// <summary>
/// Receives the Revit tool calls the add-in runs for the AI, with their full arguments and results, so the panel can
/// show what is being built ("Created 4 walls" with the call's title), what changed (created / changed / deleted
/// elements, Revit's warnings) and what the AI looked at (the capture_view picture). The CLIs only stream short summaries
/// of the arguments and results (ToolCallStarted.Summary, ToolCallFinished.Summary), so these details can only come from
/// the add-in. Implemented by <see cref="ChatViewModel"/>; call it from any thread: it returns at once and never throws.
/// Calls made while no panel turn is running (other MCP clients) are ignored.
/// </summary>
public interface IToolActivitySink
{
    /// <summary>A Revit tool call is about to run.</summary>
    /// <param name="toolName">Bare tool name ("create_elements").</param>
    /// <param name="arguments">The call's arguments as received (the panel keeps its own copy).</param>
    void OnToolCallStarting(string toolName, JsonObject? arguments);

    /// <summary>A Revit tool call finished (also when it failed or was rejected).</summary>
    /// <param name="toolName">Bare tool name.</param>
    /// <param name="arguments">The call's arguments (they pair the result with its start).</param>
    /// <param name="result">The result returned to the AI, images included.</param>
    void OnToolCallFinished(string toolName, JsonObject? arguments, ToolResult result);
}

/// <summary>How one typed command ended, when the plug-in reported it.</summary>
public enum CommandStepState
{
    /// <summary>No outcome known (not reported yet): a command-prompt marker.</summary>
    Unknown,

    /// <summary>The command finished.</summary>
    Done,

    /// <summary>The command needed attention: left waiting (Esc pressed), cancelled, or inputs rejected / not typed.</summary>
    Warning,

    /// <summary>The command failed.</summary>
    Failed,

    /// <summary>The command was not started because the call stopped earlier.</summary>
    NotRun,
}

/// <summary>One Revit command of a run_commands call, as typed into the command line.</summary>
public sealed class CommandStepItem : ObservableObject
{
    private string _command;
    private string? _requested;
    private CommandStepState _state;
    private string? _problem;
    private string? _autoFixed;

    /// <summary>Creates the step.</summary>
    /// <param name="number">1-based position in the call.</param>
    /// <param name="command">Command name as asked for ("LINE").</param>
    /// <param name="inputs">Inputs in typing order ("" = Enter).</param>
    /// <param name="note">The AI's note for the step ("plot boundary"), if any.</param>
    public CommandStepItem(int number, string command, IReadOnlyList<string> inputs, string? note)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        Number = number;
        _command = CommandEcho.CommandName(command);
        Inputs = inputs;
        Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
    }

    /// <summary>1-based position in the call.</summary>
    public int Number { get; }

    /// <summary>Command name as typed ("LINE", "-LAYER"): the requested name until the plug-in reports what it typed.</summary>
    public string Command
    {
        get => _command;
        private set
        {
            if (Set(ref _command, value))
            {
                OnPropertiesChanged(nameof(InputsText), nameof(InputsDisplay), nameof(Text), nameof(ToolTip));
            }
        }
    }

    /// <summary>The inputs as typed.</summary>
    public IReadOnlyList<string> Inputs { get; }

    /// <summary>"0,0 -> @30'&lt;0 -> @40'&lt;90" (shortened when long; empty when the command had no inputs).</summary>
    public string InputsText => CommandEcho.FormatInputs(Inputs, Math.Max(24, CommandEcho.DefaultMaxLength - Command.Length - 2));

    /// <summary>What follows the command name on the row: two spaces and <see cref="InputsText"/> (empty without inputs).</summary>
    public string InputsDisplay => InputsText is { Length: > 0 } inputs ? "  " + inputs : string.Empty;

    /// <summary>"LINE  0,0 -> @30'&lt;0 -> @40'&lt;90".</summary>
    public string Text => Command + InputsDisplay;

    /// <summary>The AI's note for this command, or null.</summary>
    public string? Note { get; }

    /// <summary>Tooltip: the full command line (never shortened), the note, what was asked for and any problem.</summary>
    public string ToolTip
    {
        get
        {
            var all = CommandEcho.FormatInputs(Inputs, int.MaxValue);
            var text = new StringBuilder(all.Length == 0 ? Command : Command + "  " + all);
            if (Note is not null)
            {
                text.AppendLine().Append(Note);
            }

            if (_requested is not null)
            {
                text.AppendLine().Append("Asked for ").Append(_requested).Append("; typed the command-line version ").Append(Command).Append('.');
            }

            if (Problem is not null)
            {
                text.AppendLine().Append(Problem);
            }

            if (AutoFixedText is not null)
            {
                text.AppendLine().Append(AutoFixedText);
            }

            return text.ToString();
        }
    }

    /// <summary>Outcome, when reported.</summary>
    public CommandStepState State
    {
        get => _state;
        set
        {
            if (Set(ref _state, value))
            {
                OnPropertiesChanged(nameof(IsUnknown), nameof(IsDone), nameof(IsWarning), nameof(IsFailed), nameof(IsNotRun));
            }
        }
    }

    /// <summary>No outcome known (a neutral command-prompt marker).</summary>
    public bool IsUnknown => State == CommandStepState.Unknown;

    /// <summary>Finished.</summary>
    public bool IsDone => State == CommandStepState.Done;

    /// <summary>Needed attention.</summary>
    public bool IsWarning => State == CommandStepState.Warning;

    /// <summary>Failed.</summary>
    public bool IsFailed => State == CommandStepState.Failed;

    /// <summary>Not started.</summary>
    public bool IsNotRun => State == CommandStepState.NotRun;

    /// <summary>What went wrong, shown under the command, or null.</summary>
    public string? Problem
    {
        get => _problem;
        set
        {
            if (Set(ref _problem, string.IsNullOrWhiteSpace(value) ? null : value.Trim()))
            {
                OnPropertiesChanged(nameof(HasProblem), nameof(ToolTip));
            }
        }
    }

    /// <summary>True when <see cref="Problem"/> is shown.</summary>
    public bool HasProblem => Problem is not null;

    /// <summary>
    /// "Auto-fixed: added the missing Enter" when the copilot repaired this command's inputs (run_commands auto-fix:
    /// dialog version retyped as its '-' version, a missing Enter, feet-inches syntax), or null.
    /// </summary>
    public string? AutoFixedText
    {
        get => _autoFixed;
        private set
        {
            if (Set(ref _autoFixed, value))
            {
                OnPropertiesChanged(nameof(HasAutoFixed), nameof(ToolTip));
            }
        }
    }

    /// <summary>True when <see cref="AutoFixedText"/> is shown.</summary>
    public bool HasAutoFixed => AutoFixedText is not null;

    /// <summary>Shows how the command ended, from the run_commands report.</summary>
    public void ApplyReport(StepReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var typed = CommandEcho.CommandName(report.Command);
        if (!string.IsNullOrWhiteSpace(report.Command) && typed != Command)
        {
            _requested = Command;
            Command = typed;
        }

        var hasInputProblems = report.Rejected is { Count: > 0 } || report.NotTyped is { Count: > 0 };
        State = report.Status switch
        {
            StepStatus.Finished => hasInputProblems ? CommandStepState.Warning : CommandStepState.Done,
            StepStatus.LeftWaiting or StepStatus.Cancelled => CommandStepState.Warning,
            StepStatus.Failed => CommandStepState.Failed,
            StepStatus.NotRun => CommandStepState.NotRun,
            _ => CommandStepState.Unknown,
        };
        Problem = ProblemText(report);
        AutoFixedText = report.AutoFixed is { Count: > 0 } fixes
            ? "Auto-fixed: " + string.Join("; ", fixes.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim().TrimEnd('.'))) + "."
            : null;
        OnPropertyChanged(nameof(ToolTip));
    }

    private static string? ProblemText(StepReport report)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(report.Error))
        {
            parts.Add(Sentence(report.Error));
        }

        if (report.Rejected is { Count: > 0 } rejected)
        {
            var first = rejected[0];
            var more = rejected.Count > 1 ? string.Create(CultureInfo.InvariantCulture, $" (+{rejected.Count - 1} more)") : string.Empty;
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"Input {first.Input} \"{first.Text}\" rejected: {Sentence(first.Message)}{more}"));
        }

        if (report.Status == StepStatus.LeftWaiting)
        {
            parts.Add(string.IsNullOrWhiteSpace(report.WaitingAt)
                ? "Still waiting after its inputs; Esc was pressed."
                : $"Still waiting at \"{report.WaitingAt.Trim()}\"; Esc was pressed.");
        }
        else if (report.Status == StepStatus.Cancelled)
        {
            parts.Add("Cancelled.");
        }

        if (report.NotTyped is { Count: > 0 } notTyped)
        {
            var what = notTyped.Count == 1 ? "1 input was" : string.Create(CultureInfo.InvariantCulture, $"{notTyped.Count} inputs were");
            parts.Add($"{what} not typed ({(report.NotTypedReason ?? "the command had ended").TrimEnd('.')}).");
        }

        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    private static string Sentence(string text)
    {
        var trimmed = text.Trim();
        return trimmed.EndsWith('.') || trimmed.EndsWith('!') || trimmed.EndsWith('?') ? trimmed : trimmed + ".";
    }
}

/// <summary>Formats Revit commands and inputs the way they were typed: "LINE  0,0 -> @30'&lt;0 -> @40'&lt;90".</summary>
public static class CommandEcho
{
    /// <summary>Between two inputs.</summary>
    public const string Separator = " -> ";

    /// <summary>Shown for an input that is only Enter ("").</summary>
    public const string EnterSymbol = "↵";

    /// <summary>Longest step line before the inputs are cut.</summary>
    public const int DefaultMaxLength = 96;

    /// <summary>Command name for display: trimmed and upper case ("line" -> "LINE", "-layer" -> "-LAYER").</summary>
    public static string CommandName(string? command)
    {
        var name = (command ?? string.Empty).Trim();
        return name.Length == 0 ? "?" : name.ToUpperInvariant();
    }

    /// <summary>
    /// Inputs joined with " -> ". An input that is only Enter shows as ↵; the Enters that close the command at the end
    /// are left out ("LINE  0,0 -> @30'&lt;0", not "... -> ↵"). Longer than <paramref name="maxLength"/> characters: the
    /// remaining inputs are counted instead ("0,0 -> @30'&lt;0 -> … +5 more").
    /// </summary>
    public static string FormatInputs(IReadOnlyList<string> inputs, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var count = inputs.Count;
        while (count > 0 && IsEnter(inputs[count - 1]))
        {
            count--;
        }

        if (count == 0)
        {
            return string.Empty;
        }

        var shown = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            shown.Add(Show(inputs[i]));
        }

        var full = string.Join(Separator, shown);
        if (full.Length <= maxLength)
        {
            return full;
        }

        var text = new StringBuilder();
        for (var i = 0; i < shown.Count; i++)
        {
            var left = shown.Count - i - 1;
            var piece = (i == 0 ? string.Empty : Separator) + shown[i];
            var tail = left == 0 ? string.Empty : Separator + More(left);
            if (text.Length + piece.Length + tail.Length <= maxLength)
            {
                text.Append(piece);
                continue;
            }

            if (i == 0)
            {
                // Even the first input does not fit: cut it.
                var suffix = left == 0 ? string.Empty : Separator + More(left);
                var room = Math.Max(4, maxLength - suffix.Length);
                return shown[0][..Math.Min(shown[0].Length, room - 1)] + "…" + suffix;
            }

            return text.Append(Separator).Append(More(shown.Count - i)).ToString();
        }

        return text.ToString();
    }

    private static string More(int count) => string.Create(CultureInfo.InvariantCulture, $"… +{count} more");

    private static bool IsEnter(string? input) => string.IsNullOrWhiteSpace(input);

    private static string Show(string? input) =>
        IsEnter(input)
            ? EnterSymbol
            : input!.Trim().Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' ').Replace('\r', ' ');
}

/// <summary>One "CAD activity" row: a tool call the AI made.</summary>
public sealed class ToolActivityItem : ObservableObject
{
    /// <summary>Commands listed before the "Show n more" link.</summary>
    public const int CollapsedStepCount = 4;

    /// <summary>Warnings listed under a row; further ones are counted.</summary>
    public const int MaxWarnings = 3;

    private readonly ActivityGroupItem _group;
    private readonly DateTime _startedUtc;
    private ActivityState _state = ActivityState.Running;
    private string? _resultSummary;
    private string? _error;
    private bool _isExpanded;
    private bool _showAllSteps;
    private TimeSpan? _duration;
    private string? _callTitle;
    private int? _declaredStepCount;
    private IReadOnlyList<CommandStepItem> _steps = [];
    private string? _outcomeText;
    private string? _learningMessage;
    private IReadOnlyList<string> _warnings = [];
    private ImageSource? _picture;
    private string? _checkpoint;
    private string? _exportFile;

    /// <summary>Creates a running row.</summary>
    /// <param name="group">The group the row belongs to.</param>
    /// <param name="callId">CLI tool-call id.</param>
    /// <param name="name">Bare tool name.</param>
    /// <param name="summary">Argument summary from the CLI.</param>
    /// <param name="server">MCP server name, or null for the CLI's own tools.</param>
    public ToolActivityItem(ActivityGroupItem group, string callId, string name, string summary, string? server)
    {
        _group = group;
        CallId = callId;
        Name = name;
        Summary = summary;
        Server = server;
        Kind = ToolActivityText.KindOf(name);
        if (Kind == ActivityKind.Commands && RunCommandsSummary.TryParse(summary, out var title, out var count))
        {
            _callTitle = title;
            _declaredStepCount = count;
        }
        else if (RevitToolNames.IsBuildCall(name) && RunCommandsSummary.TryParse(summary, out var buildTitle, out _))
        {
            // "title: Outer walls, level: GROUND FLOOR, items: 1 item": the call's own title until the add-in reports it.
            _callTitle = buildTitle;
        }

        _startedUtc = DateTime.UtcNow;
        ToggleCommand = new RelayCommand(() => IsExpanded = !IsExpanded, () => HasDetails);
        ToggleStepsCommand = new RelayCommand(() => ShowAllSteps = !ShowAllSteps);
    }

    /// <summary>CLI tool-call id.</summary>
    public string CallId { get; }

    /// <summary>Bare tool name ("create_elements").</summary>
    public string Name { get; }

    /// <summary>What the row shows for this tool.</summary>
    public ActivityKind Kind { get; }

    /// <summary>
    /// Row title: what the call does, from its arguments once the add-in reported them ("Creating walls" while it runs,
    /// "Created 4 walls" when done, "Tagged rooms, doors and windows", "Looked at FRONT ELEVATION"), else a readable tool
    /// title ("Listed views and sheets"); the CLIs' web tools show their query or site.
    /// </summary>
    public string Title => Kind == ActivityKind.Commands
        ? _callTitle ?? "Revit commands"
        : ToolActivityText.WebTitle(Name, Summary, State) ?? ToolActivityText.Title(Name, State, Arguments);

    /// <summary>
    /// Muted text after the title: the call's own title for build calls ("Outer walls"), nothing for capture_view and
    /// web tools, else the argument summary.
    /// </summary>
    public string SubtitleText => Kind switch
    {
        ActivityKind.Commands => StepCountText ?? string.Empty,
        ActivityKind.Look => string.Empty,
        _ when ToolActivityText.IsWebTool(Name) => string.Empty,
        _ when IsBuild => _callTitle ?? Summary,
        _ => Summary,
    };

    /// <summary>True for a call that builds a stage of the model (create_elements, add_dimensions, create_views ...).</summary>
    public bool IsBuild => RevitToolNames.IsBuildCall(Name);

    /// <summary>The call's own title ("Outer walls"), from its arguments or the CLI's summary; null when it has none.</summary>
    public string? CallTitle => _callTitle;

    /// <summary>"1 command" / "4 commands" for run_commands (null when the count is not known).</summary>
    public string? StepCountText
    {
        get
        {
            var count = _steps.Count > 0 ? _steps.Count : _declaredStepCount;
            return count switch
            {
                null => null,
                1 => "1 command",
                _ => string.Create(CultureInfo.InvariantCulture, $"{count} commands"),
            };
        }
    }

    /// <summary>Argument summary from the CLI.</summary>
    public string Summary { get; }

    /// <summary>True when there is an argument summary.</summary>
    public bool HasSummary => !string.IsNullOrWhiteSpace(Summary);

    /// <summary>MCP server name, or null for the CLI's own tools.</summary>
    public string? Server { get; }

    /// <summary>True for Revit tools (served by the Revit MCP server), false for the CLI's own tools.</summary>
    public bool IsRevitTool => Server is not null;

    /// <summary>Current state.</summary>
    public ActivityState State
    {
        get => _state;
        private set
        {
            if (Set(ref _state, value))
            {
                OnPropertiesChanged(nameof(IsRunning), nameof(IsSucceeded), nameof(IsFailed), nameof(IsCancelled), nameof(Title), nameof(ShowResultLine));
                _group.Refresh();
            }
        }
    }

    /// <summary>True while running (spinner).</summary>
    public bool IsRunning => State == ActivityState.Running;

    /// <summary>True when it succeeded (check).</summary>
    public bool IsSucceeded => State == ActivityState.Succeeded;

    /// <summary>True when it failed (cross).</summary>
    public bool IsFailed => State == ActivityState.Failed;

    /// <summary>True when stopped before finishing.</summary>
    public bool IsCancelled => State == ActivityState.Cancelled;

    /// <summary>Result summary from the CLI (for the learning tools the plug-in's message, when it reported one).</summary>
    public string? ResultSummary
    {
        get => _learningMessage ?? _resultSummary;
        private set => Set(ref _resultSummary, value);
    }

    /// <summary>
    /// True when the CLI's result summary is shown under a build or capture_view row ("Created 4 walls."). Hidden once
    /// the add-in reported the full result (counts and warnings say more) and for other tools (it is in the details).
    /// The learning tools always show it ("Remembered: walls are 9\" thick").
    /// </summary>
    public bool ShowResultLine =>
        IsSucceeded
        && (ToolActivityText.IsLearning(Name) || ((Kind != ActivityKind.Other || IsBuild) && !HasResultDetails))
        && !string.IsNullOrWhiteSpace(ResultSummary);

    /// <summary>Error text when it failed.</summary>
    public string? Error
    {
        get => _error;
        private set
        {
            if (Set(ref _error, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    /// <summary>True when an error is shown under the row.</summary>
    public bool HasError => !string.IsNullOrWhiteSpace(Error);

    /// <summary>Elapsed time once finished (hidden for instant calls, whose timing the CLI did not stream).</summary>
    public string DurationText => _duration is { TotalSeconds: >= 0.1 } d ? ToolNames.FormatDuration(d) : string.Empty;

    /// <summary>The commands of a run_commands call (empty until the plug-in reported the call).</summary>
    public IReadOnlyList<CommandStepItem> Steps => _steps;

    /// <summary>True when commands are listed.</summary>
    public bool HasSteps => _steps.Count > 0;

    /// <summary>The commands shown: the first <see cref="CollapsedStepCount"/>, or all after "Show more".</summary>
    public IReadOnlyList<CommandStepItem> VisibleSteps =>
        ShowAllSteps || _steps.Count <= CollapsedStepCount ? _steps : [.. _steps.Take(CollapsedStepCount)];

    /// <summary>True when some commands are hidden behind "Show n more".</summary>
    public bool HasHiddenSteps => _steps.Count > CollapsedStepCount;

    /// <summary>"Show 3 more" / "Show fewer".</summary>
    public string MoreStepsText => ShowAllSteps
        ? "Show fewer"
        : string.Create(CultureInfo.InvariantCulture, $"Show {_steps.Count - CollapsedStepCount} more");

    /// <summary>True when every command is listed.</summary>
    public bool ShowAllSteps
    {
        get => _showAllSteps;
        set
        {
            if (Set(ref _showAllSteps, value))
            {
                OnPropertiesChanged(nameof(VisibleSteps), nameof(MoreStepsText));
            }
        }
    }

    /// <summary>"4 created · 1 deleted" from the add-in's result, or null.</summary>
    public string? OutcomeText
    {
        get => _outcomeText;
        private set
        {
            if (Set(ref _outcomeText, value))
            {
                OnPropertyChanged(nameof(HasOutcome));
            }
        }
    }

    /// <summary>True when <see cref="OutcomeText"/> is shown.</summary>
    public bool HasOutcome => OutcomeText is not null;

    /// <summary>Revit warnings and tool notes from the plug-in's result (at most <see cref="MaxWarnings"/> plus a count).</summary>
    public IReadOnlyList<string> Warnings
    {
        get => _warnings;
        private set
        {
            _warnings = value;
            OnPropertiesChanged(nameof(Warnings), nameof(HasWarnings));
        }
    }

    /// <summary>True when warnings are listed.</summary>
    public bool HasWarnings => _warnings.Count > 0;

    /// <summary>The picture capture_view returned, when it reached the panel (null otherwise).</summary>
    public ImageSource? Picture
    {
        get => _picture;
        private set
        {
            if (Set(ref _picture, value))
            {
                OnPropertyChanged(nameof(HasPicture));
            }
        }
    }

    /// <summary>True when the picture is shown.</summary>
    public bool HasPicture => Picture is not null;

    /// <summary>
    /// "Checkpoint 'before Outer walls' saved first (the AI can go back to it)": the checkpoint a call reported it made
    /// before changing the model, or null.
    /// </summary>
    public string? CheckpointText => _checkpoint is null ? null : $"Checkpoint '{_checkpoint}' saved first (the AI can go back to it).";

    /// <summary>True when <see cref="CheckpointText"/> is shown.</summary>
    public bool HasCheckpoint => _checkpoint is not null;

    /// <summary>The PNG export_view_png wrote (full path, from its result data), or null.</summary>
    public string? ExportFile
    {
        get => _exportFile;
        private set
        {
            if (Set(ref _exportFile, value))
            {
                OnPropertiesChanged(nameof(HasExportFile), nameof(ExportFileName));
            }
        }
    }

    /// <summary>True when the "Open exports folder" link is shown.</summary>
    public bool HasExportFile => ExportFile is not null;

    /// <summary>The exported picture's file name ("House-front_20261120-101500.png").</summary>
    public string ExportFileName => ExportFile is { } file ? Path.GetFileName(file) : string.Empty;

    /// <summary>The call's full arguments, once the plug-in reported them (a private copy).</summary>
    public JsonObject? Arguments { get; private set; }

    /// <summary>True once the plug-in reported the call's arguments.</summary>
    public bool HasCallDetails { get; private set; }

    /// <summary>True once the plug-in reported the call's result.</summary>
    public bool HasResultDetails { get; private set; }

    /// <summary>True when the row can be expanded.</summary>
    public bool HasDetails => HasSummary || !string.IsNullOrWhiteSpace(ResultSummary);

    /// <summary>True when the details are shown.</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set => Set(ref _isExpanded, value);
    }

    /// <summary>Text shown when expanded.</summary>
    public string DetailsText
    {
        get
        {
            var text = new StringBuilder();
            if (HasSummary)
            {
                text.Append("Input: ").Append(Summary);
            }

            if (!string.IsNullOrWhiteSpace(ResultSummary))
            {
                if (text.Length > 0)
                {
                    text.AppendLine();
                }

                text.Append("Result: ").Append(ResultSummary);
            }

            if (text.Length > 0)
            {
                text.AppendLine();
            }

            text.Append("Tool: ").Append(Server is null ? Name : $"{Server} / {Name}");
            return text.ToString();
        }
    }

    /// <summary>Expands/collapses the details.</summary>
    public RelayCommand ToggleCommand { get; }

    /// <summary>Shows all commands / the first few.</summary>
    public RelayCommand ToggleStepsCommand { get; }

    /// <summary>Marks the call finished (from the CLI's stream).</summary>
    public void Finish(bool success, string summary, string? error)
    {
        _duration = DateTime.UtcNow - _startedUtc;
        ResultSummary = string.IsNullOrWhiteSpace(summary) ? null : summary;
        Error = success ? null : (string.IsNullOrWhiteSpace(error) ? (string.IsNullOrWhiteSpace(summary) ? "The tool failed." : summary) : error);
        State = success ? ActivityState.Succeeded : ActivityState.Failed;
        OnPropertiesChanged(nameof(DurationText), nameof(HasDetails), nameof(DetailsText), nameof(ShowResultLine));
        ToggleCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Marks a still-running call as stopped.</summary>
    public void Cancel()
    {
        if (State == ActivityState.Running)
        {
            _duration = DateTime.UtcNow - _startedUtc;
            State = ActivityState.Cancelled;
            OnPropertyChanged(nameof(DurationText));
        }
    }

    /// <summary>
    /// Shows the call's full arguments reported by the add-in: the row title then says what is built ("Creating walls"),
    /// the subtitle the call's own title ("Outer walls").
    /// </summary>
    public void ApplyArguments(JsonObject? arguments)
    {
        Arguments = arguments;
        HasCallDetails = true;
        if (Kind == ActivityKind.Commands)
        {
            if (RunCommandsArguments.Title(arguments) is { } title)
            {
                _callTitle = title;
            }

            _steps = RunCommandsArguments.Steps(arguments);
            OnPropertiesChanged(nameof(Title), nameof(Steps), nameof(HasSteps), nameof(VisibleSteps), nameof(HasHiddenSteps), nameof(MoreStepsText), nameof(StepCountText), nameof(SubtitleText));
            return;
        }

        if (IsBuild)
        {
            _callTitle = RunCommandsArguments.Title(arguments) ?? _callTitle;
        }

        OnPropertiesChanged(nameof(Title), nameof(SubtitleText), nameof(CallTitle));
    }

    /// <summary>
    /// Shows the result reported by the add-in: the created / changed / deleted counts, Revit's warnings, the checkpoint
    /// made first, capture_view's picture and export_view_png's file.
    /// </summary>
    public void ApplyResult(ToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        HasResultDetails = true;
        if (ToolActivityText.IsLearning(Name) && !string.IsNullOrWhiteSpace(result.Message))
        {
            _learningMessage = result.Message.Trim();
            OnPropertiesChanged(nameof(ResultSummary), nameof(HasDetails), nameof(DetailsText));
        }

        var warnings = new List<string>();
        var report = Kind == ActivityKind.Commands ? RunCommandsResult.TryRead(result.Data) : null;
        if (report is not null)
        {
            ApplyReport(report);
            OutcomeText = ToolActivityText.Outcome(report.CreatedCount, report.ModifiedCount, report.ErasedCount);
            if (report.Outcome != RunOutcome.Completed && !string.IsNullOrWhiteSpace(report.StoppedReason))
            {
                warnings.Add(report.StoppedReason);
            }

            warnings.AddRange(report.Warnings ?? []);
            if (!string.IsNullOrWhiteSpace(report.Checkpoint) && !string.Equals(_checkpoint, report.Checkpoint.Trim(), StringComparison.Ordinal))
            {
                _checkpoint = report.Checkpoint.Trim();
                OnPropertiesChanged(nameof(CheckpointText), nameof(HasCheckpoint));
            }
        }
        else
        {
            OutcomeText = ToolActivityText.Outcome(result);
        }

        if (result.Success && string.Equals(Name, RevitToolNames.ExportViewPng, StringComparison.Ordinal))
        {
            ExportFile = ExportedFile(result.Data);
        }

        if (report is null && CheckpointOf(result.Data) is { } checkpoint && !string.Equals(_checkpoint, checkpoint, StringComparison.Ordinal))
        {
            _checkpoint = checkpoint;
            OnPropertiesChanged(nameof(CheckpointText), nameof(HasCheckpoint));
        }

        warnings.AddRange(result.Warnings);
        var distinct = warnings.Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => w.Trim()).Distinct(StringComparer.Ordinal).ToList();
        Warnings = distinct.Count <= MaxWarnings
            ? distinct
            : [.. distinct.Take(MaxWarnings), string.Create(CultureInfo.InvariantCulture, $"{distinct.Count - MaxWarnings} more warnings")];
        if (result.Images.Count > 0)
        {
            Picture = ActivityPicture.Decode(result.Images);
            PictureImage = result.Images.FirstOrDefault(i => i.Validate() is null);
        }

        OnPropertyChanged(nameof(ShowResultLine));
    }

    /// <summary>The picture as the tool returned it (the web panel loads these bytes), or null.</summary>
    public ToolImage? PictureImage { get; private set; }

    // A checkpoint a call made before changing the model: data.checkpoint as text, or as { name } (null otherwise).
    private static string? CheckpointOf(JsonNode? data)
    {
        try
        {
            var node = data is JsonObject json ? json["checkpoint"] : null;
            var text = node switch
            {
                JsonValue value when value.TryGetValue<string>(out var name) => name,
                JsonObject checkpoint when checkpoint["name"] is JsonValue name && name.TryGetValue<string>(out var named) => named,
                _ => null,
            };
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static string? ExportedFile(JsonNode? data)
    {
        try
        {
            return data is JsonObject json && json["file"] is JsonValue value && value.TryGetValue<string>(out var file) && Path.IsPathFullyQualified(file)
                ? file
                : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private void ApplyReport(RunCommandsReport report)
    {
        if (_steps.Count == 0 && report.Steps.Count > 0)
        {
            // No arguments were reported: list the commands from the report (their inputs are unknown here).
            _steps = [.. report.Steps.Select(s => new CommandStepItem(s.Step, s.Requested ?? s.Command, [], s.Note))];
            if (_callTitle is null && !string.IsNullOrWhiteSpace(report.Title))
            {
                _callTitle = report.Title.Trim();
            }

            OnPropertiesChanged(nameof(Title), nameof(Steps), nameof(HasSteps), nameof(VisibleSteps), nameof(HasHiddenSteps), nameof(MoreStepsText), nameof(StepCountText), nameof(SubtitleText));
        }

        foreach (var stepReport in report.Steps)
        {
            _steps.FirstOrDefault(s => s.Number == stepReport.Step)?.ApplyReport(stepReport);
        }
    }
}

/// <summary>A "CAD activity" group: consecutive tool calls between assistant messages.</summary>
public sealed class ActivityGroupItem : ChatItem
{
    private bool _isExpanded = true;

    /// <summary>Creates an empty group.</summary>
    public ActivityGroupItem()
    {
        ToggleCommand = new RelayCommand(() => IsExpanded = !IsExpanded);
    }

    /// <summary>Rows, in call order.</summary>
    public ObservableCollection<ToolActivityItem> Rows { get; } = [];

    /// <summary>True once assistant text followed this group (new calls start a new group).</summary>
    public bool IsClosed { get; set; }

    /// <summary>True when rows are shown.</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set => Set(ref _isExpanded, value);
    }

    /// <summary>True while any row runs.</summary>
    public bool HasRunning => Rows.Any(r => r.IsRunning);

    /// <summary>True when any row failed.</summary>
    public bool HasFailures => Rows.Any(r => r.IsFailed);

    /// <summary>Right-hand count text ("3 actions", "3 actions · 1 failed").</summary>
    public string CountText
    {
        get
        {
            var total = Rows.Count;
            var failed = Rows.Count(r => r.IsFailed);
            var text = total == 1 ? "1 action" : string.Create(CultureInfo.InvariantCulture, $"{total} actions");
            return failed > 0 ? string.Create(CultureInfo.InvariantCulture, $"{text} · {failed} failed") : text;
        }
    }

    /// <summary>Expands/collapses the rows.</summary>
    public RelayCommand ToggleCommand { get; }

    /// <summary>Adds a row.</summary>
    public ToolActivityItem Add(string callId, string name, string summary, string? server)
    {
        var row = new ToolActivityItem(this, callId, name, summary, server);
        Rows.Add(row);
        Refresh();
        return row;
    }

    /// <summary>Recomputes the summary properties.</summary>
    public void Refresh() => OnPropertiesChanged(nameof(HasRunning), nameof(HasFailures), nameof(CountText));
}

/// <summary>Titles and outcome texts of "CAD activity" rows.</summary>
public static partial class ToolActivityText
{
    /// <summary>Name of the tool that returns a picture of a view.</summary>
    public const string CaptureView = RevitToolNames.CaptureView;

    // (running, done, plain) titles of the Revit tools; plain is used for failed or stopped calls.
    private static readonly Dictionary<string, (string Running, string Done, string Plain)> Titles = new(StringComparer.Ordinal)
    {
        [CaptureView] = ("Looking at the model", "Looked at the model", "Look at the model"),
        [RevitToolNames.GetModelInfo] = ("Reading the model info", "Read the model info", "Read the model info"),
        [RevitToolNames.ListElements] = ("Listing elements", "Listed elements", "List elements"),
        [RevitToolNames.GetElement] = ("Reading an element", "Read an element", "Read an element"),
        [RevitToolNames.ListTypes] = ("Listing types", "Listed types", "List types"),
        [RevitToolNames.ListViews] = ("Listing views and sheets", "Listed views and sheets", "List views and sheets"),
        ["pick_point"] = ("Waiting for your click in Revit", "Got your click", "Ask you to click a point"),
        [RevitToolNames.GetSelection] = ("Reading your selection", "Read your selection", "Read your selection"),
        ["select_elements"] = ("Selecting elements to show you", "Selected elements to show you", "Select elements to show you"),
        [RevitToolNames.CreateElements] = ("Creating elements", "Created elements", "Create elements"),
        [RevitToolNames.ModifyElements] = ("Changing elements", "Changed elements", "Change elements"),
        [RevitToolNames.SetParameters] = ("Setting parameters", "Set parameters", "Set parameters"),
        [RevitToolNames.CreateTypes] = ("Creating types", "Created types", "Create types"),
        [RevitToolNames.DeleteElements] = ("Deleting elements", "Deleted elements", "Delete elements"),
        [RevitToolNames.Undo] = ("Undoing", "Undid the last step", "Undo"),
        ["create_checkpoint"] = ("Saving a checkpoint", "Saved a checkpoint", "Save a checkpoint"),
        ["list_checkpoints"] = ("Listing checkpoints", "Listed checkpoints", "List checkpoints"),
        ["restore_checkpoint"] = ("Going back to a checkpoint", "Went back to a checkpoint", "Go back to a checkpoint"),
        ["get_resume_info"] = ("Checking the unfinished job", "Checked the unfinished job", "Check the unfinished job"),
        [RevitToolNames.CreateViews] = ("Creating views", "Created views", "Create views"),
        ["set_active_view"] = ("Opening a view", "Opened the view", "Open a view"),
        [RevitToolNames.SetViewProperties] = ("Setting up the view", "Set up the view", "Set up the view"),
        [RevitToolNames.AddDimensions] = ("Adding dimensions", "Added dimensions", "Add dimensions"),
        [RevitToolNames.TagElements] = ("Tagging elements", "Tagged elements", "Tag elements"),
        [RevitToolNames.CreateSheets] = ("Creating sheets", "Created sheets", "Create sheets"),
        ["plan_drawing_set"] = ("Planning the drawing set", "Planned the drawing set", "Plan the drawing set"),
        [RevitToolNames.CreateDrawingSet] = ("Creating the drawing set", "Created the drawing set", "Create the drawing set"),
        [RevitToolNames.ExportPdf] = ("Exporting the PDF", "Exported the PDF", "Export the PDF"),
        ["validate_plan"] = ("Checking the plan", "Checked the plan", "Check the plan"),
        ["check_model"] = ("Checking the model against the plan", "Checked the model against the plan", "Check the model against the plan"),
        [RevitToolNames.SetupProject] = ("Setting up the project", "Set up the project", "Set up the project"),
        [RevitToolNames.LoadFamily] = ("Loading a family", "Loaded a family", "Load a family"),
        [RevitToolNames.PlaceServicesLegend] = ("Placing the services legend", "Placed the services legend", "Place the services legend"),
        [RevitToolNames.SetPresentationStyle] = ("Styling the presentation view", "Styled the presentation view", "Style the presentation view"),
        [RevitToolNames.ExportViewPng] = ("Exporting a picture", "Exported a picture", "Export a picture"),
        ["revit_status"] = ("Checking the Revit connection", "Checked the Revit connection", "Check the Revit connection"),
        [KnowledgeTools.RecallKnowledge] = ("Checking what I've learned", "Checked what I've learned", "Check what I've learned"),
        [KnowledgeTools.RememberRule] = ("Remembering your rule", "Remembered your rule", "Remember your rule"),
        [KnowledgeTools.SaveRecipe] = ("Saving a recipe", "Saved a recipe", "Save a recipe"),
        [KnowledgeTools.SaveLesson] = ("Saving a lesson", "Saved a lesson", "Save a lesson"),
        [KnowledgeTools.Forget] = ("Forgetting an item", "Forgot an item", "Forget an item"),
        [KnowledgeTools.LearnStyleFromModel] = ("Learning your style from this model", "Learned your style from this model", "Learn your style from this model"),
        [KnowledgeTools.ListRecordings] = ("Looking for your recordings", "Looked at your recordings", "Look at your recordings"),
        [KnowledgeTools.ReadRecording] = ("Reading your recording", "Read your recording", "Read your recording"),
    };

    // create_elements item type -> (one, many).
    private static readonly Dictionary<string, (string One, string Many)> ElementNouns = new(StringComparer.Ordinal)
    {
        ["level"] = ("level", "levels"),
        ["grid"] = ("grid line", "grid lines"),
        ["wall"] = ("wall", "walls"),
        ["walls"] = ("wall", "walls"),
        ["floor"] = ("floor", "floors"),
        ["ceiling"] = ("ceiling", "ceilings"),
        ["roof"] = ("roof", "roofs"),
        ["door"] = ("door", "doors"),
        ["window"] = ("window", "windows"),
        ["opening"] = ("opening", "openings"),
        ["room"] = ("room", "rooms"),
        ["room_separator"] = ("room separation line", "room separation lines"),
        ["column"] = ("column", "columns"),
        ["beam"] = ("beam", "beams"),
        ["stair"] = ("stair", "stairs"),
        ["component"] = ("component", "components"),
        ["model_line"] = ("model line", "model lines"),
        ["detail_line"] = ("detail line", "detail lines"),
        ["text_note"] = ("text note", "text notes"),
    };

    // create_views kind -> (one, many).
    private static readonly Dictionary<string, (string One, string Many)> ViewNouns = new(StringComparer.Ordinal)
    {
        ["floor_plan"] = ("floor plan", "floor plans"),
        ["plan"] = ("floor plan", "floor plans"),
        ["ceiling_plan"] = ("ceiling plan", "ceiling plans"),
        ["site_plan"] = ("site plan", "site plans"),
        ["area_plan"] = ("area plan", "area plans"),
        ["elevation"] = ("elevation", "elevations"),
        ["section"] = ("section", "sections"),
        ["callout"] = ("callout", "callouts"),
        ["3d"] = ("3D view", "3D views"),
        ["drafting"] = ("drafting view", "drafting views"),
        ["legend"] = ("legend", "legends"),
        ["schedule"] = ("schedule", "schedules"),
        ["layout"] = ("layout plan", "layout plans"),
    };

    // modify_elements op -> (running, done, plain) verbs.
    private static readonly Dictionary<string, (string Running, string Done, string Plain)> ModifyVerbs = new(StringComparer.Ordinal)
    {
        ["move"] = ("Moving", "Moved", "Move"),
        ["copy"] = ("Copying", "Copied", "Copy"),
        ["rotate"] = ("Rotating", "Rotated", "Rotate"),
        ["mirror"] = ("Mirroring", "Mirrored", "Mirror"),
        ["change_type"] = ("Changing the type of", "Changed the type of", "Change the type of"),
        ["flip_hand"] = ("Flipping", "Flipped", "Flip"),
        ["flip_facing"] = ("Flipping", "Flipped", "Flip"),
        ["join"] = ("Joining", "Joined", "Join"),
        ["unjoin"] = ("Unjoining", "Unjoined", "Unjoin"),
        ["attach_top"] = ("Attaching the top of", "Attached the top of", "Attach the top of"),
        ["detach_top"] = ("Detaching the top of", "Detached the top of", "Detach the top of"),
    };

    /// <summary>The CLIs' web search tools (Claude Code, Codex, Gemini CLI).</summary>
    public static bool IsWebSearch(string name) => name is "WebSearch" or "web_search" or "google_web_search";

    /// <summary>The CLIs' read-a-web-page tools (Claude Code, Gemini CLI).</summary>
    public static bool IsWebFetch(string name) => name is "WebFetch" or "web_fetch";

    /// <summary>True for any of the CLIs' web tools (Web research).</summary>
    public static bool IsWebTool(string name) => IsWebSearch(name) || IsWebFetch(name);

    /// <summary>
    /// Title of a web tool row: "Searching the web: 30x50 east facing plan" / "Searched the web: ..." and "Reading
    /// houseplans.com" / "Read houseplans.com", from the CLI's argument summary. Null for other tools.
    /// </summary>
    public static string? WebTitle(string name, string? summary, ActivityState state)
    {
        if (IsWebSearch(name))
        {
            var query = WebQuery(summary);
            var verb = state switch
            {
                ActivityState.Running => "Searching the web",
                ActivityState.Succeeded => "Searched the web",
                _ => "Search the web",
            };
            return query is null ? verb : $"{verb}: {query}";
        }

        if (IsWebFetch(name))
        {
            var site = WebSite(summary) ?? "a web page";
            return state switch
            {
                ActivityState.Running => "Reading " + site,
                ActivityState.Succeeded => "Read " + site,
                _ => "Read " + site,
            };
        }

        return null;
    }

    // "query: 30x50 east facing plan, allowed_domains: 1 item" (Claude / Gemini) or the bare query (Codex).
    private static string? WebQuery(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            return null;
        }

        var match = WebQueryPattern().Match(summary);
        var query = (match.Success ? match.Groups[1].Value : summary).Trim();
        return query.Length == 0 ? null : query;
    }

    // The host of the first http(s) address in the summary, without "www.".
    private static string? WebSite(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            return null;
        }

        var match = WebHostPattern().Match(summary);
        if (!match.Success)
        {
            return null;
        }

        var host = match.Groups[1].Value.TrimEnd('.', '…');
        return host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
    }

    [GeneratedRegex(@"^\s*query:\s*(.*?)(?:,\s*[a-z_]+:\s.*)?$", RegexOptions.Singleline)]
    private static partial Regex WebQueryPattern();

    [GeneratedRegex(@"https?://([^/\s,?#…]+)", RegexOptions.IgnoreCase)]
    private static partial Regex WebHostPattern();

    /// <summary>True for the learning tools (their result message is shown under the row).</summary>
    public static bool IsLearning(string name) => name is KnowledgeTools.RecallKnowledge or KnowledgeTools.RememberRule
        or KnowledgeTools.SaveRecipe or KnowledgeTools.SaveLesson or KnowledgeTools.Forget or KnowledgeTools.LearnStyleFromModel
        or KnowledgeTools.ListRecordings or KnowledgeTools.ReadRecording;

    /// <summary>The row kind for a tool.</summary>
    public static ActivityKind KindOf(string name) => name switch
    {
        DraftingTools.RunCommands => ActivityKind.Commands,
        CaptureView => ActivityKind.Look,
        _ => ActivityKind.Other,
    };

    /// <summary>True when the tool has its own panel title (a Revit, bridge or learning tool).</summary>
    public static bool IsKnown(string name) => name is not null && Titles.ContainsKey(name);

    /// <summary>
    /// Title of a tool call from its arguments when they say more than the tool's name: "Creating walls" / "Created 4
    /// walls" (create_elements items), "Created 4 elevations" (create_views), "Added 6 dimension strings", "Tagged rooms,
    /// doors and windows", "Moved 3 elements", "Deleted 2 elements", "Listed walls", "Looked at FRONT ELEVATION"; else
    /// <see cref="Title(string, ActivityState)"/>.
    /// </summary>
    public static string Title(string name, ActivityState state, JsonObject? arguments)
    {
        if (arguments is not null)
        {
            try
            {
                if (ArgumentTitle(name, state, arguments) is { } title)
                {
                    return title;
                }
            }
            catch (InvalidOperationException)
            {
                // Arguments of an unexpected shape: the plain title.
            }
        }

        return Title(name, state);
    }

    /// <summary>Readable title of a tool call in a state ("Looking at the model" / "Looked at the model").</summary>
    public static string Title(string name, ActivityState state)
    {
        if (!Titles.TryGetValue(name, out var titles))
        {
            return ToolNames.Humanize(name);
        }

        return state switch
        {
            ActivityState.Running => titles.Running,
            ActivityState.Succeeded => titles.Done,
            _ => titles.Plain,
        };
    }

    /// <summary>Outcome of a result from its created / modified / deleted ids (see <see cref="Outcome(int, int, int)"/>).</summary>
    public static string? Outcome(ToolResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return Outcome(result.CreatedIds.Count, result.ModifiedIds.Count, result.DeletedIds.Count);
    }

    /// <summary>"4 created · 2 changed · 1 deleted" (zero counts left out), or null when nothing changed.</summary>
    public static string? Outcome(int created, int modified, int erased)
    {
        var parts = new List<string>(3);
        if (created > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{created} created"));
        }

        if (modified > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{modified} changed"));
        }

        if (erased > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{erased} deleted"));
        }

        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    private static string? ArgumentTitle(string name, ActivityState state, JsonObject arguments)
    {
        switch (name)
        {
            case RevitToolNames.CreateElements:
                return CountedTitle(state, ("Creating", "Created", "Create"), ElementsOf(arguments["items"] as JsonArray));
            case RevitToolNames.CreateViews:
                return CountedTitle(state, ("Creating", "Created", "Create"), ViewsOf(arguments["items"] as JsonArray));
            case RevitToolNames.CreateSheets:
                return CountedTitle(state, ("Creating", "Created", "Create"), Counted(arguments["sheets"] as JsonArray, ("sheet", "sheets")));
            case RevitToolNames.CreateTypes:
                return CountedTitle(state, ("Creating", "Created", "Create"), Counted(arguments["items"] as JsonArray, ("type", "types")));
            case RevitToolNames.AddDimensions:
                return CountedTitle(state, ("Adding", "Added", "Add"), Counted(arguments["items"] as JsonArray, ("dimension string", "dimension strings")));
            case RevitToolNames.SetParameters:
                return Counted(arguments["items"] as JsonArray, ("element", "elements")) is { } changed
                    ? Verb(state, ("Setting parameters of", "Set parameters of", "Set parameters of")) + " " + CountText(changed)
                    : null;
            case RevitToolNames.DeleteElements:
                return Counted(arguments["ids"] as JsonArray, ("element", "elements")) is { } deleted
                    ? Verb(state, ("Deleting", "Deleted", "Delete")) + " " + CountText(deleted)
                    : null;
            case RevitToolNames.ModifyElements:
                return ModifyTitle(state, arguments["operations"] as JsonArray);
            case RevitToolNames.TagElements:
                return Words(arguments["categories"] as JsonArray) is { } categories
                    ? Verb(state, ("Tagging", "Tagged", "Tag")) + " " + categories
                    : null;
            case RevitToolNames.ListElements:
                return Category(arguments["category"]) is { } listed
                    ? Verb(state, ("Listing", "Listed", "List")) + " " + listed
                    : null;
            case RevitToolNames.ListTypes:
                return Category(arguments["category"]) is { } typed
                    ? Verb(state, ("Listing", "Listed", "List")) + " " + Singular(typed) + " types"
                    : null;
            case RevitToolNames.Undo:
                return arguments["count"] is JsonValue undo && undo.TryGetValue<int>(out var steps) && steps > 1
                    ? Verb(state, ("Undoing the last", "Undid the last", "Undo the last")) + string.Create(CultureInfo.InvariantCulture, $" {steps} steps")
                    : null;
            case CaptureView:
                return ViewName(arguments["view"]) is { } view
                    ? Verb(state, ("Looking at", "Looked at", "Look at")) + " " + view
                    : null;
            default:
                return null;
        }
    }

    private static string Verb(ActivityState state, (string Running, string Done, string Plain) verbs) => state switch
    {
        ActivityState.Running => verbs.Running,
        ActivityState.Succeeded => verbs.Done,
        _ => verbs.Plain,
    };

    // "Creating walls" / "Creating a wall" while running, "Created 4 walls" when done, "Create walls" otherwise.
    private static string? CountedTitle(ActivityState state, (string Running, string Done, string Plain) verbs, (int Count, string One, string Many)? what)
    {
        if (what is not { } counted)
        {
            return null;
        }

        return state == ActivityState.Succeeded
            ? verbs.Done + " " + CountText(counted)
            : Verb(state, verbs) + " " + (counted.Count == 1 ? Article(counted.One) : counted.Many);
    }

    private static string CountText((int Count, string One, string Many) counted) =>
        string.Create(CultureInfo.InvariantCulture, $"{counted.Count} {(counted.Count == 1 ? counted.One : counted.Many)}");

    private static string Article(string noun) =>
        ("aeiou".Contains(char.ToLowerInvariant(noun[0]), StringComparison.Ordinal) ? "an " : "a ") + noun;

    private static (int Count, string One, string Many)? Counted(JsonArray? items, (string One, string Many) noun) =>
        items is { Count: > 0 } ? (items.Count, noun.One, noun.Many) : null;

    // What create_elements makes: one noun ("4 walls"), two ("3 doors and windows"), or "elements".
    private static (int Count, string One, string Many)? ElementsOf(JsonArray? items)
    {
        if (items is not { Count: > 0 })
        {
            return null;
        }

        var count = 0;
        var nouns = new List<(string One, string Many)>();
        foreach (var item in items.OfType<JsonObject>())
        {
            var type = CopilotJson.TryGetString(item["type"])?.Trim().ToLowerInvariant() ?? string.Empty;
            var noun = ElementNouns.TryGetValue(type, out var known) ? known : ("element", "elements");
            if (!nouns.Contains(noun))
            {
                nouns.Add(noun);
            }

            count += type == "walls" && item["points"] is JsonArray points && points.Count >= 2
                ? points.Count - 1 + (item["closed"] is JsonValue closed && closed.TryGetValue<bool>(out var isClosed) && isClosed && points.Count > 2 ? 1 : 0)
                : 1;
        }

        return nouns.Count switch
        {
            0 => null,
            1 => (count, nouns[0].One, nouns[0].Many),
            2 => (count, nouns[0].Many + " and " + nouns[1].Many, nouns[0].Many + " and " + nouns[1].Many),
            _ => (count, "element", "elements"),
        };
    }

    // What create_views makes: "4 elevations" (an elevation item with direction all makes four), "2 views".
    private static (int Count, string One, string Many)? ViewsOf(JsonArray? items)
    {
        if (items is not { Count: > 0 })
        {
            return null;
        }

        var count = 0;
        var nouns = new List<(string One, string Many)>();
        foreach (var item in items.OfType<JsonObject>())
        {
            var kind = (CopilotJson.TryGetString(item["kind"]) ?? string.Empty).Trim().ToLowerInvariant().Replace(' ', '_');
            var noun = ViewNouns.TryGetValue(kind, out var known) ? known : ("view", "views");
            if (!nouns.Contains(noun))
            {
                nouns.Add(noun);
            }

            var direction = CopilotJson.TryGetString(item["direction"])?.Trim().ToLowerInvariant();
            count += kind == "elevation" && direction is null or "all" ? 4 : 1;
        }

        return nouns.Count == 1 ? (count, nouns[0].One, nouns[0].Many) : (count, "view", "views");
    }

    private static string? ModifyTitle(ActivityState state, JsonArray? operations)
    {
        if (operations is not { Count: > 0 })
        {
            return null;
        }

        var ops = operations.OfType<JsonObject>().Select(o => (CopilotJson.TryGetString(o["op"]) ?? string.Empty).Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
        var ids = operations.OfType<JsonObject>().Sum(o => o["ids"] is JsonArray list ? list.Count : 0);
        var what = ids == 0 ? "elements" : string.Create(CultureInfo.InvariantCulture, $"{ids} {(ids == 1 ? "element" : "elements")}");
        return ops.Count == 1 && ModifyVerbs.TryGetValue(ops[0], out var verbs)
            ? Verb(state, verbs) + " " + what
            : Verb(state, ("Changing", "Changed", "Change")) + " " + what;
    }

    // "rooms, doors and windows" from ["rooms", "doors", "windows"].
    private static string? Words(JsonArray? values)
    {
        var words = values?.Select(v => Category(v)).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        return words switch
        {
            null or { Count: 0 } => null,
            { Count: 1 } => words[0],
            _ => string.Join(", ", words.Take(words.Count - 1)) + " and " + words[^1],
        };
    }

    // "walls" from "Walls" / "OST_Walls" / "walls"; "room separation lines" from "room_separation_lines".
    private static string? Category(JsonNode? node)
    {
        var text = CopilotJson.TryGetString(node)?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > 40)
        {
            return null;
        }

        if (text.StartsWith("OST_", StringComparison.OrdinalIgnoreCase))
        {
            text = text[4..];
        }

        return text.Replace('_', ' ').ToLowerInvariant();
    }

    private static string Singular(string plural) => plural switch
    {
        _ when plural.EndsWith("ies", StringComparison.Ordinal) => plural[..^3] + "y",
        _ when plural.EndsWith("ss", StringComparison.Ordinal) => plural,
        _ when plural.EndsWith('s') => plural[..^1],
        _ => plural,
    };

    // A view given by name ("FRONT ELEVATION"); ids and long texts give null.
    private static string? ViewName(JsonNode? node)
    {
        var text = CopilotJson.TryGetString(node)?.Trim();
        return string.IsNullOrEmpty(text) || text.Length > 48 || text.All(char.IsDigit) ? null : text;
    }
}

/// <summary>Reads the <see cref="RunCommandsReport"/> that run_commands returns as its result data.</summary>
public static class RunCommandsResult
{
    /// <summary>The report in <paramref name="data"/>, or null when the data is not a run_commands report.</summary>
    public static RunCommandsReport? TryRead(JsonNode? data)
    {
        if (data is not JsonObject)
        {
            return null;
        }

        try
        {
            return CopilotJson.FromNode<RunCommandsReport>(data);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or FormatException)
        {
            CopilotLog.Info("The run_commands result data is not a run_commands report: " + ex.Message);
            return null;
        }
    }
}

/// <summary>
/// Reads the title and command count out of the argument summary the CLI runners stream for run_commands
/// ("title: Outer walls, steps: 3 items", see CliText.SummarizeArguments). Best effort: anything else is left alone.
/// </summary>
public static partial class RunCommandsSummary
{
    /// <summary>Parses <paramref name="summary"/>; false when neither the title nor the count was found.</summary>
    public static bool TryParse(string? summary, out string? title, out int? stepCount)
    {
        title = null;
        stepCount = null;
        if (string.IsNullOrWhiteSpace(summary))
        {
            return false;
        }

        var titleMatch = TitleRegex().Match(summary);
        if (titleMatch.Success && titleMatch.Groups["title"].Value.Trim() is { Length: > 0 } found)
        {
            title = found;
        }

        var stepsMatch = StepsRegex().Match(summary);
        if (stepsMatch.Success && int.TryParse(stepsMatch.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var count))
        {
            stepCount = count;
        }

        return title is not null || stepCount is not null;
    }

    [GeneratedRegex(@"(?:^|, )title: (?<title>.+?)(?=, [A-Za-z_][A-Za-z0-9_]*: |, …$|$)", RegexOptions.CultureInvariant)]
    private static partial Regex TitleRegex();

    [GeneratedRegex(@"(?:^|, )steps: (?<n>\d{1,4}) items?(?=, |$)", RegexOptions.CultureInvariant)]
    private static partial Regex StepsRegex();
}

/// <summary>Reads run_commands arguments: { title, steps: [ { command, inputs: [..], note } ] }.</summary>
public static class RunCommandsArguments
{
    /// <summary>The call's title, or null.</summary>
    public static string? Title(JsonObject? arguments) =>
        CopilotJson.TryGetString(arguments?["title"])?.Trim() is { Length: > 0 } title ? title : null;

    /// <summary>The commands with their inputs, in order (steps without a command name are skipped).</summary>
    public static IReadOnlyList<CommandStepItem> Steps(JsonObject? arguments)
    {
        if (arguments?["steps"] is not JsonArray steps)
        {
            return [];
        }

        var items = new List<CommandStepItem>(steps.Count);
        foreach (var node in steps)
        {
            if (node is not JsonObject step || CopilotJson.TryGetString(step["command"]) is not { } command || string.IsNullOrWhiteSpace(command))
            {
                continue;
            }

            var inputs = step["inputs"] is JsonArray array ? array.Select(InputText).ToList() : [];
            items.Add(new CommandStepItem(items.Count + 1, command, inputs, CopilotJson.TryGetString(step["note"])));
        }

        return items;
    }

    /// <summary>Parses the JSON text of run_commands arguments (approval cards carry them as text); null when it is not JSON.</summary>
    public static JsonObject? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string InputText(JsonNode? node) => node switch
    {
        null => string.Empty,
        JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
        _ => node.ToJsonString(),
    };
}

/// <summary>Turns a tool result image (capture_view's PNG) into a small frozen bitmap for the row.</summary>
public static class ActivityPicture
{
    /// <summary>Widest picture decoded, in pixels (the row shows it at most ~360 px wide).</summary>
    public const int DecodeWidth = 720;

    /// <summary>The first image that decodes, or null.</summary>
    public static ImageSource? Decode(IReadOnlyList<ToolImage> images)
    {
        foreach (var image in images)
        {
            if (image.Validate() is not null)
            {
                continue;
            }

            try
            {
                using var stream = new MemoryStream(image.GetBytes(), writable: false);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                if (image.Width is { } width && width > DecodeWidth)
                {
                    bitmap.DecodePixelWidth = DecodeWidth;
                }

                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            }
            catch (Exception ex) when (ex is FormatException or NotSupportedException or IOException or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                CopilotLog.Warn("The view picture could not be shown in the panel", ex);
            }
        }

        return null;
    }
}
