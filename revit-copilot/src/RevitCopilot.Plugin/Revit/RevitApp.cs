using System.Globalization;
using System.IO;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using RevitCopilot.Core;
using RevitCopilot.Core.Agents;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Ipc;
using RevitCopilot.Core.Json;
using RevitCopilot.Core.Panel;
using RevitCopilot.Plugin.Ipc;
using RevitCopilot.Plugin.Pane;
using RevitCopilot.Plugin.Tools;
using RevitCopilot.Plugin.Views;

namespace RevitCopilot.Plugin.Revit;

/// <summary>
/// The add-in entry point (IExternalApplication), loaded by Revit at start-up from RevitCopilot.addin.
/// <para>
/// OnStartup (Revit's main thread, an API context): log, the ExternalEvent dispatcher, the model revision tracker, the
/// tool registry, the panel backend (CLI runners + bridge launch), the dockable chat pane (Revit only accepts dockable
/// panes during start-up), the ribbon tab "AI Copilot", the pipe server and the discovery file (keyed by the Revit pid,
/// random token). On the first Idling: crash-recovery offers and Quick Ask. OnShutdown: stops the pipe, deletes the
/// discovery file, releases handlers. Nothing ever escapes into Revit: failures are logged (addin.log).
/// </para>
/// </summary>
public sealed class RevitApp : IExternalApplication
{
    /// <summary>Name of the ribbon tab.</summary>
    public const string RibbonTabName = "AI Copilot";

    private static RevitApp? _current;
    private readonly Lock _gate = new();
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private readonly Dictionary<int, string> _closing = [];
    private UIControlledApplication? _application;
    private RevitDispatcher? _dispatcher;
    private RevisionTracker? _revisions;
    private ToolRegistry? _tools;
    private CopilotBackend? _backend;
    private PipeServer? _pipe;
    private PaneHost? _pane;
    private string? _pipeName;
    private string? _token;
    private string? _instanceFile;
    private string? _startupError;
    private bool _firstIdleDone;
    private volatile Core.Panel.DrawingRef? _activeDrawing;

    /// <summary>The running instance (null before OnStartup).</summary>
    public static RevitApp? Current => Volatile.Read(ref _current);

    /// <summary>Revit's controlled application (start-up object; events, dockable panes).</summary>
    public UIControlledApplication? Application => _application;

    /// <summary>API-context dispatcher (null when start-up failed).</summary>
    public RevitDispatcher? Dispatcher => _dispatcher;

    /// <summary>The tool registry (null when start-up failed).</summary>
    public ToolRegistry? Tools => _tools;

    /// <summary>The panel backend (null when start-up failed).</summary>
    public CopilotBackend? Backend => _backend;

    /// <summary>The dockable pane host (null when start-up failed).</summary>
    public PaneHost? Pane => _pane;

    /// <summary>Model revision counter (null when start-up failed).</summary>
    public RevisionTracker? Revisions => _revisions;

    /// <summary>The "Learn from me" recorder (null when it could not start).</summary>
    public Learning.IUserActionRecorder? Recorder { get; private set; }

    /// <summary>The composer's Point button and selection chip (null when they could not start).</summary>
    public Interaction.IDrawingInteraction? Interaction { get; private set; }

    /// <summary>Full pipe path (\\.\pipe\RevitCopilot-&lt;pid&gt;), once the pipe server runs.</summary>
    public string? PipePath => _pipeName is null ? null : PipeNames.FullPath(_pipeName);

    /// <summary>Number of bridge processes connected and authenticated.</summary>
    public int ConnectedClients => _pipe?.AuthenticatedClientCount ?? 0;

    /// <summary>Why start-up failed, if it did.</summary>
    public string? StartupError => _startupError;

    /// <inheritdoc />
    public Result OnStartup(UIControlledApplication application)
    {
        Volatile.Write(ref _current, this);
        _application = application;
        try
        {
            CopilotLog.Initialize(Path.Combine(AppPaths.Logs, "addin.log"));
            RevitHost.Initialize(application);
            CopilotLog.Info($"AI Copilot {RevitHost.PluginVersion} starting in {RevitHost.ProductName} ({RevitHost.Release}), pid {RevitHost.ProcessId}, .NET {Environment.Version}.");
            StartServices(application);
        }
        catch (Exception ex)
        {
            _startupError = ex.Message;
            CopilotLog.Error("AI Copilot failed to start", ex);
        }

        try
        {
            CreateRibbon(application);
        }
        catch (Exception ex)
        {
            CopilotLog.Error("The AI Copilot ribbon tab could not be added", ex);
        }

        try
        {
            application.Idling += OnIdling;
            application.ViewActivated += OnViewActivated;
            application.ControlledApplication.DocumentOpened += OnDocumentOpened;
            application.ControlledApplication.DocumentCreated += OnDocumentCreated;
            application.ControlledApplication.DocumentClosing += OnDocumentClosing;
            application.ControlledApplication.DocumentClosed += OnDocumentClosed;
        }
        catch (Exception ex)
        {
            CopilotLog.Error("AI Copilot could not hook Revit's events", ex);
        }

        // Never fail Revit's start-up: the ribbon's Status button shows the problem.
        return Result.Succeeded;
    }

