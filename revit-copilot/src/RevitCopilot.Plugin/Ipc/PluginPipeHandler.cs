using System.Text.Json.Nodes;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Interaction;
using RevitCopilot.Core.Ipc;
using RevitCopilot.Core.Json;
using RevitCopilot.Core.Panel;
using RevitCopilot.Core.Recovery;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Recovery;
using RevitCopilot.Plugin.Revit;
using RevitCopilot.Plugin.Tools;
using RevitCopilot.Plugin.ViewModels;

namespace RevitCopilot.Plugin.Ipc;

/// <summary>
/// Answers the MCP bridge on the named pipe (thread-pool threads): server info, tools.list from the
/// <see cref="ToolRegistry"/>, tools.call (schema validation -&gt; approval for Destructive tools -&gt; the handler) and the
/// panel methods ui.askUser / ui.updatePlan. Every tool result carries the current drawing revision.
/// <para>
/// <b>Chat tabs.</b> Each call carries the chat session (tab) it belongs to (bridge <c>--session</c>). Question cards,
/// plan updates, approvals and the activity rows go to that tab; tool calls act on that tab's drawing; Stop in that tab
/// cancels its calls (<see cref="CopilotSession.TurnToken"/>). Calls without a session (the user's own MCP clients) use
/// the active tab and the active drawing, as before.
/// </para>
/// <para>
/// <b>Taking turns.</b> Every tool that changes something (any risk other than Read) waits in
/// <see cref="CopilotBackend.DrawingQueue"/>, first come first served, and when its turn comes the tab's model is made the
/// active one when possible (the result says so). Read tools run at once when the tab's model is the active one;
/// otherwise they also take a turn.
/// </para>
/// </summary>
public sealed class PluginPipeHandler : IPipeHandler
{
    /// <summary>Server name reported to clients after auth.</summary>
    public const string ServerName = "RevitCopilot.Plugin";

    private static readonly TimeSpan RevealTimeout = TimeSpan.FromSeconds(5);

    // Job journal: the argument lists whose items are a call's steps, and the item fields that name a step.
    private static readonly string[] JournalListKeys = ["items", "operations"];
    private static readonly string[] JournalStepKeys = ["type", "op", "kind", "category"];
    private const int MaxJournalSteps = 200;

    private readonly ToolRegistry _registry;
    private readonly RevitDispatcher _dispatcher;
    private readonly RevisionTracker _revisions;
    private readonly CopilotBackend _backend;
    private readonly Func<string?, CancellationToken, Task>? _revealPanel;

    /// <summary>Creates the handler.</summary>
    /// <param name="registry">The plug-in's tools.</param>
    /// <param name="dispatcher">Revit main-thread dispatcher.</param>
    /// <param name="revisions">Drawing revision counter.</param>
    /// <param name="backend">Panel backend: chat sessions, approvals, questions, plan, the turn queue and the Revit info.</param>
    /// <param name="revealPanel">
    /// Shows the chat palette (and, when it was hidden, the tab of the given session) before a question or approval card
    /// is added to it (the AI may run while the palette is hidden); null = never.
    /// </param>
    public PluginPipeHandler(
        ToolRegistry registry,
        RevitDispatcher dispatcher,
        RevisionTracker revisions,
        CopilotBackend backend,
        Func<string?, CancellationToken, Task>? revealPanel = null)
    {
        _registry = registry;
        _dispatcher = dispatcher;
        _revisions = revisions;
        _backend = backend;
        _revealPanel = revealPanel;
    }

    /// <inheritdoc />
    public AuthResult GetServerInfo()
    {
        var revit = _backend.Revit;
        return new AuthResult
        {
            ServerName = ServerName,
            ServerVersion = RevitHost.PluginVersion,
            Pid = revit.Pid,
            RevitVersion = revit.RevitVersion,
            DocumentTitle = revit.DocumentTitle,
        };
    }

