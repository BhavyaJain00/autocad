using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Drafting;
using RevitCopilot.Core.Interaction;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;

namespace RevitCopilot.Plugin.Tools;

/// <summary>
/// Everything a tool handler needs for one call: API-context access to the chat's Revit model (through
/// <see cref="RevitDispatcher"/>), one-undo-step writes, dynamic approval in the panel, length / point / element-id
/// helpers (<see cref="RevitUnits"/>, <see cref="RevitIds"/>) and a logger. Created by the pipe handler for each tools.call.
/// <para>
/// Threading: handlers start on a thread-pool thread. Touch Revit only inside <see cref="InvokeAsync{T}"/>,
/// <see cref="ReadAsync{T}"/> or <see cref="WriteAsync{T}"/>; the Revit API throws elsewhere.
/// </para>
/// </summary>
public sealed class ToolContext
{
    private readonly RevisionTracker _revisions;
    private readonly Func<ApprovalRequest, CancellationToken, Task<ApprovalDecision>>? _requestApproval;

    /// <summary>Creates the context (the pipe handler does this; tests may too).</summary>
    public ToolContext(
        RevitDispatcher dispatcher,
        RevisionTracker revisions,
        ToolDefinition tool,
        string? callId,
        Func<ApprovalRequest, CancellationToken, Task<ApprovalDecision>>? requestApproval)
    {
        Dispatcher = dispatcher;
        _revisions = revisions;
        Tool = tool;
        CallId = string.IsNullOrWhiteSpace(callId) ? "-" : callId;
        _requestApproval = requestApproval;
    }

    /// <summary>The tool being called.</summary>
    public ToolDefinition Tool { get; }

    /// <summary>Correlation id of this call ("-" when the caller gave none).</summary>
    public string CallId { get; }

    /// <summary>Revit API-context dispatcher.</summary>
    public RevitDispatcher Dispatcher { get; }

    /// <summary>Model change counter and change events.</summary>
    public RevisionTracker Revisions => _revisions;

    /// <summary>Current model revision (any thread).</summary>
    public long Revision => _revisions.Current;

    /// <summary>
    /// Pause between visible steps of a write in Watch mode (the panel's Watch / Fast switch), zero in Fast mode.
    /// Pass it to <see cref="WriteScope.StepPause"/>.
    /// </summary>
    public static TimeSpan StepPause => DraftingPace.Watch ? TimeSpan.FromMilliseconds(350) : TimeSpan.Zero;

    /// <summary>Runs <paramref name="func"/> in Revit's API context.</summary>
    public Task<T> InvokeAsync<T>(Func<UIApplication, T> func, CancellationToken cancellationToken) => Dispatcher.InvokeAsync(func, cancellationToken);

    /// <summary>Reads the chat's model (or the active one) in the API context.</summary>
    public Task<T> ReadAsync<T>(Func<Document, T> read, CancellationToken cancellationToken) => Dispatcher.ReadAsync(read, cancellationToken);

    /// <summary>
    /// Changes the chat's model as ONE undo step "AI Copilot: <paramref name="title"/>" (all or nothing). Revit warnings
    /// are dismissed and listed in <see cref="WriteScope.Warnings"/>; Revit errors roll everything back and throw a
    /// <see cref="ToolException"/> with Revit's message. <see cref="WriteScope.StepPause"/> starts at <see cref="StepPause"/>.
    /// </summary>
    public Task<T> WriteAsync<T>(string title, Func<WriteScope, T> write, CancellationToken cancellationToken) =>
        Dispatcher.WriteAsync(
            title,
            scope =>
            {
                scope.StepPause = StepPause;
                return write(scope);
            },
            cancellationToken);

