using System.IO;
using System.Runtime.InteropServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Ipc;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.Plugin.Revit;

/// <summary>Revit could not run the copilot's work (a dialog, an edit mode or a long operation is in the way).</summary>
public sealed class RevitBusyException : Exception
{
    /// <summary>Creates the exception.</summary>
    public RevitBusyException(string message)
        : base(message)
    {
    }

    /// <summary>JSON-RPC error code reported to the bridge.</summary>
    public int Code => RpcErrorCodes.RevitBusy;
}

/// <summary>
/// Runs code on Revit's main thread inside a valid Revit API context, for callers on any thread (the pipe server answers
/// the MCP bridge on thread-pool threads; the panel's buttons run on the main thread but outside the API context).
/// <para>
/// <b>Mechanism.</b> One <see cref="ExternalEvent"/> (created in OnStartup, which is an API context) drains a queue of work
/// items: <see cref="InvokeAsync{T}(Func{UIApplication, T}, CancellationToken)"/> enqueues and raises the event, Revit calls
/// <see cref="Execute"/> on its main thread as soon as it is idle and no modal dialog or edit mode blocks the API. Items
/// run synchronously, one after the other; an item cannot await inside the API context (an await would resume outside
/// it), so multi-step work posts several items. Code already running inside <see cref="Execute"/> (an item calling another
/// helper) runs inline.
/// </para>
/// <para>
/// <b>Busy.</b> An item that has not started within <see cref="StartTimeout"/> fails with <see cref="RevitBusyException"/>
/// (a dialog is open, the user is sketching or placing something, or Revit is busy).
/// </para>
/// </summary>
public sealed class RevitDispatcher : IExternalEventHandler, IDisposable
{
    /// <summary>Prefix of every transaction the copilot commits (Undo list, Learn from me, undo checks).</summary>
    public const string TransactionPrefix = "AI Copilot: ";

    private static readonly AsyncLocal<string?> ExpectedDrawing = new();
    private static RevitDispatcher? _current;

    private readonly Lock _gate = new();
    private readonly Queue<WorkItem> _queue = new();
    private readonly int _mainThreadId;
    private readonly UIControlledApplication _application;
    private readonly ExternalEvent _event;
    private readonly List<TaskCompletionSource> _idleWaiters = [];
    private UIApplication? _uiApplication;
    private int _executing;
    private volatile bool _closed;

    private RevitDispatcher(UIControlledApplication application)
    {
        _application = application;
        _mainThreadId = Environment.CurrentManagedThreadId;
        _event = ExternalEvent.Create(this);
        application.Idling += OnIdling;
    }

    /// <summary>The dispatcher of this Revit session (null before start-up).</summary>
    public static RevitDispatcher? Current => Volatile.Read(ref _current);

    /// <summary>Default time an item may wait before it starts (see <see cref="StartTimeout"/>).</summary>
    public static TimeSpan DefaultStartTimeout { get; } = TimeSpan.FromSeconds(45);

    /// <summary>How long an item may wait for Revit before it fails as busy.</summary>
    public TimeSpan StartTimeout { get; set; } = DefaultStartTimeout;

    /// <summary>True when the caller is on Revit's main thread.</summary>
    public bool IsMainThread => Environment.CurrentManagedThreadId == _mainThreadId;

    /// <summary>True while an item runs inside the API context (on the main thread).</summary>
    public bool IsInApiContext => IsMainThread && Volatile.Read(ref _executing) > 0;

