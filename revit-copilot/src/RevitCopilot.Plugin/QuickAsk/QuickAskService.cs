using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Panel;
using RevitCopilot.Plugin.Commands;
using RevitCopilot.Plugin.Resources;
using RevitCopilot.Plugin.Revit;
using RevitCopilot.Plugin.ViewModels;
using RevitCopilot.Plugin.Views;
using RevitCopilot.Plugin.Voice;

namespace RevitCopilot.Plugin.QuickAsk;

/// <summary>
/// Starts and stops Quick Ask inside Revit (one per session, main thread): the floating button window over the active
/// view, the box window, the keyboard shortcut (a keyboard hook on Revit's UI thread) and the ribbon commands' entry
/// points. Started on Revit's first Idling (<see cref="HostServices"/>), stopped when Revit closes. Never throws into
/// Revit: failures are logged and Quick Ask stays off.
/// </summary>
public static class QuickAskService
{
    private static QuickAskSession? _session;

    /// <summary>True while Quick Ask runs.</summary>
    public static bool IsRunning => _session is not null;

    /// <summary>Starts Quick Ask (once). Revit's API context (first Idling), main thread.</summary>
    public static void Start(RevitApp app, UIApplication uiApplication)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(uiApplication);
        QuickAskRibbon.Attach(uiApplication);
        if (_session is not null || _starting || app.Dispatcher is not { } dispatcher)
        {
            return;
        }

