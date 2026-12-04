using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;
using RevitCopilot.Plugin.Tools;
using RevitCopilot.Plugin.Tools.Edit;

namespace RevitCopilot.Plugin.Recovery;

/// <summary>
/// Undoes the copilot's own steps in the chat's model, one at a time, with Revit's own Undo command (the API has no
/// undo): <c>UIApplication.PostCommand(Undo)</c> runs after the current API context ends; the copilot then waits (on a
/// thread-pool thread, never blocking Revit) for the DocumentChanged "transaction undone" of that model and checks that
/// what was undone is the step it expected. Before each step it checks <see cref="UndoHistory"/>: when the newest step of
/// the model's Undo list is the user's, it stops. If an undo removed something else than the copilot's step, it is
/// redone at once and reported. Undo acts on the ACTIVE model, so the chat's model must be the active one.
/// </summary>
internal static class CopilotUndo
{
    /// <summary>How long one Undo (or Redo) may take before the copilot gives up waiting.</summary>
    public static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Most steps one call undoes.</summary>
    public const int MaxSteps = 100;

    /// <summary>After <see cref="StepTimeout"/>, how long to wait more for Revit to go idle (a slow Undo still finishing).</summary>
    public static readonly TimeSpan LateTimeout = TimeSpan.FromMinutes(2);

    /// <summary>The chat's model as the undo loop needs it.</summary>
    /// <param name="DrawingId">Its <see cref="DrawingDirectory"/> id.</param>
    /// <param name="Title">Its file name or title.</param>
    internal sealed record Target(string DrawingId, string Title);

    /// <summary>One undone copilot step and what Revit reported for it.</summary>
    internal sealed record Undone(UndoStep Step, ModelChange Change);

    /// <summary>How an undo run went.</summary>
    internal sealed class Outcome
    {
        /// <summary>The copilot steps undone, newest first.</summary>
        public List<Undone> Steps { get; } = [];

        /// <summary>Why it stopped before doing all it was asked (null when it did all).</summary>
        public string? StoppedBecause { get; set; }

        /// <summary>The step that blocked it (the user's step on top), if any.</summary>
        public UndoStep? BlockedBy { get; set; }

        /// <summary>Things the AI and the user should know (an unexpected undo that was redone, ...).</summary>
        public List<string> Notes { get; } = [];
    }

    /// <summary>
    /// The chat's model (from <see cref="RevitDispatcher.ExpectedDrawingId"/>, captured on the calling thread, else the
    /// active one).
    /// </summary>
    public static Task<Target> TargetAsync(ToolContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var drawingId = RevitDispatcher.ExpectedDrawingId;
        return context.InvokeAsync(
            app =>
            {
                var document = EditSupport.Resolve(app, drawingId);
                return new Target(DrawingDirectory.IdOf(document), DrawingDirectory.Title(document));
            },
            cancellationToken);
    }

    /// <summary>
    /// Undoes up to <paramref name="count"/> copilot steps of <paramref name="target"/>, newest first. Before each step,
    /// <paramref name="check"/> (optional, API context) may stop the run with a reason (e.g. the checkpoint is reached).
    /// </summary>
    /// <exception cref="ToolException">The model is not the active one, was closed, or Revit does not allow Undo now (before any step).</exception>
    public static Task<Outcome> UndoAsync(
        ToolContext context,
        Target target,
        int count,
        Func<UndoHistorySnapshot, string?>? check,
        CancellationToken cancellationToken) =>
        UndoAsync(context, target, count, check, MaxSteps, cancellationToken);