    /// <inheritdoc />
    public Result OnShutdown(UIControlledApplication application)
    {
        try
        {
            CopilotLog.Info("AI Copilot stopping.");
            Shutdown(application);
        }
        catch (Exception ex)
        {
            CopilotLog.Error("AI Copilot shutdown failed", ex);
        }

        return Result.Succeeded;
    }

    /// <summary>Status lines for the ribbon's Status button.</summary>
    public IReadOnlyList<string> DescribeStatus()
    {
        var lines = new List<string>
        {
            $"AI Copilot {RevitHost.PluginVersion} in {RevitHost.ProductName} ({RevitHost.Release}), process {RevitHost.ProcessId}.",
        };
        if (_startupError is not null)
        {
            lines.Add("Start-up error: " + _startupError);
        }

        lines.Add(_pipe is null ? "Pipe: not running." : $"Pipe: {PipePath} ({ConnectedClients} bridge connection(s)).");
        lines.Add("Instance file: " + (_instanceFile ?? "not written"));
        lines.Add(_tools is null ? "Tools: none." : $"Tools ({_tools.Count}): {string.Join(", ", _tools.Definitions.Select(d => d.Name))}.");
        var bridge = BridgeLocator.ExpectedPath;
        lines.Add($"Bridge: {bridge} ({(File.Exists(bridge) ? "found" : "MISSING")}).");
        lines.Add("Panel: " + (_pane is null ? "not created" : _pane.IsVisible ? "open" : "hidden") + ".");
        if (_backend is { } backend)
        {
            var sessions = backend.Sessions;
            lines.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"Chat tabs: {sessions.Count} ({backend.RunningSessionCount} working, at most {backend.MaxRunningSessions} at once)."));
            foreach (var session in sessions)
            {
                var turn = session.RevitTurn.Text is { } text ? ", " + text : string.Empty;
                lines.Add($"  {session.Id}: {session.Drawing?.DisplayTitle ?? "no model yet"}{(session.IsBusy ? ", working" : string.Empty)}{turn}.");
            }
        }

        lines.Add(string.Create(
            CultureInfo.InvariantCulture,
            $"Model revision: {_revisions?.Current ?? 0}; Revit dialog open: {(_dispatcher?.IsModal == true ? "yes" : "no")}."));
        lines.Add("Log: " + (CopilotLog.FilePath ?? "off"));
        lines.Add("Learned knowledge (user-editable): " + AppPaths.Knowledge);
        lines.Add(Recorder is { State: not Core.Learning.RecorderState.Off } recorder
            ? string.Create(CultureInfo.InvariantCulture, $"Learn from me: {recorder.State.ToString().ToLowerInvariant()} ({recorder.ActionCount} actions); recordings in {Path.Combine(AppPaths.Knowledge, "recordings")}.")
            : "Learn from me: off.");
        return lines;
    }

    private void StartServices(UIControlledApplication application)
    {
        var pid = RevitHost.ProcessId;
        _dispatcher = RevitDispatcher.Create(application);
        _revisions = new RevisionTracker();
        _revisions.Attach(application.ControlledApplication);
        // A broken tool must not cost the panel and the pipe (dockable panes can only be registered now): leave it out.
        try
        {
            _tools = ToolRegistry.CreateDefault(out var problems);
            if (problems.Count > 0)
            {
                _startupError = "Some tools were left out: " + string.Join(" ", problems);
                CopilotLog.Error(_startupError);
            }
        }
        catch (Exception ex)
        {
            _startupError = "The Revit tools could not be registered: " + ex.Message;
            CopilotLog.Error("The Revit tools could not be registered", ex);
            _tools = new ToolRegistry([]);
        }

        CopilotLog.Info($"{_tools.Count} Revit tools registered: {string.Join(", ", _tools.Definitions.Select(d => d.Name))}.");

        IAgentRunner[] runners = [new ClaudeCodeRunner(), new CodexRunner(), new GeminiRunner()];
        _backend = new CopilotBackend(
            runners,
            () => BridgeLocator.CreateLaunch(pid),
            CurrentSession(),
            currentDrawing: () => _activeDrawing);
        try
        {
            // The knowledge folder exists from the start, so the user can find and edit it.
            _backend.Knowledge.EnsureCreated();
            Core.Learning.BuiltInKnowledge.Seed(_backend.Knowledge.Directory);
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not create the knowledge folder " + _backend.Knowledge.Directory, ex);
        }

        Recorder = HostServices.CreateRecorder(_dispatcher, _revisions, _backend);
        Interaction = HostServices.CreateInteraction(application, _dispatcher, _backend);

        if (!BridgeLocator.Exists)
        {
            CopilotLog.Warn($"The MCP bridge is missing at {BridgeLocator.ExpectedPath}; the AI cannot reach Revit until it is reinstalled.");
        }

        var options = new CopilotPaneOptions
        {
            Recorder = Recorder,
            Interaction = Interaction,
            FocusLayout = HostServices.CreateFocusLayout(application, _dispatcher),
        };
        _pane = new PaneHost(_backend, _dispatcher, options);
        _pane.Register(application);
        HostServices.PaneCreated(_pane, _backend);

        var dispatcher = _dispatcher;
        var pane = _pane;
        var handler = new PluginPipeHandler(
            _tools,
            _dispatcher,
            _revisions,
            _backend,
            (sessionId, ct) => dispatcher.InvokeAsync(app => pane.Reveal(app, sessionId), ct));
        InstanceDiscovery.RemoveStale();
        _pipeName = PipeNames.ForProcess(pid);
        _token = PipeNames.NewToken();
        _pipe = new PipeServer(_pipeName, _token, handler);
        _pipe.Start();
        WriteDiscoveryFile();
        CopilotLog.Info($"Pipe {PipePath} listening; discovery file {_instanceFile}.");
    }

    private void CreateRibbon(UIControlledApplication application)
    {
        try
        {
            application.CreateRibbonTab(RibbonTabName);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            // The tab exists already (another add-in of ours).
        }

        var panel = application.CreateRibbonPanel(RibbonTabName, "AI Copilot");
        var assembly = typeof(RevitApp).Assembly.Location;
        var availability = typeof(Commands.AlwaysAvailable).FullName;

        var toggle = new PushButtonData("RevitCopilot.Toggle", "AI Copilot", assembly, typeof(Commands.TogglePaneCommand).FullName)
        {
            ToolTip = "Show or hide the AI Copilot chat panel (Claude, ChatGPT or Gemini with your own sign-in).",
            LongDescription = "Describe what you want in plain words; the AI builds it in your open model step by step while you watch. Every AI change is one Undo step.",
            LargeImage = Palette.RibbonIcons.Create(32),
            Image = Palette.RibbonIcons.Create(16),
            AvailabilityClassName = availability,
        };
        panel.AddItem(toggle);

        foreach (var extra in HostServices.ExtraRibbonButtons(assembly, availability!))
        {
            panel.AddItem(extra);
        }

        var status = new PushButtonData("RevitCopilot.Status", "Status", assembly, typeof(Commands.StatusCommand).FullName)
        {
            ToolTip = "AI Copilot status: connection, tools, chats, log and knowledge folders.",
            Image = Palette.RibbonIcons.Create(16),
            LargeImage = Palette.RibbonIcons.Create(32),
            AvailabilityClassName = availability,
        };
        panel.AddItem(status);
    }

    private void OnIdling(object? sender, IdlingEventArgs e)
    {
        if (_firstIdleDone || sender is not UIApplication app)
        {
            return;
        }

        _firstIdleDone = true;
        try
        {
            _application!.Idling -= OnIdling;
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not detach the first-idle handler", ex);
        }

        RefreshSession(app);
        HostServices.FirstIdle(this, app);
        if (_startupError is null)
        {
            CopilotLog.Info("AI Copilot ready.");
        }
    }

    private void OnViewActivated(object? sender, ViewActivatedEventArgs e)
    {
        // A new active view (or model) changes what "active" means in cached results (list_elements view "active").
        _revisions?.Bump();
        if (sender is UIApplication app)
        {
            RefreshSession(app);
        }
    }

    private void OnDocumentOpened(object? sender, DocumentOpenedEventArgs e) => RefreshLater();

    private void OnDocumentCreated(object? sender, DocumentCreatedEventArgs e) => RefreshLater();

    // Chats bound to a model that closes keep their conversation; their model actions fail with a clear message.
    // DocumentClosing can still be cancelled (or the close can fail), so it only remembers the model's id; the chats are
    // marked and the id forgotten in DocumentClosed, when Revit reports that the close succeeded. Both events carry the
    // same DocumentId, which pairs them.
    private void OnDocumentClosing(object? sender, DocumentClosingEventArgs e)
    {
        try
        {
            if (e.Document is { IsLinked: false } document)
            {
                var id = DrawingDirectory.IdOf(document);
                lock (_gate)
                {
                    _closing[e.DocumentId] = id;
                }
            }
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not note a closing model", ex);
        }
    }

    private void OnDocumentClosed(object? sender, DocumentClosedEventArgs e)
    {
        try
        {
            string? id;
            lock (_gate)
            {
                _closing.Remove(e.DocumentId, out id);
            }

            if (id is not null && e.Status == RevitAPIEventStatus.Succeeded)
            {
                _backend?.MarkDrawingClosed(id);
                DrawingDirectory.Forget(id);
            }
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not mark a closed model in the chats", ex);
        }

        RefreshLater();
    }

    private void RefreshLater()
    {
        if (_dispatcher is { } dispatcher)
        {
            _ = dispatcher.InvokeAsync(app => RefreshSession(app)).ContinueWith(
                t => CopilotLog.Warn("Refreshing the active model failed", t.Exception),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
        }
    }

    // API context.
    private void RefreshSession(UIApplication app)
    {
        try
        {
            _activeDrawing = DrawingDirectory.Active(app);
            var session = CurrentSession(app);
            _backend?.UpdateRevit(session);
            _backend?.UpdateDrawings(DrawingDirectory.All());
            WriteDiscoveryFile(session.DocumentTitle);
            if (_pipe is { } pipe)
            {
                var payload = CopilotJson.ToNode(new DocumentChangedParams { DocumentTitle = session.DocumentTitle, Revision = _revisions?.Current ?? 0 });
                _ = pipe.NotifyAllAsync(RpcMethods.DocumentChanged, payload).ContinueWith(
                    t => CopilotLog.Warn("documentChanged notification failed", t.Exception),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
            }
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not refresh the active model info", ex);
        }
    }

    private static RevitSessionInfo CurrentSession(UIApplication? app = null)
    {
        string? title = null;
        try
        {
            var document = app?.ActiveUIDocument?.Document;
            title = document is null ? null : DrawingDirectory.Title(document);
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not read the active model name", ex);
        }

        return new(RevitHost.ProcessId, RevitHost.VersionYear, title) { Product = RevitHost.ProductName };
    }

    private void WriteDiscoveryFile(string? documentTitle = null)
    {
        if (_pipeName is null || _token is null)
        {
            return;
        }

        lock (_gate)
        {
            _instanceFile = InstanceDiscovery.Write(new RevitInstanceInfo
            {
                Pid = RevitHost.ProcessId,
                Pipe = PipeNames.FullPath(_pipeName),
                Token = _token,
                RevitVersion = RevitHost.VersionYear,
                DocumentTitle = documentTitle,
                StartedAt = _startedAt,
            });
        }
    }

    private void Shutdown(UIControlledApplication application)
    {
        try
        {
            application.Idling -= OnIdling;
            application.ViewActivated -= OnViewActivated;
            application.ControlledApplication.DocumentOpened -= OnDocumentOpened;
            application.ControlledApplication.DocumentCreated -= OnDocumentCreated;
            application.ControlledApplication.DocumentClosing -= OnDocumentClosing;
            application.ControlledApplication.DocumentClosed -= OnDocumentClosed;
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not detach Revit's events", ex);
        }

        HostServices.Shutdown(this);
        _dispatcher?.Dispose();
        if (_pipe is { } pipe)
        {
            _pipe = null;
            try
            {
                if (!pipe.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3)))
                {
                    CopilotLog.Warn("The pipe server did not stop within 3 s.");
                }
            }
            catch (Exception ex)
            {
                CopilotLog.Warn("Stopping the pipe server failed", ex);
            }
        }

        InstanceDiscovery.Delete(RevitHost.ProcessId);
        _instanceFile = null;

        try
        {
            _pane?.Dispose();
            (Recorder as IDisposable)?.Dispose();
            (Interaction as IDisposable)?.Dispose();
            _revisions?.Dispose();
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Releasing the panel failed", ex);
        }

        CopilotLog.Info("AI Copilot stopped.");
    }
}