    /// <summary>True while a modal dialog is open in Revit (its main window is disabled). Any thread.</summary>
    public bool IsModal
    {
        get
        {
            try
            {
                var window = _application.MainWindowHandle;
                return window != IntPtr.Zero && !IsWindowEnabled(window);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>True after <see cref="Dispose"/> (Revit is closing): new items fail as busy.</summary>
    public bool IsClosed => _closed;

    /// <summary>The UIApplication, once Revit has called the dispatcher (the first idle or item).</summary>
    public UIApplication? UiApplication => Volatile.Read(ref _uiApplication);

    /// <summary>Revit's main window handle (owner for the copilot's own windows).</summary>
    public IntPtr MainWindowHandle
    {
        get
        {
            try
            {
                return _application.MainWindowHandle;
            }
            catch (Exception)
            {
                return IntPtr.Zero;
            }
        }
    }

    /// <summary>
    /// The drawing (Revit document, <see cref="DrawingDirectory"/> id) the current tool call must act on (a chat tab's
    /// model), or null for the active document. Set by the pipe handler around a tool handler; it flows (ExecutionContext)
    /// into the items the handler posts, where <see cref="RequireDocument"/> uses it.
    /// </summary>
    public static string? ExpectedDrawingId
    {
        get => ExpectedDrawing.Value;
        set => ExpectedDrawing.Value = value;
    }

    /// <summary>Creates the dispatcher. Call it once from IExternalApplication.OnStartup (an API context).</summary>
    public static RevitDispatcher Create(UIControlledApplication application)
    {
        ArgumentNullException.ThrowIfNull(application);
        var dispatcher = new RevitDispatcher(application);
        Volatile.Write(ref _current, dispatcher);
        return dispatcher;
    }

    /// <summary>Runs <paramref name="func"/> in Revit's API context and returns its result.</summary>
    /// <exception cref="RevitBusyException">Revit did not start it within <see cref="StartTimeout"/>, or is closing.</exception>
    public Task<T> InvokeAsync<T>(Func<UIApplication, T> func, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(func);
        if (IsInApiContext && UiApplication is { } app)
        {
            try
            {
                return Task.FromResult(func(app));
            }
            catch (Exception ex)
            {
                return Task.FromException<T>(ex);
            }
        }

        if (_closed)
        {
            return Task.FromException<T>(new RevitBusyException("Revit is closing."));
        }

        var item = new WorkItem<T>(func, cancellationToken);
        lock (_gate)
        {
            _queue.Enqueue(item);
        }

        item.Arm(StartTimeout, BusyMessage);
        Raise();
        return item.Task;
    }

    /// <summary>Runs <paramref name="func"/> in Revit's API context (it reaches Revit through <see cref="UiApplication"/>).</summary>
    public Task<T> InvokeAsync<T>(Func<T> func, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(func);
        return InvokeAsync(_ => func(), cancellationToken);
    }

    /// <summary>Runs <paramref name="action"/> in Revit's API context.</summary>
    public Task InvokeAsync(Action<UIApplication> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return InvokeAsync(
            app =>
            {
                action(app);
                return true;
            },
            cancellationToken);
    }

    /// <summary>Runs <paramref name="action"/> in Revit's API context.</summary>
    public Task InvokeAsync(Action action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return InvokeAsync(
            _ =>
            {
                action();
                return true;
            },
            cancellationToken);
    }

    /// <summary>
    /// Runs an asynchronous body that posts its own items (for example several write steps with a refresh in between);
    /// the body itself runs on the calling thread, never inside the API context.
    /// </summary>
    public Task<T> InvokeAsync<T>(Func<Task<T>> func, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(func);
        cancellationToken.ThrowIfCancellationRequested();
        return func();
    }

    /// <summary>Reads the chat's document (or the active one) in the API context.</summary>
    /// <exception cref="ToolException">No model is open.</exception>
    public Task<T> ReadAsync<T>(Func<Document, T> read, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(read);
        return InvokeAsync(app => read(RequireDocument(app)), cancellationToken);
    }

    /// <summary>
    /// Changes the chat's document (or the active one) in ONE undo step named "AI Copilot: <paramref name="title"/>":
    /// a transaction group around one or more transactions (see <see cref="WriteScope.Checkpoint"/>), assimilated when
    /// <paramref name="write"/> returns, rolled back when it throws or Revit reports an error. Revit warnings are removed
    /// (no dialog pops up) and returned in <see cref="WriteScope.Warnings"/>.
    /// </summary>
    /// <exception cref="ToolException">No model is open, it is read-only, or Revit rejected the change (with Revit's message).</exception>
    public Task<T> WriteAsync<T>(string title, Func<WriteScope, T> write, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(write);
        return InvokeAsync(app => RunWrite(app, RequireDocument(app), title, write), cancellationToken);
    }

    /// <summary>Runs <paramref name="write"/> on <paramref name="document"/> as one undo step. API context only.</summary>
    public static T RunWrite<T>(UIApplication app, Document document, string title, Func<WriteScope, T> write)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(write);
        if (document.IsReadOnly)
        {
            throw new ToolException($"The model '{document.Title}' is open read-only; it cannot be changed.");
        }

        if (document.IsModifiable)
        {
            throw new ToolException("Revit is in the middle of another change (a transaction is open). Try again in a moment.");
        }

        var name = TransactionPrefix + Shorten(title);
        using var group = new TransactionGroup(document, name);
        if (group.Start() != TransactionStatus.Started)
        {
            throw new ToolException("Revit did not allow a change right now (an edit mode may be active). Ask the user to finish or cancel it (Esc), then try again.");
        }

        var scope = new WriteScope(app, document, name);
        try
        {
            scope.Begin();
            var result = write(scope);
            scope.CommitCurrent();
            group.Assimilate();
            return result;
        }
        catch
        {
            scope.RollBackCurrent();
            if (group.HasStarted() && !group.HasEnded())
            {
                group.RollBack();
            }

            throw;
        }
    }

    /// <summary>
    /// The document the current tool call acts on: the chat's own document when <see cref="ExpectedDrawingId"/> is set
    /// (Revit can change a document that is not the active one), otherwise the active document. API context only.
    /// </summary>
    /// <exception cref="ToolException">No model is open, or the chat's model was closed.</exception>
    public static Document RequireDocument(UIApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (ExpectedDrawing.Value is { } expected)
        {
            return DrawingDirectory.Find(app, expected)
                ?? throw new ToolException("The Revit model this chat works on was closed, so nothing was done. Tell the user; they can reopen it and start a new chat tab on it.");
        }

        return app.ActiveUIDocument?.Document
            ?? throw new ToolException("No model is open in Revit. Ask the user to open or create a project (File > New > Project), then try again.");
    }

    /// <summary>The active document of the current call's UIApplication (dispatcher's), or the expected one.</summary>
    public static Document RequireActiveDocument()
    {
        var app = Current?.UiApplication ?? throw new ToolException("Revit is not ready yet. Try again in a moment.");
        return RequireDocument(app);
    }

    /// <summary>
    /// Completes on Revit's next Idling event (Revit has caught up, for example after a posted command ran).
    /// </summary>
    /// <exception cref="TimeoutException">No idle notification arrived within <paramref name="timeout"/>.</exception>
    public async Task NextIdleAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _idleWaiters.Add(waiter);
        }

        try
        {
            await waiter.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _idleWaiters.Remove(waiter);
            }
        }
    }

    /// <inheritdoc />
    public void Execute(UIApplication app)
    {
        Volatile.Write(ref _uiApplication, app);
        Interlocked.Increment(ref _executing);
        try
        {
            while (true)
            {
                WorkItem? item;
                lock (_gate)
                {
                    if (!_queue.TryDequeue(out item))
                    {
                        break;
                    }
                }

                if (!item.TryBegin())
                {
                    continue;
                }

                item.Run(app);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _executing);
        }
    }

    /// <inheritdoc />
    public string GetName() => "AI Copilot";

    /// <summary>Stops accepting work (Revit is closing). Items that have not started fail as busy.</summary>
    public void Dispose()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        try
        {
            _application.Idling -= OnIdling;
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not detach the Idling handler", ex);
        }

        List<WorkItem> pending;
        lock (_gate)
        {
            pending = [.. _queue];
            _queue.Clear();
        }

        foreach (var item in pending)
        {
            item.TryFail(new RevitBusyException("Revit is closing."));
        }

        try
        {
            _event.Dispose();
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not dispose the external event", ex);
        }
    }

    private void Raise()
    {
        try
        {
            var request = _event.Raise();
            if (request is ExternalEventRequest.Denied or ExternalEventRequest.TimedOut)
            {
                CopilotLog.Warn($"Revit answered {request} to the copilot's external event.");
            }
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not raise the copilot's external event", ex);
        }
    }

    private void OnIdling(object? sender, IdlingEventArgs e)
    {
        if (sender is UIApplication app)
        {
            Volatile.Write(ref _uiApplication, app);
        }

        TaskCompletionSource[] waiters;
        bool pending;
        lock (_gate)
        {
            waiters = [.. _idleWaiters];
            _idleWaiters.Clear();
            pending = _queue.Count > 0;
        }

        foreach (var waiter in waiters)
        {
            waiter.TrySetResult();
        }

        // An item queued while the event was being executed may have missed its Raise: raise again.
        if (pending && !_event.IsPending)
        {
            Raise();
        }
    }

    private string BusyMessage() => IsModal
        ? "Revit is busy: a dialog is open in Revit. Ask the user to close it, then try again."
        : "Revit is busy (the user may be sketching, placing an element, editing a family or in another command, or Revit is still working). Ask the user to finish or cancel it (Esc twice), then try again.";

    private static string Shorten(string title)
    {
        var text = title.Trim().Replace('\n', ' ').Replace('\r', ' ');
        return text.Length <= 80 ? text : text[..77] + "...";
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr hWnd);

    private abstract class WorkItem
    {
        private const int Pending = 0;
        private const int Started = 1;
        private const int Abandoned = 2;
        private int _state;

        public bool TryBegin() => Interlocked.CompareExchange(ref _state, Started, Pending) == Pending;

        public bool TryAbandon() => Interlocked.CompareExchange(ref _state, Abandoned, Pending) == Pending;

        public abstract void Run(UIApplication app);

        public abstract bool TryFail(Exception error);
    }

    private sealed class WorkItem<T> : WorkItem
    {
        private readonly Func<UIApplication, T> _body;
        private readonly TaskCompletionSource<T> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationToken _cancellationToken;
        private readonly ExecutionContext? _context;
        private CancellationTokenRegistration _registration;
        private Timer? _timer;

        public WorkItem(Func<UIApplication, T> body, CancellationToken cancellationToken)
        {
            _body = body;
            _cancellationToken = cancellationToken;

            // The body runs later on Revit's main thread (external event), which does not carry the caller's async-local
            // state: capture it so ExpectedDrawingId, the chat's session id (recovery journal) etc. are seen in the body.
            _context = ExecutionContext.Capture();
        }

        public Task<T> Task => _completion.Task;

        public void Arm(TimeSpan startTimeout, Func<string> busyMessage)
        {
            if (_cancellationToken.CanBeCanceled)
            {
                _registration = _cancellationToken.Register(() =>
                {
                    if (TryAbandon())
                    {
                        _completion.TrySetCanceled(_cancellationToken);
                        Cleanup();
                    }
                });
            }

            _timer = new Timer(
                _ =>
                {
                    if (TryAbandon())
                    {
                        _completion.TrySetException(new RevitBusyException(busyMessage()));
                        Cleanup();
                    }
                },
                null,
                startTimeout,
                Timeout.InfiniteTimeSpan);
        }

        public override void Run(UIApplication app)
        {
            Cleanup();
            try
            {
                _completion.TrySetResult(_context is null ? _body(app) : RunInCallerContext(app));
            }
            catch (Exception ex)
            {
                _completion.TrySetException(ex);
            }
        }

        private T RunInCallerContext(UIApplication app)
        {
            // ExecutionContext.Run restores Revit's own context afterwards and lets the body's exception through.
            var result = default(T)!;
            ExecutionContext.Run(_context!, _ => result = _body(app), null);
            return result;
        }

        public override bool TryFail(Exception error)
        {
            if (!TryAbandon())
            {
                return false;
            }

            Cleanup();
            return _completion.TrySetException(error);
        }

        private void Cleanup()
        {
            _timer?.Dispose();
            _registration.Dispose();
        }
    }
}

