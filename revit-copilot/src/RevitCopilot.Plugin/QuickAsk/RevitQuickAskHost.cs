using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Panel;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Interaction;
using RevitCopilot.Plugin.Recovery;
using RevitCopilot.Plugin.Revit;
using RevitCopilot.Plugin.Tools;
using RevitCopilot.Plugin.ViewModels;

namespace RevitCopilot.Plugin.QuickAsk;

/// <summary>
/// The Revit tools whose successful call is normally ONE copilot undo step ("AI Copilot: ..." transaction group): what
/// Quick Ask's Undo counts in the request's activity rows when the model's undo history is not known (in Revit, the
/// request's real steps come from <see cref="UndoHistory"/> instead, see <see cref="RevitQuickAskHost"/>).
/// </summary>
public static class QuickAskUndoSteps
{
    /// <summary>The Revit tool that takes back the copilot's last calls (Edit / Recovery part); its definition names Quick Ask's undo in the log.</summary>
    public const string UndoTool = "undo";

    private static readonly HashSet<string> Names = new(StringComparer.Ordinal)
    {
        "create_elements",
        "modify_elements",
        "set_parameters",
        "create_types",
        "delete_elements",
        "create_views",
        "set_view_properties",
        "add_dimensions",
        "tag_elements",
        "create_sheets",
        "create_drawing_set",
        "setup_project",
        "load_family",
        "place_services_legend",
        "set_presentation_style",
    };

    /// <summary>The tool names counted.</summary>
    public static IReadOnlyCollection<string> ToolNames => Names;

    /// <summary>True when a successful call of <paramref name="toolName"/> made one undo step in the model.</summary>
    public static bool IsUndoStep(string? toolName) => toolName is not null && Names.Contains(toolName);
}

/// <summary>
/// Quick Ask's link to Revit and the panel (Revit's main thread).
/// <list type="bullet">
/// <item><b>Active model</b>: read in Revit's API context by <see cref="QuickAskViewTracker"/> (Idling / ViewActivated),
/// never from the UI timer.</item>
/// <item><b>Cursor point</b>: none. Revit has no API for the cursor's model position outside a pick, so the box offers
/// Pick point instead.</item>
/// <item><b>Selection, Pick</b>: the panel's <see cref="IDrawingInteraction"/> (<see cref="RevitApp.Interaction"/>;
/// picks wait for their turn in the chats' Revit queue).</item>
/// <item><b>Undo</b>: the request is bounded by <see cref="UndoHistory"/> marks taken when it started and ended
/// (<see cref="MarkUndo"/>). Undo waits for its turn in <see cref="CopilotBackend.DrawingQueue"/> like a tool call,
/// switches to the chat's model when needed and runs <see cref="CopilotUndo"/> for exactly the request's copilot steps
/// still on Revit's Undo list: it stops at anything newer (the user's or another request's) and at the step before the
/// request. The AI of the chat is told what was undone before its next Quick Ask turn.</item>
/// <item><b>Open chat</b>: shows the dockable pane on that tab (<see cref="Pane.PaneHost.Reveal"/> via the dispatcher).</item>
/// </list>
/// </summary>
internal sealed class RevitQuickAskHost : IQuickAskHost
{
    private readonly RevitApp _app;
    private readonly RevitDispatcher _dispatcher;
    private readonly QuickAskViewTracker _tracker;

    public RevitQuickAskHost(RevitApp app, RevitDispatcher dispatcher, QuickAskViewTracker tracker)
    {
        _app = app;
        _dispatcher = dispatcher;
        _tracker = tracker;
    }

    public CopilotPanelViewModel? Shell
    {
        get
        {
            try
            {
                return _app.Pane?.Pane?.Shell;
            }
            catch (Exception ex)
            {
                CopilotLog.Warn("Quick Ask: the panel's chat tabs are not available", ex);
                return null;
            }
        }
    }

    public string? ActiveDrawingId => _tracker.Drawing?.Id;

    public string? ActiveDrawingTitle => _tracker.Drawing?.Title;

    // Revit has no cursor-position API outside a pick: the box offers Pick point instead.
    public PickedPoint? CursorPoint => null;

    public SelectionSnapshot? Selection
    {
        get
        {
            try
            {
                return _app.Interaction?.CurrentSelection;
            }
            catch (Exception ex)
            {
                CopilotLog.Warn("Quick Ask: could not read the selection", ex);
                return null;
            }
        }
    }