        // Start is called from the first Idling event, and Revit refuses to subscribe to Idling while Idling runs
        // ("Can not subscribe to an event during execution of that event"): attach from the copilot's external event
        // instead, which runs right after this Idling handler returns.
        _starting = true;
        _stopped = false;
        dispatcher.InvokeAsync(ui =>
        {
            _starting = false;
            if (!_stopped)
            {
                StartSession(app, dispatcher, ui);
            }

            return true;
        }).ContinueWith(
            t =>
            {
                _starting = false;
                CopilotLog.Error("Quick Ask could not start", t.Exception?.GetBaseException());
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    private static bool _starting;
    private static bool _stopped;

    private static void StartSession(RevitApp app, RevitDispatcher dispatcher, UIApplication uiApplication)
    {
        if (_session is not null)
        {
            return;
        }

        QuickAskSession? session = null;
        try
        {
            session = new QuickAskSession(app, dispatcher, uiApplication);
            session.Attach();
            _session = session;
            CopilotLog.Info($"Quick Ask ready (floating button {(QuickAskOptions.Shared.ShowButton ? "on" : "off")}, shortcut {QuickAskOptions.Shared.Shortcut}).");
        }
        catch (Exception ex)
        {
            CopilotLog.Error("Quick Ask could not start", ex);
            _session = null;
            try
            {
                session?.Dispose();
            }
            catch (Exception cleanup)
            {
                CopilotLog.Warn("Quick Ask did not clean up after a failed start", cleanup);
            }
        }
    }

    /// <summary>Closes the Quick Ask windows, removes the keyboard hook and releases Revit's events. API context.</summary>
    public static void Stop()
    {
        _stopped = true;
        var session = _session;
        _session = null;
        try
        {
            session?.Dispose();
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Quick Ask did not stop cleanly", ex);
        }
    }

    /// <summary>
    /// Opens the box (the ribbon's Quick Ask command or a Revit keyboard shortcut assigned to it). API context. False
    /// with a reason when it cannot open now.
    /// </summary>
    public static bool OpenFromCommand(UIApplication app, out string? problem)
    {
        if (_session is not { } session)
        {
            problem = "Quick Ask is not running (see the AI Copilot log: AI Copilot tab > Status).";
            return false;
        }

        return session.TryOpen(app, QuickAskOpenReason.Command, out problem);
    }

    /// <summary>Shows the floating AI button when hidden, hides it when shown. Main thread. Returns the new state.</summary>
    public static bool ToggleButton()
    {
        var options = QuickAskOptions.Shared;
        options.ShowButton = !options.ShowButton;
        QuickAskRibbon.Update();
        return options.ShowButton;
    }
}

/// <summary>
/// What Quick Ask knows about the active view, read ONLY in Revit's API context (Idling, ViewActivated, commands) and
/// used by the UI timer between reads: the active model, the active view's window rectangle
/// (<c>UIView.GetWindowRectangle</c>, screen pixels) and, when found, the view's own window, whose live rectangle then
/// follows moves and resizes with no API call. Revit's theme is read here too. Main thread only.
/// </summary>
internal sealed class QuickAskViewTracker
{
    private const long ReadIntervalMs = 250;
    private const long ThemeIntervalMs = 2000;

    private ScreenRect? _viewRect;
    private ScreenRect? _mainAtRead;
    private IntPtr _viewWindow;
    private ScreenRect _insets;
    private Document? _document;
    private long _lastRead = long.MinValue / 2;
    private long _lastTheme = long.MinValue / 2;
    private bool _failureLogged;

    /// <summary>The active model, or null when none is open.</summary>
    public DrawingRef? Drawing { get; private set; }

    /// <summary>Revit's theme at the last read, or null when unknown.</summary>
    public PanelTheme? Theme { get; private set; }

    /// <summary>True when the last Idling read was skipped by the 250 ms throttle (another Idling is needed).</summary>
    public bool ReadPending { get; private set; }

    /// <summary>Reads the active view (at most every 250 ms unless <paramref name="force"/>). API context.</summary>
    public void Read(UIApplication app, IntPtr mainWindow, bool force)
    {
        var now = Environment.TickCount64;
        if (now - _lastTheme >= ThemeIntervalMs)
        {
            _lastTheme = now;
            Theme = RevitThemeProbe.TryGetCurrent() ?? Theme;
        }

        if (!force && now - _lastRead < ReadIntervalMs)
        {
            // Revit raises Idling once per idle session by default: ask for another one so this read is not lost.
            ReadPending = true;
            return;
        }

        _lastRead = now;
        ReadPending = false;
        try
        {
            var uiDocument = app.ActiveUIDocument;
            var document = uiDocument?.Document;
            if (uiDocument is null || document is null)
            {
                Clear();
                return;
            }

            Drawing = DrawingDirectory.Describe(document);
            _document = document;
            ScreenRect? rect = null;
            if (uiDocument.ActiveView is { } activeView)
            {
                var activeId = activeView.Id;
                var openViews = uiDocument.GetOpenUIViews();
                var match = openViews.FirstOrDefault(v => v.ViewId.Equals(activeId));
                if (match is null && activeView is ViewSheet sheet)
                {
                    // A sheet with an activated viewport: Revit lists the viewport's view, not the sheet.
                    var placed = sheet.GetAllPlacedViews();
                    match = openViews.FirstOrDefault(v => placed.Contains(v.ViewId));
                }

                if (match is not null)
                {
                    var r = match.GetWindowRectangle();
                    rect = new ScreenRect(r.Left, r.Top, r.Right, r.Bottom);
                }
            }

            if (rect is not { Width: > 0, Height: > 0 } area)
            {
                _viewRect = null;
                _viewWindow = IntPtr.Zero;
                return;
            }

            if (!Matches(_viewWindow, _insets, area))
            {
                (_viewWindow, _insets) = QuickAskNative.FindChildWindow(mainWindow, area);
            }

            _viewRect = area;
            _mainAtRead = QuickAskNative.WindowRect(mainWindow);
        }
        catch (Exception ex)
        {
            if (!_failureLogged)
            {
                _failureLogged = true;
                CopilotLog.Warn("Quick Ask: could not read the active view", ex);
            }

            Clear();
        }
    }

    /// <summary>True when <paramref name="document"/> is the model read last. API context.</summary>
    public bool IsTracked(Document? document)
    {
        try
        {
            return document is not null && _document is { } tracked && tracked.Equals(document);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Forgets the model and view (closing, or nothing open).</summary>
    public void Clear()
    {
        Drawing = null;
        _document = null;
        _viewRect = null;
        _viewWindow = IntPtr.Zero;
    }

    /// <summary>
    /// The active view's rectangle on screen now (no API call): the view window's live rectangle when it is known,
    /// otherwise the last read rectangle moved with Revit's main window. Null when no view is open.
    /// </summary>
    public ScreenRect? CurrentArea(IntPtr mainWindow)
    {
        if (_viewRect is not { } rect)
        {
            return null;
        }

        if (_viewWindow != IntPtr.Zero)
        {
            if (QuickAskNative.IsShown(_viewWindow) && QuickAskNative.WindowRect(_viewWindow) is { } live)
            {
                return new ScreenRect(live.Left + _insets.Left, live.Top + _insets.Top, live.Right + _insets.Right, live.Bottom + _insets.Bottom);
            }

            // That view window was hidden or closed (another view became active): wait for the next read.
            return null;
        }

        if (_mainAtRead is { } before && QuickAskNative.WindowRect(mainWindow) is { } now)
        {
            var dx = now.Left - before.Left;
            var dy = now.Top - before.Top;
            return new ScreenRect(rect.Left + dx, rect.Top + dy, rect.Right + dx, rect.Bottom + dy);
        }

        return rect;
    }

    // The window found before still shows this view (tabbed views share one rectangle, so a hidden one must not count).
    private static bool Matches(IntPtr window, ScreenRect insets, ScreenRect area) =>
        window != IntPtr.Zero
        && QuickAskNative.IsShown(window)
        && QuickAskNative.WindowRect(window) is { } live
        && live.Left + insets.Left == area.Left
        && live.Top + insets.Top == area.Top
        && live.Right + insets.Right == area.Right
        && live.Bottom + insets.Bottom == area.Bottom;
}

/// <summary>The running Quick Ask: windows, shortcut hook and Revit event handlers. Main thread only.</summary>
internal sealed class QuickAskSession : IDisposable
{
    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;
    private const int WhKeyboard = 2;
    private const int HcAction = 0;
    private static readonly TimeSpan TrackInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan CommandOpenDelay = TimeSpan.FromMilliseconds(120);

    private readonly RevitDispatcher _dispatcher;
    private readonly UIControlledApplication? _application;
    private readonly QuickAskViewTracker _tracker = new();
    private readonly RevitQuickAskHost _host;
    private readonly QuickAskOptions _options;
    private readonly Dispatcher _ui;
    private readonly DispatcherTimer _timer;
    private readonly QuickAskOverlayWindow _overlay;
    private readonly KeyboardHookProc _hookProc;
    private IntPtr _hook;
    private int _swallowedKey;
    private bool _hookFailureLogged;
    private bool _eventsAttached;
    private QuickAskBoxWindow? _boxWindow;
    private string? _boxDrawing;
    private PanelTheme _theme;
    private IntPtr _mainWindow;
    private bool _disposed;

    public QuickAskSession(RevitApp app, RevitDispatcher dispatcher, UIApplication uiApplication)
    {
        _ui = Dispatcher.CurrentDispatcher;
        _dispatcher = dispatcher;
        _application = app.Application;
        _options = QuickAskOptions.Shared;
        _mainWindow = dispatcher.MainWindowHandle;
        _tracker.Read(uiApplication, _mainWindow, force: true);
        _host = new RevitQuickAskHost(app, dispatcher, _tracker);
        Controller = new QuickAskController(_host, _options, _ui, new VoiceInputService(), new PanelSettingsStore());
        Controller.BoxChanged += OnBoxChanged;
        Controller.Status.PropertyChanged += OnStatusChanged;
        _options.PropertyChanged += OnOptionsChanged;

        _theme = _tracker.Theme ?? PanelTheme.Light;
        _overlay = new QuickAskOverlayWindow(Controller, _theme, _mainWindow)
        {
            Left = -32000,
            Top = -32000,
        };

        _hookProc = OnKeyboardHook;
        _timer = new DispatcherTimer(DispatcherPriority.Background, _ui) { Interval = TrackInterval };
        _timer.Tick += (_, _) => OnTick();
    }

    private delegate IntPtr KeyboardHookProc(int code, IntPtr wParam, IntPtr lParam);

    public QuickAskController Controller { get; }

    // Revit's main window: read once from the API (it never changes in a session), again only if it is not known yet.
    private IntPtr MainWindow
    {
        get
        {
            if (_mainWindow == IntPtr.Zero)
            {
                _mainWindow = _dispatcher.MainWindowHandle;
            }

            return _mainWindow;
        }
    }

    /// <summary>Hooks Revit's events and the keyboard, starts following the view. API context.</summary>
    public void Attach()
    {
        if (_application is { } application)
        {
            application.Idling += OnIdling;
            application.ViewActivated += OnViewActivated;
            application.ControlledApplication.DocumentClosing += OnDocumentClosing;
            _eventsAttached = true;
        }
        else
        {
            CopilotLog.Warn("Quick Ask: Revit's application object is missing; the button follows the view only when a command reads it.");
        }

        // Only Revit's UI thread, and only the configured chord is swallowed.
        _hook = SetWindowsHookEx(WhKeyboard, _hookProc, IntPtr.Zero, GetCurrentThreadId());
        if (_hook == IntPtr.Zero)
        {
            CopilotLog.Warn($"Quick Ask: the keyboard shortcut is not available (SetWindowsHookEx error {Marshal.GetLastWin32Error()}); the ribbon's Quick Ask button still works.");
        }

        _timer.Start();
        UpdateOverlay();
    }

    /// <summary>Opens the box from a command (or explains why not). API context.</summary>
    public bool TryOpen(UIApplication app, QuickAskOpenReason reason, out string? problem)
    {
        problem = null;
        if (_disposed)
        {
            problem = "Quick Ask has stopped.";
            return false;
        }

        _tracker.Read(app, MainWindow, force: true);

        // Only the view is checked here: whether Revit's main window counts as enabled while an external command runs is
        // not documented. The delayed open below checks the full Area() (shown, enabled) once the command has ended.
        if (_tracker.CurrentArea(MainWindow) is not { Width: >= QuickAskPlacement.MinAreaSize, Height: >= QuickAskPlacement.MinAreaSize })
        {
            problem = _tracker.Drawing is null
                ? "Open a model first (File > Open, or File > New > Project)."
                : "Open a view of the model (and close any dialog) first.";
            return false;
        }

        // Open a moment after the command, once Revit has put its keyboard focus back into the view.
        var delay = new DispatcherTimer(DispatcherPriority.Input, _ui) { Interval = CommandOpenDelay };
        delay.Tick += (_, _) =>
        {
            delay.Stop();
            try
            {
                if (_disposed || Controller.IsBoxOpen)
                {
                    return;
                }

                if (Area() is not null)
                {
                    Controller.OpenBox(reason);
                }
                else
                {
                    CopilotLog.Info("Quick Ask: the box did not open after the command (Revit's window is hidden or disabled, or the view is gone).");
                }
            }
            catch (Exception ex)
            {
                CopilotLog.Warn("Quick Ask: the box could not open", ex);
            }
        };
        delay.Start();
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        if (_hook != IntPtr.Zero)
        {
            try
            {
                _ = UnhookWindowsHookEx(_hook);
            }
            catch (Exception ex)
            {
                CopilotLog.Warn("Quick Ask: could not remove the keyboard hook", ex);
            }

            _hook = IntPtr.Zero;
        }

        if (_eventsAttached && _application is { } application)
        {
            _eventsAttached = false;
            try
            {
                application.Idling -= OnIdling;
                application.ViewActivated -= OnViewActivated;
                application.ControlledApplication.DocumentClosing -= OnDocumentClosing;
            }
            catch (Exception ex)
            {
                CopilotLog.Warn("Quick Ask: could not detach Revit's events", ex);
            }
        }

        _options.PropertyChanged -= OnOptionsChanged;
        Controller.Status.PropertyChanged -= OnStatusChanged;
        Controller.BoxChanged -= OnBoxChanged;
        try
        {
            Controller.Dispose();
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Quick Ask: closing the box failed", ex);
        }

        CloseBoxWindow();
        try
        {
            _overlay.Close();
        }
        catch (InvalidOperationException)
        {
            // Already closing.
        }

        _tracker.Clear();
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, KeyboardHookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    // Every key message Revit's UI thread takes from its queue (WH_KEYBOARD, this thread only): compare it with the
    // shortcut and swallow only that chord (its key-down and the matching key-up). Must stay fast and never throw.
    private IntPtr OnKeyboardHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code == HcAction && !_disposed)
        {
            try
            {
                var key = (int)(wParam.ToInt64() & 0xFFFF);
                var flags = lParam.ToInt64();
                if ((flags & 0x80000000L) != 0)
                {
                    if (key == _swallowedKey)
                    {
                        _swallowedKey = 0;
                        return new IntPtr(1);
                    }
                }
                else if (_options.Shortcut.Matches(key, QuickAskNative.IsKeyDown(VkControl), QuickAskNative.IsKeyDown(VkShift), QuickAskNative.IsKeyDown(VkMenu))
                    && (Controller.IsBoxOpen || QuickAskNative.IsEnabled(MainWindow)))
                {
                    _swallowedKey = key;
                    if ((flags & 0x40000000L) == 0)
                    {
                        _ = _ui.BeginInvoke(DispatcherPriority.Input, new Action(OnShortcut));
                    }

                    return new IntPtr(1);
                }
            }
            catch (Exception ex)
            {
                if (!_hookFailureLogged)
                {
                    _hookFailureLogged = true;
                    CopilotLog.Warn("Quick Ask: shortcut handling failed", ex);
                }
            }
        }

        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    private void OnShortcut()
    {
        try
        {
            if (_disposed)
            {
                return;
            }

            if (Controller.IsBoxOpen)
            {
                Controller.CloseBox();
            }
            else if (Area() is not null)
            {
                Controller.OpenBox(QuickAskOpenReason.Shortcut);
            }
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Quick Ask: the shortcut could not open the box", ex);
        }
    }

    // API context: Revit is idle (at most one read every 250 ms).
    private void OnIdling(object? sender, IdlingEventArgs e)
    {
        if (!_disposed && sender is UIApplication app)
        {
            ReadView(app, force: false);
            if (_tracker.ReadPending)
            {
                // The read was throttled: one more Idling soon (only until the next real read).
                try
                {
                    e.SetRaiseWithoutDelay();
                }
                catch (Exception ex)
                {
                    CopilotLog.Warn("Quick Ask: could not ask Revit for another idle call", ex);
                }
            }
        }
    }

    // API context: another view (or model) became active.
    private void OnViewActivated(object? sender, ViewActivatedEventArgs e)
    {
        if (!_disposed && sender is UIApplication app)
        {
            ReadView(app, force: true);
        }
    }

    private void ReadView(UIApplication app, bool force)
    {
        try
        {
            _tracker.Read(app, MainWindow, force);
            if (_boxDrawing is { } drawing && !string.Equals(_tracker.Drawing?.Id, drawing, StringComparison.Ordinal))
            {
                // Another model became active: the box belonged to the one before.
                _ = _ui.BeginInvoke(DispatcherPriority.Background, new Action(() => CloseBoxUnlessPicking()));
            }
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Quick Ask: following the active view failed", ex);
        }
    }

    // API context.
    private void OnDocumentClosing(object? sender, DocumentClosingEventArgs e)
    {
        try
        {
            if (_tracker.IsTracked(e.Document))
            {
                _tracker.Clear();
            }

            _ = _ui.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                CloseBoxUnlessPicking();
                UpdateOverlay();
            }));
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Quick Ask: model close handling failed", ex);
        }
    }

    private void CloseBoxUnlessPicking()
    {
        if (!_disposed && Controller.IsBoxOpen && !(Controller.Box?.IsPicking ?? false))
        {
            Controller.CloseBox();
        }
    }

    private void OnTick()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            if (_tracker.Theme is { } theme && theme != _theme)
            {
                _theme = theme;
                _overlay.View.ApplyTheme(theme);
                _boxWindow?.View.ApplyTheme(theme);
            }
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Quick Ask: could not apply Revit's theme", ex);
        }