/// <summary>
/// One copilot write (one undo step): the document, the current transaction, the warnings Revit reported (removed so no
/// dialog appears), and <see cref="Checkpoint"/> to show progress in the middle of a long write (Watch mode).
/// </summary>
public sealed class WriteScope
{
    private readonly WarningCollector _collector = new();
    private readonly string _name;
    private Transaction? _transaction;
    private int _steps;

    internal WriteScope(UIApplication app, Document document, string name)
    {
        Application = app;
        Document = document;
        _name = name;
    }

    /// <summary>The Revit application.</summary>
    public UIApplication Application { get; }

    /// <summary>The document being changed.</summary>
    public Document Document { get; }

    /// <summary>The UI document of <see cref="Document"/> when it is the active one, else null.</summary>
    public UIDocument? UiDocument =>
        Application.ActiveUIDocument is { } active && active.Document.Equals(Document) ? active : null;

    /// <summary>Warnings Revit reported during this write (already dismissed).</summary>
    public IReadOnlyList<string> Warnings => _collector.Warnings;

    /// <summary>
    /// Pause between visible steps of <see cref="Checkpoint"/> (Watch mode); zero = no pause. Set by the tool from the
    /// panel's Watch / Fast switch.
    /// </summary>
    public TimeSpan StepPause { get; set; }