    public Task<PickResult> PickPointAsync(CancellationToken cancellationToken)
    {
        if (_app.Interaction is not { } interaction)
        {
            return Task.FromResult(PickResult.Fail("Picking points is not available (see the AI Copilot log)."));
        }

        try
        {
            return interaction.PickPointsAsync(
                new PickRequest { Prompt = "Click the point for your request", MaxPoints = 1, Source = PickSource.User, Timeout = TimeSpan.FromMinutes(2) },
                cancellationToken);
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Quick Ask: pick failed", ex);
            return Task.FromResult(PickResult.Fail("Could not ask Revit for a point: " + ex.Message));
        }
    }

    public void ShowChat(ChatViewModel chat)
    {
        ArgumentNullException.ThrowIfNull(chat);
        if (_app.Pane is not { } pane)
        {
            return;
        }

        var sessionId = (chat.Backend as ICopilotSession)?.Id;
        if (_dispatcher.IsInApiContext)
        {
            // Called from inside a running Revit item (e.g. the bubble clicked during a pick, whose loop pumps messages):
            // InvokeAsync would run DockablePane.Show inline there. Show it once that item has ended.
            ShowChatLater(pane, sessionId);
            return;
        }

        RevealChat(pane, sessionId);
    }

    public QuickAskUndoMark? MarkUndo(ChatViewModel chat)
    {
        ArgumentNullException.ThrowIfNull(chat);
        var drawingId = (chat.Backend as ICopilotSession)?.Drawing?.Id ?? _tracker.Drawing?.Id;
        if (string.IsNullOrEmpty(drawingId))
        {
            return null;
        }

        try
        {
            // The newest step recorded in that model, on either list (a Redo of an older step must not count as ours).
            var history = UndoHistory.Snapshot(drawingId);
            var newest = history.Undo.Concat(history.Redo).Select(s => s.Serial).DefaultIfEmpty(0).Max();
            return new QuickAskUndoMark(drawingId, newest);
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Quick Ask: could not read the model's undo history", ex);
            return null;
        }
    }

    public int? CountUndoSteps(QuickAskUndoMark start, QuickAskUndoMark end)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(end);
        if (!string.Equals(start.DrawingId, end.DrawingId, StringComparison.Ordinal))
        {
            return 0;
        }