    /// <summary>
    /// Asks the user in the panel to approve something this call is about to do (for example exporting files or deleting
    /// the user's elements). True = approved (also after "Always" for the same tool and title, or in auto-approve mode).
    /// False = rejected, cancelled, or no panel is attached. Any thread; never call it from inside the API context.
    /// </summary>
    public async Task<bool> ApproveAsync(string title, string details, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        if (_requestApproval is null)
        {
            Log($"Approval '{title}' refused: no AI Copilot panel is attached.");
            return false;
        }

        try
        {
            var decision = await _requestApproval(
                new ApprovalRequest
                {
                    ToolName = Tool.Name + ":" + title,
                    ToolTitle = title,
                    Summary = details,
                    Risk = ToolRisk.Destructive,
                },
                cancellationToken).ConfigureAwait(false);
            Log($"Approval '{title}': {decision}.");
            return decision is ApprovalDecision.Approve or ApprovalDecision.AlwaysApprove;
        }
        catch (UiUnavailableException ex)
        {
            Log($"Approval '{title}' refused: {ex.Message}");
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The question was dismissed; a Stop of the call itself propagates (reported as stopped, not "not approved").
            Log($"Approval '{title}' cancelled.");
            return false;
        }
    }

    /// <summary>Writes an info line to addin.log, tagged with the tool name and call id.</summary>
    public void Log(string message) => CopilotLog.Info($"[{Tool.Name} {CallId}] {message}");

    /// <summary>Writes a warning line to addin.log, tagged with the tool name and call id.</summary>
    public void Warn(string message, Exception? exception = null) => CopilotLog.Warn($"[{Tool.Name} {CallId}] {message}", exception);
}

/// <summary>
/// Lengths and points between the AI and Revit. Revit's internal length unit is the decimal foot. The AI writes
/// lengths as text with units, the same way as validate_plan: "12'6" or "12'-6\"" (feet-inches), "150\"" or a bare
/// number (inches, as in AutoCAD and validate_plan), "3.5m", "350cm", "3500mm". Points are "x,y" or "x,y,z" with such
/// lengths (x east, y north, z up, in project internal coordinates). Results give feet (rounded) plus feet-inch text.
/// </summary>
public static class RevitUnits
{
    /// <summary>Feet per millimetre.</summary>
    public const double FeetPerMm = 1.0 / 304.8;