    /// <inheritdoc />
    public Task<ToolsListResult> ListToolsAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new ToolsListResult { Tools = _registry.Definitions });

    /// <inheritdoc />
    public async Task<ToolResult> CallToolAsync(ToolsCallParams call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (!_registry.TryGet(call.Name, out var spec))
        {
            return WithRevision(ToolResult.Fail(
                $"Unknown Revit tool '{call.Name}'. Available: {string.Join(", ", _registry.Definitions.Select(d => d.Name))}."));
        }

        var arguments = call.Arguments ?? [];
        var errors = JsonSchemaValidator.Validate(spec.Definition.InputSchema, arguments);
        if (errors.Count > 0)
        {
            return WithRevision(ToolResult.Fail($"Invalid arguments for {spec.Definition.Name}. Fix them and call again.", errors));
        }

        var session = _backend.ResolveSession(call.SessionId, out var closed);
        if (closed)
        {
            CopilotLog.Info($"Tool {call.Name} ({call.CallId}) refused: chat session {call.SessionId} is closed.");
            return WithRevision(ToolResult.Fail("The chat tab that made this call was closed in the AI Copilot panel, so nothing was done. Stop here."));
        }

        // A panel tab's calls end with its turn: Stop in that tab cancels them (waiting in the queue or typing).
        var routed = call.SessionId is not null && session is not null;
        using var linked = routed
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session!.TurnToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = linked.Token;

        if (spec.Definition.Risk == ToolRisk.Destructive && !await ApproveDestructiveAsync(session, spec, arguments, token).ConfigureAwait(false))
        {
            return WithRevision(ToolResult.Fail(
                $"The user did not approve '{spec.Definition.Title}'. Do not retry it; ask the user what to do instead."));
        }

        var started = DateTime.UtcNow;
        var name = spec.Definition.Name;
        var context = new ToolContext(_dispatcher, _revisions, spec.Definition, call.CallId, (request, ct) => RequestApprovalAsync(session, request, ct));
        var sink = session?.Ui as IToolActivitySink;
        Notify(() => sink?.OnToolCallStarting(name, arguments));
        try
        {
            var target = routed ? await TargetDrawingAsync(session!, token).ConfigureAwait(false) : null;
            var result = WithRevision(await RunAsync(spec, context, arguments, routed ? session!.Id : null, target, token).ConfigureAwait(false));
            CopilotLog.Info($"Tool {name} ({call.CallId}{(routed ? ", " + session!.Id : string.Empty)}) {(result.Success ? "ok" : "failed")} in {(DateTime.UtcNow - started).TotalMilliseconds:0} ms: {result.Message}");
            return Finished(sink, name, arguments, result);
        }
        catch (ToolException ex)
        {
            CopilotLog.Info($"Tool {name} ({call.CallId}) rejected: {ex.Message}");
            return Finished(sink, name, arguments, WithRevision(ToolResult.Fail(ex.Message)));
        }
        catch (RevitBusyException ex)
        {
            CopilotLog.Warn($"Tool {name} ({call.CallId}): {ex.Message}");
            Finished(sink, name, arguments, WithRevision(ToolResult.Fail(ex.Message)));
            throw new JsonRpcException(RpcErrorCodes.RevitBusy, ex.Message);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            CopilotLog.Info($"Tool {name} ({call.CallId}) cancelled.");
            Finished(sink, name, arguments, WithRevision(ToolResult.Fail("Cancelled.")));
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            // Stopped in the panel: the CLI is being stopped too; answer instead of leaving the call open.
            return WithRevision(ToolResult.Fail("Stopped by the user in the AI Copilot panel. Do not continue."));
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            CopilotLog.Warn($"Tool {name} ({call.CallId}) Revit error {ex.GetType().Name}", ex);
            return Finished(sink, name, arguments, WithRevision(ToolResult.Fail($"Revit error in {name} ({ex.GetType().Name}): {ex.Message}")));
        }
        catch (Exception ex)
        {
            CopilotLog.Error($"Tool {name} ({call.CallId}) crashed", ex);
            return Finished(sink, name, arguments, WithRevision(ToolResult.Fail($"Unexpected error in {name}: {ex.GetType().Name}: {ex.Message}")));
        }
    }

    /// <inheritdoc />
    public Task<QuestionResponse> AskUserAsync(QuestionRequest request, CancellationToken cancellationToken) =>
        AskUserAsync(request, null, cancellationToken);

    /// <inheritdoc />
    public async Task<QuestionResponse> AskUserAsync(QuestionRequest request, string? sessionId, CancellationToken cancellationToken)
    {
        var session = _backend.ResolveSession(sessionId, out var closed)
            ?? throw new UiUnavailableException(closed
                ? "The chat tab of this conversation was closed in the AI Copilot panel. Stop here."
                : "The AI Copilot panel is not available to show questions. Ask the user in your reply instead.");
        using var linked = sessionId is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.TurnToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var answer = session.AskUserAsync(request, linked.Token);
        if (!answer.IsCompleted)
        {
            await RevealPanelAsync(session.Id, linked.Token).ConfigureAwait(false);
        }

        return await answer.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task UpdatePlanAsync(PlanUpdate plan, CancellationToken cancellationToken) =>
        UpdatePlanAsync(plan, null, cancellationToken);

    /// <inheritdoc />
    public Task UpdatePlanAsync(PlanUpdate plan, string? sessionId, CancellationToken cancellationToken)
    {
        var session = _backend.ResolveSession(sessionId, out _);
        if (session?.Ui is null)
        {
            throw new UiUnavailableException("The AI Copilot panel is not open, so the task list cannot be shown. Continue without it.");
        }

        session.UpdatePlan(plan);

        // The job journal (crash recovery) keeps the latest task list so an unfinished job can be resumed later.
        RevitCopilot.Plugin.Recovery.RecoveryHooks.PlanUpdated(_dispatcher, sessionId, session?.Drawing?.Id, plan);
        return Task.CompletedTask;
    }

    // The chat's drawing; a chat created while no drawing was open binds to the active drawing on its first call.
    private async Task<DrawingRef?> TargetDrawingAsync(CopilotSession session, CancellationToken cancellationToken)
    {
        if (session.Drawing is { } drawing)
        {
            return drawing;
        }

        var active = await _dispatcher.InvokeAsync(app => DrawingDirectory.Active(app), cancellationToken).ConfigureAwait(false);
        return active is null ? null : session.BindDrawing(active);
    }

    private async Task<ToolResult> RunAsync(ToolSpec spec, ToolContext context, JsonObject arguments, string? owner, DrawingRef? target, CancellationToken cancellationToken)
    {
        var typing = spec.Definition.Risk != ToolRisk.Read;
        if (!typing)
        {
            if (target is null)
            {
                return await RunHandlerAsync(spec, context, arguments, null, owner, cancellationToken).ConfigureAwait(false);
            }

            // Reading needs no turn while the chat's drawing is the active one (also during another chat's command in it).
            if (!target.IsClosed && await _dispatcher.InvokeAsync(() => DrawingDirectory.IsActive(target.Id), cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    return await RunHandlerAsync(spec, context, arguments, target.Id, owner, cancellationToken).ConfigureAwait(false);
                }
                catch (DrawingNotActiveException)
                {
                    // Another chat switched drawings in between: take a turn, which switches back.
                }
            }
        }

        var label = Label(spec, arguments);
        using var turn = await _backend.DrawingQueue.EnterAsync(owner, label, cancellationToken).ConfigureAwait(false);

        // From here the copilot types, switches drawings or changes the drawing: "Learn from me" must not record it.
        using var copilotWorking = RevitCopilot.Core.Learning.CopilotActivity.Shared.Begin();
        string? note = null;
        if (target is not null)
        {
            note = await _dispatcher.InvokeAsync(() => DrawingDirectory.ActivateAsync(_dispatcher, target, cancellationToken), cancellationToken).ConfigureAwait(false);
        }

        var result = await RunHandlerAsync(spec, context, arguments, target?.Id, owner, cancellationToken).ConfigureAwait(false);
        return note is null ? result : result with { Message = string.IsNullOrWhiteSpace(result.Message) ? note : note + " " + result.Message };
    }

    private static async Task<ToolResult> RunHandlerAsync(ToolSpec spec, ToolContext context, JsonObject arguments, string? drawingId, string? owner, CancellationToken cancellationToken)
    {
        // Flow into every main-thread item the handler posts: they refuse to act on another drawing, and the job journal
        // (crash recovery) records the call under the chat session that made it.
        RevitDispatcher.ExpectedDrawingId = drawingId;
        RevitCopilot.Plugin.Recovery.RecoveryContext.SessionId = owner;

        // The job journal: every call that may change the model is recorded before it runs (queued ahead of the handler's
        // own Revit work) and when it ends. Never awaited here, so journaling can neither delay nor break the call.
        var journal = spec.Definition.Risk == ToolRisk.Read ? null : BeginJournal(spec, context, arguments, drawingId, owner, cancellationToken);
        try
        {
            var result = await spec.Handler(context, arguments, cancellationToken).ConfigureAwait(false);
            EndJournal(journal, result.Success ? JournalRunStatus.Completed : JournalRunStatus.Failed, result.Success ? null : result.Message);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            EndJournal(journal, JournalRunStatus.Cancelled, "Stopped by the user (or the AI client went away).");
            throw;
        }
        catch (Exception ex)
        {
            EndJournal(journal, JournalRunStatus.Failed, ex.Message);
            throw;
        }
        finally
        {
            RevitDispatcher.ExpectedDrawingId = null;
            RevitCopilot.Plugin.Recovery.RecoveryContext.SessionId = null;
        }
    }

    // Starts journaling a model-changing call in Revit's API context (the chat's model, else the active one): its title
    // (the title argument, else the tool name) and its steps (the "type" / "op" of each item or operation, else the tool
    // name). Null or a faulted task when it cannot be journaled; never throws.
    private static JournalStart? BeginJournal(ToolSpec spec, ToolContext context, JsonObject arguments, string? drawingId, string? owner, CancellationToken cancellationToken)
    {
        try
        {
            var name = spec.Definition.Name;
            var title = CopilotJson.TryGetString(arguments["title"]) is { Length: > 0 } given && !string.IsNullOrWhiteSpace(given) ? given.Trim() : name;
            var steps = JournalSteps(name, arguments);
            var run = context.Dispatcher.InvokeAsync(
                app =>
                {
                    var document = drawingId is null ? app.ActiveUIDocument?.Document : DrawingDirectory.Find(app, drawingId);
                    if (document is null)
                    {
                        return null;
                    }

                    // The model's newest checkpoint: get_resume_info names it when this call is the one that did not finish.
                    var checkpoint = CheckpointService.NamesOf(DrawingDirectory.IdOf(document)).FirstOrDefault();
                    return RecoveryJournal.BeginRun(owner, document, title, steps, checkpoint);
                },
                cancellationToken);
            return new JournalStart(run, steps.Count);
        }
        catch (Exception ex)
        {
            CopilotLog.Warn($"Job journal: could not start journaling {spec.Definition.Name}", ex);
            return null;
        }
    }

    private static List<string> JournalSteps(string toolName, JsonObject arguments)
    {
        foreach (var key in JournalListKeys)
        {
            if (arguments[key] is JsonArray { Count: > 0 } list)
            {
                return [.. list.Take(MaxJournalSteps).Select(node => node is JsonObject item ? JournalStepName(item) ?? toolName : toolName)];
            }
        }

        return [toolName];
    }

    private static string? JournalStepName(JsonObject item)
    {
        foreach (var key in JournalStepKeys)
        {
            if (CopilotJson.TryGetString(item[key]) is { Length: > 0 } text && !string.IsNullOrWhiteSpace(text))
            {
                return text.Trim();
            }
        }

        return null;
    }

    // Records how the call ended once its start is recorded (a continuation, so the order is kept and nothing waits).
    private static void EndJournal(JournalStart? journal, JournalRunStatus status, string? reason)
    {
        if (journal is null)
        {
            return;
        }

        var steps = journal.Steps;
        _ = journal.Run.ContinueWith(
            task =>
            {
                if (task.Status == TaskStatus.RanToCompletion && task.Result is { } run)
                {
                    run.End(status, status == JournalRunStatus.Completed ? Enumerable.Range(1, steps) : [], reason);
                }
                else if (task.Exception is { } error)
                {
                    CopilotLog.Info("Job journal: the start of a call was not recorded: " + error.GetBaseException().Message);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
    }

    private static string Label(ToolSpec spec, JsonObject arguments)
    {
        try
        {
            if (arguments["title"] is JsonValue value && value.TryGetValue<string>(out var title) && !string.IsNullOrWhiteSpace(title))
            {
                return title.Trim();
            }
        }
        catch (InvalidOperationException)
        {
            // Not a string.
        }

        return spec.Definition.Title;
    }

    private async Task<ApprovalDecision> RequestApprovalAsync(CopilotSession? session, ApprovalRequest request, CancellationToken cancellationToken)
    {
        if (session is null)
        {
            throw new UiUnavailableException("The AI Copilot panel is not available to approve this action.");
        }

        // Auto-approved requests ("Always", or the panel's auto-approve mode) complete at once: only a card that waits for
        // the user brings the palette up.
        var decision = session.RequestApprovalAsync(request, cancellationToken);
        if (!decision.IsCompleted)
        {
            await RevealPanelAsync(session.Id, cancellationToken).ConfigureAwait(false);
        }

        return await decision.ConfigureAwait(false);
    }

    private async Task RevealPanelAsync(string? sessionId, CancellationToken cancellationToken)
    {
        if (_revealPanel is null)
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RevealTimeout);
        try
        {
            await _revealPanel(sessionId, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is RevitBusyException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // The card is still added to the (hidden) panel; the user sees it when they open the panel.
            CopilotLog.Info("Could not show the AI Copilot panel for a question or approval: " + ex.Message);
        }
    }

    private async Task<bool> ApproveDestructiveAsync(CopilotSession? session, ToolSpec spec, JsonObject arguments, CancellationToken cancellationToken)
    {
        var request = new ApprovalRequest
        {
            ToolName = spec.Definition.Name,
            ToolTitle = spec.Definition.Title,
            Summary = $"{spec.Definition.Title}: the AI wants to run '{spec.Definition.Name}', which can delete or overwrite work.",
            Risk = spec.Definition.Risk,
            ArgumentsJson = arguments.ToJsonString(),
        };
        try
        {
            var decision = await RequestApprovalAsync(session, request, cancellationToken).ConfigureAwait(false);
            return decision is ApprovalDecision.Approve or ApprovalDecision.AlwaysApprove;
        }
        catch (UiUnavailableException ex)
        {
            CopilotLog.Info($"Destructive tool {spec.Definition.Name} refused: {ex.Message}");
            return false;
        }
    }

    private ToolResult WithRevision(ToolResult result) => result with { Revision = _revisions.Current };

    // Tells the panel (when it is attached) what ran, so it can show each typed command and the capture_view picture.
    private static ToolResult Finished(IToolActivitySink? sink, string name, JsonObject arguments, ToolResult result)
    {
        Notify(() => sink?.OnToolCallFinished(name, arguments, result));
        return result;
    }

    private static void Notify(Action report)
    {
        try
        {
            report();
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("The panel could not show a tool call", ex);
        }
    }

    // A call whose start is being journaled: the run (once recorded) and its number of steps.
    private sealed record JournalStart(Task<JournaledRun?> Run, int Steps);
}
