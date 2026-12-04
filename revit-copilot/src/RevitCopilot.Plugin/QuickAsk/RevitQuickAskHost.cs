using System.Text.Json.Nodes;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Panel;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Interaction;
using RevitCopilot.Plugin.Revit;
using RevitCopilot.Plugin.Tools;
using RevitCopilot.Plugin.ViewModels;

namespace RevitCopilot.Plugin.QuickAsk;

/// <summary>
/// The Revit tools whose successful call is ONE copilot undo step ("AI Copilot: ..." transaction group): what Quick
/// Ask's Undo counts in the request's activity rows and hands to the <c>undo</c> tool. Tools that change no model
/// element (views switched, selection, files, knowledge, checkpoints) are left out, so Undo never takes back more than
/// the request did.
/// </summary>
public static class QuickAskUndoSteps
{
    /// <summary>The Revit tool that takes back the copilot's last calls (Edit / Recovery part): <c>{count}</c>.</summary>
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
/// <item><b>Undo</b>: waits for its turn in <see cref="CopilotBackend.DrawingQueue"/> like a tool call, switches to the
/// chat's model when needed and runs the Revit <c>undo</c> tool (<see cref="QuickAskUndoSteps.UndoTool"/>) with
/// <c>{count}</c> = the request's model-changing calls, exactly as if the AI had called it (the tool refuses when the
/// newest undo step is the user's).</item>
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
        _ = _dispatcher.InvokeAsync(app => pane.Reveal(app, sessionId)).ContinueWith(
            t => CopilotLog.Warn("Quick Ask: could not show the chat panel", t.Exception),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    public Task<QuickAskUndoResult> UndoAsync(ChatViewModel chat, int calls, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(chat);
        if (calls <= 0)
        {
            return Task.FromResult(new QuickAskUndoResult(false, "this request changed nothing in the model."));
        }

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
        if (drawing is { IsClosed: true })
        {
            return Task.FromResult(new QuickAskUndoResult(false, $"'{drawing.Title}' was closed."));
        }

        var arguments = new JsonObject { ["count"] = calls };
        var errors = JsonSchemaValidator.Validate(spec.Definition.InputSchema, arguments);
        if (errors.Count > 0)
        {
            CopilotLog.Warn("Quick Ask: the undo tool refused {count}: " + string.Join(" ", errors));
            return Task.FromResult(new QuickAskUndoResult(false, "undo could not be asked for; use Revit's Undo (Ctrl+Z)."));
        }

        // Like a tool call of the chat: off the UI thread, in the chat's turn, on the chat's model.
        return Task.Run(() => RunUndoAsync(backend, revisions, spec, arguments, session?.Id, drawing, calls, cancellationToken), cancellationToken);
    }

    public void ReturnFocusToDrawing()
    {
        // Closing the box gives activation back to Revit's main window, which puts the keyboard back where it was (the
        // view); make sure of it without ever taking the foreground from another application.
        QuickAskNative.ActivateIfOwnForeground(_dispatcher.MainWindowHandle);
    }

    private async Task<QuickAskUndoResult> RunUndoAsync(
        CopilotBackend backend,
        RevisionTracker revisions,
        ToolSpec spec,
        JsonObject arguments,
        string? sessionId,
        DrawingRef? drawing,
        int calls,
        CancellationToken cancellationToken)
    {
        try
        {
            using var turn = await backend.DrawingQueue.EnterAsync(sessionId, "Undo (Quick Ask)", cancellationToken).ConfigureAwait(false);
            using var copilotWorking = Core.Learning.CopilotActivity.Shared.Begin();
            string? note = null;
            if (drawing is not null)
            {
                note = await DrawingDirectory.ActivateAsync(_dispatcher, drawing, cancellationToken).ConfigureAwait(false);
            }

            RevitDispatcher.ExpectedDrawingId = drawing?.Id;
            Recovery.RecoveryContext.SessionId = sessionId;
            try
            {
                var context = new ToolContext(_dispatcher, revisions, spec.Definition, "quickask-undo", requestApproval: null);
                var result = await spec.Handler(context, arguments, cancellationToken).ConfigureAwait(false);
                var message = result.Success
                    ? result.Message ?? string.Empty
                    : string.Join(" ", new[] { result.Message }.Concat(result.Errors).Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m!.Trim()).Distinct(StringComparer.Ordinal));
                CopilotLog.Info($"Quick Ask: undo of {calls} call(s): {(result.Success ? "done" : "failed")}. {note} {message}".TrimEnd());
                return new QuickAskUndoResult(result.Success, message);
            }
            finally
            {
                RevitDispatcher.ExpectedDrawingId = null;
                Recovery.RecoveryContext.SessionId = null;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new QuickAskUndoResult(false, "it took too long (Revit stayed busy).");
        }
        catch (ToolException ex)
        {
            CopilotLog.Info("Quick Ask: undo refused: " + ex.Message);
            return new QuickAskUndoResult(false, ex.Message);
        }
        catch (RevitBusyException ex)
        {
            CopilotLog.Info("Quick Ask: undo waited too long: " + ex.Message);
            return new QuickAskUndoResult(false, ex.Message);
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Quick Ask: undo failed", ex);
            return new QuickAskUndoResult(false, ex.Message);
        }
    }
}