    /// <summary>
    /// Commits what was done so far (still one undo step: the whole write is one transaction group), redraws the active
    /// view so the user sees it, waits <see cref="StepPause"/>, and starts the next transaction.
    /// </summary>
    /// <exception cref="ToolException">Revit rejected the changes so far.</exception>
    public void Checkpoint()
    {
        CommitCurrent();
        try
        {
            UiDocument?.RefreshActiveView();
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not refresh the active view", ex);
        }

        if (StepPause > TimeSpan.Zero)
        {
            Thread.Sleep(StepPause);
        }

        Begin();
    }

    /// <summary>Regenerates the document inside the current transaction (geometry up to date).</summary>
    public void Regenerate() => Document.Regenerate();

    /// <summary>
    /// Commits the current transaction, runs <paramref name="action"/> with NO transaction open (for Revit edit scopes
    /// such as <c>StairsEditScope</c> or <c>SketchEditScope</c>, which start their own transactions; still inside this
    /// write's transaction group, so still one undo step), then starts the next transaction.
    /// </summary>
    /// <param name="action">Code that opens and commits its own transactions; pass <see cref="FailuresPreprocessor"/>
    /// to their failure handling so warnings are collected here.</param>
    public void Suspend(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        CommitCurrent();
        action();
        Begin();
    }