    /// <summary>As above, with at most <paramref name="maxSteps"/> steps (instead of <see cref="MaxSteps"/>).</summary>
    /// <exception cref="ToolException">The model is not the active one, was closed, or Revit does not allow Undo now (before any step).</exception>
    public static async Task<Outcome> UndoAsync(
        ToolContext context,
        Target target,
        int count,
        Func<UndoHistorySnapshot, string?>? check,
        int maxSteps,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(target);
        var outcome = new Outcome();
        count = Math.Clamp(count, 1, Math.Max(1, maxSteps));
        if (!UndoHistory.IsAttached)
        {
            UndoHistory.Attach(context.Revisions);
        }

        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var waiter = new ChangeWaiter(context, target.DrawingId, UndoOperation.TransactionUndone);
            Decision decision;
            try
            {
                decision = await context.InvokeAsync(app => Decide(app, target, check), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ToolException or RevitBusyException && outcome.Steps.Count > 0)
            {
                // Some steps are undone already: report them with the reason it stopped.
                outcome.StoppedBecause = ex.Message;
                break;
            }

            if (decision.Expected is null)
            {
                outcome.StoppedBecause = decision.Reason;
                outcome.BlockedBy = decision.Blocker;
                break;
            }

            var change = await waiter.WaitAsync(StepTimeout, cancellationToken).ConfigureAwait(false)
                ?? await LateChangeAsync(context, waiter, cancellationToken).ConfigureAwait(false);
            if (change is null)
            {
                outcome.StoppedBecause =
                    $"Revit did not carry out Undo (waited {StepTimeout.TotalSeconds:0} s, then until Revit was idle; a dialog or an edit mode may be in the way). " +
                    "If Revit still runs it later, that step will be undone then: check the model (get_model_info / list_elements) before calling undo again.";
                context.Warn($"Undo of {decision.Expected.Describe()} timed out.");
                break;
            }

            // Only the expected step counts: another copilot step (e.g. a write of another chat that committed in the
            // meantime) undone instead is put back below.
            var expected = decision.Expected;
            var ours = change.TransactionNames.Count == 0 || change.TransactionNames.Any(expected.Names.Contains);
            if (ours)
            {
                outcome.Steps.Add(new Undone(expected, change));
                context.Log($"Undid {expected.Describe()} in {target.Title}.");
                await waiter.IdleAsync().ConfigureAwait(false);
                continue;
            }

            // Revit undid something else than the copilot's step (its Undo list did not match the record): put it back.
            var undoneNames = string.Join(", ", change.TransactionNames);
            context.Warn($"Undo removed '{undoneNames}' instead of {expected.Describe()}; redoing it.");
            var redone = await RecoverAsync(context, target, waiter).ConfigureAwait(false);
            var what = change.ByCopilot ? $"another copilot step '{undoneNames}' (made in the meantime)" : $"'{undoneNames}'";
            outcome.Notes.Add(redone
                ? $"Revit's Undo removed {what}, not the expected step {expected.Describe()}; it was redone at once, so nothing of it was lost."
                : $"Revit's Undo removed {what}, not the expected step {expected.Describe()}, and the copilot could NOT redo it: ask the user to press Redo (Ctrl+Y) in Revit once.");
            outcome.StoppedBecause = "Revit's Undo list did not match what the copilot recorded, so it stopped to stay safe.";
            break;
        }

        return outcome;
    }