        UpdateOverlay();
    }

    // Where the button goes: the active view, while Revit is shown, not minimised and no dialog is open.
    private ScreenRect? Area()
    {
        var main = MainWindow;
        if (!QuickAskNative.IsShown(main) || !QuickAskNative.IsEnabled(main))
        {
            return null;
        }

        return _tracker.CurrentArea(main) is { } area && area.Width >= QuickAskPlacement.MinAreaSize && area.Height >= QuickAskPlacement.MinAreaSize
            ? area
            : null;
    }

    private void UpdateOverlay()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            var area = Area();
            var wanted = area is not null && (_options.ShowButton || Controller.Status.IsVisible);
            _overlay.PlaceIn(wanted ? area : null);
            if (area is null && _boxWindow is not null && !(Controller.Box?.IsPicking ?? false))
            {
                // Minimised, a dialog opened, or the model / view closed: the box goes too.
                Controller.CloseBox();
            }

            if (_timer.Interval != TrackInterval)
            {
                _timer.Interval = TrackInterval;
            }
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Quick Ask: placing the button failed", ex);
            _timer.Interval = TimeSpan.FromSeconds(2);
        }
    }

    private void OnBoxChanged(object? sender, EventArgs e)
    {
        try
        {
            if (Controller.Box is not { } box)
            {
                CloseBoxWindow();
                return;
            }

            if (_boxWindow is not null)
            {
                return;
            }

            if (Area() is not { } area)
            {
                // Nowhere to show it (minimised, a dialog is open, no view).
                Controller.CloseBox();
                return;
            }

            _boxDrawing = _host.ActiveDrawingId;
            var window = new QuickAskBoxWindow(box, _theme, MainWindow);
            // A click elsewhere: the clicked window (a floating palette, a torn-off view) keeps the activation.
            window.ClickedAway += (_, _) => Controller.CloseBoxAfterClickAway();
            box.PropertyChanged += OnBoxPropertyChanged;
            _boxWindow = window;
            var cursor = QuickAskNative.CursorPosition();
            var button = _overlay.IsVisible ? _overlay.ScreenBounds : null;
            window.ShowAt((width, height) =>
                box.Reason != QuickAskOpenReason.Button && cursor is { } c && area.Contains(c.X, c.Y)
                    ? QuickAskPlacement.Box(area, c.X, c.Y, width, height, System.Windows.Media.VisualTreeHelper.GetDpi(window).DpiScaleX)
                    : QuickAskPlacement.BoxUnderButton(area, button ?? new ScreenRect(area.Right - 220, area.Top, area.Right - 150, area.Top + 60), width, height));
        }
        catch (Exception ex)
        {
            CopilotLog.Error("Quick Ask: the box could not open", ex);
            Controller.CloseBox();
        }
    }

    private void OnBoxPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QuickAskBoxViewModel.IsPicking) && sender is QuickAskBoxViewModel box && ReferenceEquals(box, Controller.Box))
        {
            try
            {
                _boxWindow?.SetPicking(box.IsPicking);
            }
            catch (Exception ex)
            {
                CopilotLog.Warn("Quick Ask: could not hide / show the box for the pick", ex);
            }
        }
    }

    private void CloseBoxWindow()
    {
        if (_boxWindow is not { } window)
        {
            return;
        }

        _boxWindow = null;
        _boxDrawing = null;
        if (window.View.DataContext is QuickAskBoxViewModel box)
        {
            box.PropertyChanged -= OnBoxPropertyChanged;
        }

        try
        {
            window.Close();
        }
        catch (InvalidOperationException)
        {
            // Already closing.
        }
    }

    private void OnStatusChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QuickAskStatusViewModel.IsVisible))
        {
            UpdateOverlay();
        }
    }

    private void OnOptionsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QuickAskOptions.ShowButton))
        {
            UpdateOverlay();
            QuickAskRibbon.Update();
        }
    }
}