    /// <summary>The preprocessor that dismisses warnings into <see cref="Warnings"/> and rolls back on errors.</summary>
    public IFailuresPreprocessor FailuresPreprocessor => _collector;

    internal void Begin()
    {
        _steps++;
        var transaction = new Transaction(Document, _steps == 1 ? _name : _name + " (" + _steps + ")");
        var options = transaction.GetFailureHandlingOptions();
        options.SetFailuresPreprocessor(_collector);
        options.SetClearAfterRollback(true);
        transaction.SetFailureHandlingOptions(options);
        if (transaction.Start() != TransactionStatus.Started)
        {
            transaction.Dispose();
            throw new ToolException("Revit did not allow a change right now. Ask the user to finish or cancel what they are doing (Esc), then try again.");
        }

        _transaction = transaction;
    }

    internal void CommitCurrent()
    {
        if (_transaction is not { } transaction)
        {
            return;
        }

        _transaction = null;
        using (transaction)
        {
            var status = transaction.Commit();
            if (status != TransactionStatus.Committed)
            {
                var errors = _collector.Errors.Count > 0 ? string.Join(" ", _collector.Errors) : "Revit rolled the change back.";
                throw new ToolException("Revit rejected the change: " + errors);
            }
        }
    }

    internal void RollBackCurrent()
    {
        if (_transaction is not { } transaction)
        {
            return;
        }

        _transaction = null;
        using (transaction)
        {
            if (transaction.HasStarted() && !transaction.HasEnded())
            {
                transaction.RollBack();
            }
        }
    }

    private sealed class WarningCollector : IFailuresPreprocessor
    {
        public List<string> Warnings { get; } = [];

        public List<string> Errors { get; } = [];

        public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
        {
            var hasError = false;
            foreach (var failure in failuresAccessor.GetFailureMessages())
            {
                var text = failure.GetDescriptionText();
                if (failure.GetSeverity() == FailureSeverity.Warning)
                {
                    if (!Warnings.Contains(text))
                    {
                        Warnings.Add(text);
                    }

                    failuresAccessor.DeleteWarning(failure);
                }
                else
                {
                    hasError = true;
                    if (!Errors.Contains(text))
                    {
                        Errors.Add(text);
                    }
                }
            }

            return hasError ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }
}