        try
        {
            return StepsOfRequest(UndoHistory.Snapshot(start.DrawingId), start, end);
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Quick Ask: could not read the model's undo history", ex);
            return null;
        }
    }

    public Task<QuickAskUndoResult> UndoAsync(ChatViewModel chat, QuickAskUndoRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentNullException.ThrowIfNull(request);
        if (_app.Backend is not { } backend || _app.Revisions is not { } revisions)
        {
            return Task.FromResult(new QuickAskUndoResult(false, "the AI Copilot did not start."));
        }

        if (_app.Tools is not { } tools || !tools.TryGet(QuickAskUndoSteps.UndoTool, out var spec))
        {
            return Task.FromResult(new QuickAskUndoResult(false, "undo is not available in this version of AI Copilot; use Revit's Undo (Ctrl+Z)."));
        }

        var session = chat.Backend as ICopilotSession;
        var drawing = session?.Drawing;
        var bounded = request is { Start: not null, End: not null };
        if (bounded)
        {
            if (!string.Equals(request.Start!.DrawingId, request.End!.DrawingId, StringComparison.Ordinal))
            {
                return Task.FromResult(new QuickAskUndoResult(false, "the chat moved to another model; use Revit's Undo (Ctrl+Z)."));
            }

            if (drawing is null && _tracker.Drawing is { } active && string.Equals(active.Id, request.Start.DrawingId, StringComparison.Ordinal))
            {
                drawing = active;
            }
        }
        else if (request.Calls <= 0)
        {
            return Task.FromResult(new QuickAskUndoResult(false, "this request changed nothing in the model."));
        }

        if (drawing is { IsClosed: true })
        {
            return Task.FromResult(new QuickAskUndoResult(false, $"'{drawing.Title}' was closed."));
        }

        // Like a tool call of the chat: off the UI thread, in the chat's turn, on the chat's model.
        return Task.Run(() => RunUndoAsync(backend, revisions, spec, request, session?.Id, drawing, cancellationToken), cancellationToken);
    }

    public void ReturnFocusToDrawing()
    {
        // Closing the box gives activation back to Revit's main window, which puts the keyboard back where it was (the
        // view); make sure of it without ever taking the foreground from another application.
        QuickAskNative.ActivateIfOwnForeground(_dispatcher.MainWindowHandle);
    }

    // The request's copilot steps still on the model's Undo list (made after it started, up to when it ended).
    private static int StepsOfRequest(UndoHistorySnapshot history, QuickAskUndoMark start, QuickAskUndoMark end) =>
        history.Undo.Count(s => s.ByCopilot && s.Serial > start.Serial && s.Serial <= end.Serial);

    private static string Ids(IReadOnlyCollection<long> ids) =>
        string.Join(", ", ids.Take(40)) + (ids.Count > 40 ? $" (+{ids.Count - 40} more)" : string.Empty);

    // What the chat's AI is told before its next Quick Ask turn: its calls are gone, and so are their element ids.
    private static string ChatNoteFor(CopilotUndo.Outcome outcome, string model)
    {
        var titles = string.Join(", ", outcome.Steps.Select(s => "'" + s.Step.Title + "'"));
        var removed = outcome.Steps.SelectMany(s => s.Change.Deleted).Distinct().ToList();
        var back = outcome.Steps.SelectMany(s => s.Change.Added).Distinct().ToList();
        var note = $"(Note: after your last answer the user pressed Undo in Quick Ask. Revit's Undo took back {outcome.Steps.Count} of your calls in {model}: {titles}.";
        if (removed.Count > 0)
        {
            note += $" These element ids no longer exist: {Ids(removed)}.";
        }

        if (back.Count > 0)
        {
            note += $" These elements are back (those calls had deleted them): {Ids(back)}.";
        }

        return note + " Elements those calls changed have their earlier values again. Do not rely on the results of those calls.)";
    }

    // Plain words for the user (the copilot's own reasons are written for the AI).
    private static string UserReason(CopilotUndo.Outcome outcome, string? checkReason)
    {
        if (checkReason is not null)
        {
            return checkReason;
        }

        if (outcome.BlockedBy is { } blocker)
        {
            return $"your own change '{blocker.Title}' is newer; use Revit's Undo (Ctrl+Z).";
        }

        if (outcome.Notes.Count > 0)
        {
            return outcome.Notes.Any(n => n.Contains("could NOT redo", StringComparison.Ordinal))
                ? "Revit's Undo list did not match, so it stopped. Press Redo (Ctrl+Y) once in Revit to bring back what was undone by mistake."
                : "Revit's Undo list did not match, so it stopped (what was undone by mistake was put back).";
        }

        if (outcome.StoppedBecause is { } reason && reason.StartsWith("Revit did not carry out Undo", StringComparison.Ordinal))
        {
            return "Revit did not respond to Undo in time (a dialog or edit mode may be open); check the model with Ctrl+Z / Ctrl+Y.";
        }

        return "Revit did not allow Undo now (finish or cancel the active command with Esc and try again, or use Ctrl+Z).";
    }

    private async Task<QuickAskUndoResult> RunUndoAsync(
        CopilotBackend backend,
        RevisionTracker revisions,
        ToolSpec spec,
        QuickAskUndoRequest request,
        string? sessionId,
        DrawingRef? drawing,
        CancellationToken cancellationToken)
    {
        var title = drawing?.Title ?? "the chat's model";
        try
        {
            // The click's time limit covers only the wait for Revit's turn and the switch to the model.
            using var turn = await backend.DrawingQueue.EnterAsync(sessionId, "Undo (Quick Ask)", cancellationToken).ConfigureAwait(false);
            using var copilotWorking = Core.Learning.CopilotActivity.Shared.Begin();
            string? activation = null;
            if (drawing is not null)
            {
                activation = await DrawingDirectory.ActivateAsync(_dispatcher, drawing, cancellationToken).ConfigureAwait(false);
            }

            RevitDispatcher.ExpectedDrawingId = request.Start?.DrawingId ?? drawing?.Id;
            Recovery.RecoveryContext.SessionId = sessionId;
            try
            {
                // From here on nothing is cancelled: an Undo already posted must be awaited and reported (each step is
                // bounded by CopilotUndo.StepTimeout).
                var context = new ToolContext(_dispatcher, revisions, spec.Definition, "quickask-undo", requestApproval: null);
                var target = await CopilotUndo.TargetAsync(context, CancellationToken.None).ConfigureAwait(false);
                title = target.Title;
                try
                {
                    await context.InvokeAsync(app => CopilotUndo.RequireActive(app, target), CancellationToken.None).ConfigureAwait(false);
                }
                catch (ToolException ex)
                {
                    CopilotLog.Info("Quick Ask: undo refused: " + ex.Message);
                    return new QuickAskUndoResult(false, $"switch to '{target.Title}' (click into one of its views) and press Undo again.");
                }

                var count = request.Calls;
                string? checkReason = null;
                Func<UndoHistorySnapshot, string?>? check = null;
                if (request is { Start: { } start, End: { } end })
                {
                    if (!string.Equals(target.DrawingId, start.DrawingId, StringComparison.Ordinal))
                    {
                        return new QuickAskUndoResult(false, "switch to the request's model and press Undo again.");
                    }

                    count = StepsOfRequest(UndoHistory.Snapshot(target.DrawingId), start, end);
                    if (count == 0)
                    {
                        return new QuickAskUndoResult(false, "nothing this request made is left on Revit's Undo list.");
                    }

                    // Only this request's steps: stop at anything newer, and at the step before it started.
                    check = history => checkReason = history.Top is not { } top
                        ? null
                        : top.Serial > end.Serial
                            ? "newer changes were made after this request; use Revit's Undo (Ctrl+Z)."
                            : top.Serial <= start.Serial
                                ? "the request's first step was reached."
                                : null;
                }

                var outcome = await CopilotUndo.UndoAsync(context, target, Math.Min(count, CopilotUndo.MaxSteps), check, CancellationToken.None).ConfigureAwait(false);
                var undone = outcome.Steps.Count;
                var chatNote = undone > 0 ? ChatNoteFor(outcome, target.Title) : null;
                var log = string.Join(" ", new[] { outcome.StoppedBecause }.Concat(outcome.Notes).Where(m => !string.IsNullOrWhiteSpace(m)));
                CopilotLog.Info($"Quick Ask: undo of {count} step(s) in {target.Title}: {undone} undone. {activation} {log}".TrimEnd());
                if (undone >= count && outcome.Notes.Count == 0)
                {
                    return new QuickAskUndoResult(true, $"Undid {undone} step(s).", undone, chatNote);
                }

                return new QuickAskUndoResult(false, UserReason(outcome, checkReason), undone, chatNote);
            }
            finally
            {
                RevitDispatcher.ExpectedDrawingId = null;
                Recovery.RecoveryContext.SessionId = null;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new QuickAskUndoResult(false, "Revit stayed busy, so nothing was undone; try again or use Ctrl+Z.");
        }
        catch (ToolException ex)
        {
            CopilotLog.Info("Quick Ask: undo refused: " + ex.Message);
            return new QuickAskUndoResult(false, ex.Message.Contains("was closed", StringComparison.Ordinal)
                ? $"'{title}' was closed."
                : "Revit did not allow Undo now (finish or cancel the active command with Esc and try again, or use Ctrl+Z).");
        }
        catch (RevitBusyException ex)
        {
            CopilotLog.Info("Quick Ask: undo waited too long: " + ex.Message);
            return new QuickAskUndoResult(false, "Revit did not respond; check the model with Ctrl+Z / Ctrl+Y.");
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Quick Ask: undo failed", ex);
            return new QuickAskUndoResult(false, "something went wrong (see the AI Copilot log); use Revit's Undo (Ctrl+Z).");
        }
    }

    private void RevealChat(Pane.PaneHost pane, string? sessionId)
    {
        _ = _dispatcher.InvokeAsync(app => pane.Reveal(app, sessionId)).ContinueWith(
            t => CopilotLog.Warn("Quick Ask: could not show the chat panel", t.Exception),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    // Waits (UI timer, never blocking) until no Revit item runs on this thread, then shows the panel; gives up after a while.
    private void ShowChatLater(Pane.PaneHost pane, string? sessionId)
    {
        var deadline = Environment.TickCount64 + (long)TimeSpan.FromMinutes(3).TotalMilliseconds;
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(200),
        };
        timer.Tick += (_, _) =>
        {
            if (_dispatcher.IsInApiContext && Environment.TickCount64 < deadline)
            {
                return;
            }

            timer.Stop();
            if (!_dispatcher.IsInApiContext)
            {
                RevealChat(pane, sessionId);
            }
        };
        timer.Start();
    }
}