    /// <summary>Parses a length into feet. Accepts a JSON number (inches) or text (see the class remarks).</summary>
    /// <exception cref="ToolException">Not a length.</exception>
    public static double ParseLength(JsonNode? node, string what)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<double>(out var number))
            {
                if (!double.IsFinite(number))
                {
                    throw new ToolException($"{what}: expected a finite length such as \"12'6\", \"9\" (inches) or \"3000mm\".");
                }

                return number / 12.0;
            }

            if (value.TryGetValue<string>(out var text))
            {
                return ParseLength(text, what);
            }
        }

        throw new ToolException($"{what}: expected a length such as \"12'6\", \"9\" (inches) or \"3000mm\".");
    }

    /// <summary>Parses a length text into feet.</summary>
    /// <exception cref="ToolException">Not a length.</exception>
    public static double ParseLength(string? text, string what)
    {
        if (TryParseLength(text, out var feet))
        {
            return feet;
        }

        throw new ToolException($"{what}: '{text}' is not a length. Write e.g. \"12'6\" (12 ft 6 in), \"9\" (inches), \"3.5m\" or \"3500mm\".");
    }

    /// <summary>Tries to parse a length text into feet.</summary>
    public static bool TryParseLength(string? text, out double feet)
    {
        feet = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var t = text.Trim().Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        foreach (var (suffix, factor) in new[] { ("mm", FeetPerMm), ("cm", FeetPerMm * 10), ("m", FeetPerMm * 1000), ("ft", 1.0) })
        {
            if (t.EndsWith(suffix, StringComparison.Ordinal) &&
                double.TryParse(t[..^suffix.Length], NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            {
                feet = number * factor;
                return Finite(ref feet);
            }
        }

        if (FeetInches.TryParse(text.Trim(), out var inches))
        {
            feet = inches / 12.0;
            return Finite(ref feet);
        }

        return false;

        // NaN, Infinity and overflow ("nanm", "1e400mm") are not lengths.
        static bool Finite(ref double value)
        {
            if (double.IsFinite(value))
            {
                return true;
            }

            value = 0;
            return false;
        }
    }

    /// <summary>Parses "x,y" or "x,y,z" (lengths as in <see cref="ParseLength(string, string)"/>) into feet.</summary>
    /// <param name="node">A string "x,y[,z]" or an array [x, y, z?].</param>
    /// <param name="what">Name of the argument for error messages.</param>
    /// <param name="defaultZ">Z (feet) when the point has only x,y.</param>
    /// <exception cref="ToolException">Not a point.</exception>
    public static XYZ ParsePoint(JsonNode? node, string what, double defaultZ = 0)
    {
        string[] parts;
        if (node is JsonArray array)
        {
            if (array.Count is < 2 or > 3)
            {
                throw new ToolException($"{what}: a point needs 2 or 3 values.");
            }

            var values = array.Select((n, i) => ParseLength(n, $"{what}[{i}]")).ToList();
            return new XYZ(values[0], values[1], values.Count == 3 ? values[2] : defaultZ);
        }

        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            parts = text.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length is 2 or 3)
            {
                var x = ParseLength(parts[0], what + " x");
                var y = ParseLength(parts[1], what + " y");
                var z = parts.Length == 3 ? ParseLength(parts[2], what + " z") : defaultZ;
                return new XYZ(x, y, z);
            }
        }

        throw new ToolException($"{what}: expected a point \"x,y\" such as \"12'6,30'\" (feet-inches) or \"3500mm,0\".");
    }

    /// <summary>Rounds feet for results (6 decimals, no -0).</summary>
    public static double Round(double feet) => DrawingUnits.Round(feet);

    /// <summary>Feet as feet-inch text to 1/16" ("12'-6\"").</summary>
    public static string FeetInchText(double feet) => FeetInches.Format(feet * 12.0);

    /// <summary>A length for results: {"ft": 12.5, "ftIn": "12'-6\"", "mm": 3810}.</summary>
    public static JsonObject Length(double feet) => new()
    {
        ["ft"] = Round(feet),
        ["ftIn"] = FeetInchText(feet),
        ["mm"] = Math.Round(feet * 304.8, 1),
    };

    /// <summary>A point for results: {"x", "y", "z" (feet), "ftIn": "(12'-0\", 30'-0\")"}.</summary>
    public static JsonObject Point(XYZ point)
    {
        ArgumentNullException.ThrowIfNull(point);
        var result = new JsonObject { ["x"] = Round(point.X), ["y"] = Round(point.Y) };
        if (Math.Abs(point.Z) > 1e-9)
        {
            result["z"] = Round(point.Z);
        }

        result["ftIn"] = Math.Abs(point.Z) > 1e-9
            ? $"({FeetInchText(point.X)}, {FeetInchText(point.Y)}, {FeetInchText(point.Z)})"
            : $"({FeetInchText(point.X)}, {FeetInchText(point.Y)})";
        return result;
    }

    /// <summary>Input text for a point ("12'6,30'") that <see cref="ParsePoint"/> reads back.</summary>
    public static string PointInput(XYZ point) =>
        FeetInches.FormatForInput(point.X * 12.0) + "," + FeetInches.FormatForInput(point.Y * 12.0);
}

/// <summary>Element ids between the AI and Revit: decimal text ("123456") in every result.</summary>
public static class RevitIds
{
    /// <summary>The id as text.</summary>
    public static string Text(ElementId id) => id.Value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Parses an element id (number or decimal text).</summary>
    public static bool TryParse(JsonNode? node, out ElementId id)
    {
        id = ElementId.InvalidElementId;
        if (node is not JsonValue value)
        {
            return false;
        }

        if (value.TryGetValue<long>(out var number) || (value.TryGetValue<string>(out var text) &&
            long.TryParse(text.Trim().TrimStart('#'), NumberStyles.Integer, CultureInfo.InvariantCulture, out number)))
        {
            if (number > 0)
            {
                id = new ElementId(number);
                return true;
            }
        }

        return false;
    }

    /// <summary>The element with the given id; a <see cref="ToolException"/> the AI can act on when it does not exist.</summary>
    public static Element Get(Document document, JsonNode? node, string what = "id")
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!TryParse(node, out var id))
        {
            throw new ToolException($"{what}: '{node?.ToJsonString()}' is not an element id. Ids are numbers like \"312456\" (from list_elements or earlier results).");
        }

        return document.GetElement(id)
            ?? throw new ToolException($"No element with id {id.Value} exists in this model (it may have been deleted or undone). Use list_elements to find current ids.");
    }
}