    /// <summary>Redoes the last undone step of <paramref name="target"/> (Revit's Redo). True when Revit reported it.</summary>
    public static async Task<bool> RedoAsync(ToolContext context, Target target, CancellationToken cancellationToken)
    {
        using var waiter = new ChangeWaiter(context, target.DrawingId, UndoOperation.TransactionRedone);
        try
        {
            await context.InvokeAsync(
                app =>
                {
                    RequireActive(app, target);
                    Post(app, PostableCommand.Redo, "Redo");
                    return true;
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (ToolException ex)
        {
            context.Warn("Redo could not be posted: " + ex.Message);
            return false;
        }

        var change = await waiter.WaitAsync(StepTimeout, cancellationToken).ConfigureAwait(false);
        if (change is not null)
        {
            await waiter.IdleAsync().ConfigureAwait(false);
        }

        return change is not null;
    }

    /// <summary>"Undo works on the model shown in Revit ..." when <paramref name="target"/> is not the active model. API context.</summary>
    /// <exception cref="ToolException">It is not the active model, or it was closed.</exception>
    public static Document RequireActive(UIApplication app, Target target)
    {
        var document = DrawingDirectory.Find(app, target.DrawingId)
            ?? throw new ToolException($"The model '{target.Title}' was closed, so nothing was undone.");
        if (app.ActiveUIDocument?.Document is not { } active || !active.Equals(document))
        {
            throw new ToolException(
                $"Revit's Undo works on the model shown in Revit, but '{target.Title}' (this chat's model) is not the active one. " +
                "Ask the user to switch to it (click into one of its views), then call this again.");
        }

        return document;
    }

    // API context: checks the model and the newest Undo step, and posts Undo when it is the copilot's.
    private static Decision Decide(UIApplication app, Target target, Func<UndoHistorySnapshot, string?>? check)
    {
        var document = RequireActive(app, target);
        if (document.IsModifiable)
        {
            throw new ToolException("Revit is in the middle of a change (a transaction is open). Try again in a moment.");
        }

        var history = UndoHistory.Snapshot(target.DrawingId);
        var top = history.Top;
        if (top is null)
        {
            return new Decision(null, "The copilot has no step in this model that can still be undone in this Revit session (nothing it made is on Revit's Undo list).", null);
        }

        if (check?.Invoke(history) is { } reason)
        {
            return new Decision(null, reason, null);
        }

        if (history.TopUncertain)
        {
            return new Decision(
                null,
                $"The copilot's record of the Undo list of '{target.Title}' is out of step with Revit's (an earlier undo or redo did not match), so it does not undo this older step to stay safe. " +
                "Check the model (list_elements, capture_view); the user can use Revit's own Undo / Redo.",
                null);
        }

        if (!top.ByCopilot)
        {
            return new Decision(
                null,
                $"The newest step on Revit's Undo list of '{target.Title}' is the user's own change {top.Describe()}, not the copilot's; undoing it would remove the user's work.",
                top);
        }

        Post(app, PostableCommand.Undo, "Undo");
        return new Decision(top, null, null);
    }

    private static void Post(UIApplication app, PostableCommand command, string what)
    {
        RevitCommandId? id;
        try
        {
            id = RevitCommandId.LookupPostableCommandId(command);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            CopilotLog.Warn($"Could not look up Revit's {what} command", ex);
            id = null;
        }

        if (id is null)
        {
            throw new ToolException($"Revit's {what} command is not available.");
        }

        if (!app.CanPostCommand(id))
        {
            throw new ToolException($"Revit does not allow {what} right now (a command, dialog or edit mode is active). Ask the user to finish or cancel it (Esc), then try again.");
        }

        try
        {
            app.PostCommand(id);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            throw new ToolException($"Revit already has another command waiting to run, so {what} could not start. Try again in a moment.");
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new ToolException($"Revit refused to run {what}: {ex.Message}");
        }
    }

    // After StepTimeout: a slow Undo may still be running. Waits until Revit is idle again (the posted command has run),
    // then looks once more for its change. Null when Revit did not go idle in LateTimeout or nothing was undone.
    private static async Task<ModelChange?> LateChangeAsync(ToolContext context, ChangeWaiter waiter, CancellationToken cancellationToken)
    {
        try
        {
            await context.Dispatcher.NextIdleAsync(LateTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }

        return await waiter.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
    }

    // Puts back a step undone by mistake. Never cancelled and never throws: restoring the user's work must not be skipped.
    private static async Task<bool> RecoverAsync(ToolContext context, Target target, ChangeWaiter undone)
    {
        try
        {
            await undone.IdleAsync().ConfigureAwait(false);
            return await RedoAsync(context, target, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            context.Warn("Redo after a wrong undo failed", ex);
            return false;
        }
    }


    private sealed record Decision(UndoStep? Expected, string? Reason, UndoStep? Blocker);

    /// <summary>Waits for the first change of one model with one operation (subscribed until disposed).</summary>
    private sealed class ChangeWaiter : IDisposable
    {
        private readonly RevisionTracker _tracker;
        private readonly RevitDispatcher _dispatcher;
        private readonly string _drawingId;
        private readonly UndoOperation _operation;
        private readonly TaskCompletionSource<ModelChange> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private Task? _idle;

        public ChangeWaiter(ToolContext context, string drawingId, UndoOperation operation)
        {
            var tracker = context.Revisions;
            _dispatcher = context.Dispatcher;
            _tracker = tracker;
            _drawingId = drawingId;
            _operation = operation;
            tracker.Changed += OnChanged;
        }

        /// <summary>The change, or null after <paramref name="timeout"/>.</summary>
        public async Task<ModelChange?> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            try
            {
                return await _completion.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return null;
            }
        }

        public void Dispose() => _tracker.Changed -= OnChanged;

        /// <summary>
        /// Waits (best effort, at most 3 s) for the Idling after the change: armed on the main thread when the change was
        /// reported, so it is not missed.
        /// </summary>
        public async Task IdleAsync()
        {
            if (Volatile.Read(ref _idle) is not { } idle)
            {
                return;
            }

            try
            {
                await idle.ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The next item waits for Revit anyway.
            }
        }

        private void OnChanged(object? sender, ModelChange change)
        {
            if (change.Operation == _operation && string.Equals(change.DrawingId, _drawingId, StringComparison.Ordinal))
            {
                if (_completion.TrySetResult(change))
                {
                    Volatile.Write(ref _idle, _dispatcher.ArmNextIdle(TimeSpan.FromSeconds(3)));
                }
            }
        }
    }
}
