using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AcadCopilot.Core.Diagnostics;
using AcadCopilot.Core.Panel;
using AcadCopilot.Plugin.QuickAsk;
using AcadCopilot.Plugin.Resources;
using AcadCopilot.Plugin.ViewModels;
using AcadCopilot.Plugin.Views;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AcadCopilot.Plugin.Web;

/// <summary>
/// The AI Copilot chat pane as a web page (web-panel, Next.js) in WebView2. The page is served from the plug-in's web\
/// folder at https://acadcopilot.panel/; the same view models as the WPF pane run underneath and
/// <see cref="WebPanelBridge"/> mirrors them to the page and runs its commands.
/// </summary>
public sealed class WebCopilotPane : UserControl, ICopilotPaneView, IWebPanelChannel, IDisposable
{
    /// <summary>Host name the page is served from.</summary>
    public const string PanelHost = "acadcopilot.panel";

    /// <summary>Environment variable: "web" uses the web pane instead of the built-in WPF pane.</summary>
    public const string PanelVariable = "ACADCOPILOT_PANEL";

    /// <summary>Environment variable: "1" enables the WebView2 developer tools (F12).</summary>
    public const string DevToolsVariable = "ACADCOPILOT_DEVTOOLS";

    private static readonly TimeSpan StatusRefreshAge = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ThemePollInterval = TimeSpan.FromSeconds(2);

    private readonly CopilotPaneOptions _options;
    private readonly string _webRoot;
    private readonly WebView2 _webView;
    private readonly TextBlock _status;
    private readonly Button _retry;
    private readonly WebPanelMedia _media = new();
    private readonly WebPanelBridge _bridge;
    private readonly DispatcherTimer? _themeTimer;
    private bool _initializing;
    private bool _initialized;
    private bool _disposed;

    /// <summary>Creates the pane; the page loads when the pane is first shown.</summary>
    public WebCopilotPane(ICopilotBackend backend, CopilotPaneOptions options, string webRoot)
    {
        ArgumentNullException.ThrowIfNull(backend);
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _webRoot = webRoot ?? throw new ArgumentNullException(nameof(webRoot));
        var created = CopilotShellFactory.Create(backend, options, Dispatcher);
        Shell = created.Shell;
        Layout = created.Layout;
        Theme = options.Theme ?? AcadThemeProbe.TryGetCurrent() ?? PanelTheme.Light;

        _webView = new WebView2 { Visibility = Visibility.Hidden };
        _status = new TextBlock
        {
            Text = "Starting AI Copilot...",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(16),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
        };
        _retry = new Button { Content = "Try again", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Center };
        _retry.Click += (_, _) => _ = InitializeAsync();
        var overlay = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _status, _retry } };
        Content = new Grid { Children = { _webView, overlay } };
        ApplyColors();

        _bridge = new WebPanelBridge(
            Shell,
            Layout,
            Dispatcher,
            this,
            () => Theme == PanelTheme.Dark,
            _media,
            SafeQuickAsk(),
            OpenExternal,
            () => CloseRequested?.Invoke(this, EventArgs.Empty));

        if (options.Theme is null)
        {
            _themeTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = ThemePollInterval };
            _themeTimer.Tick += (_, _) => FollowAcadTheme();
        }

        Loaded += OnLoaded;
        Unloaded += (_, _) => _themeTimer?.Stop();
    }

    /// <summary>The page's × button was pressed: the host hides the palette.</summary>
    public event EventHandler? CloseRequested;

    /// <inheritdoc />
    public CopilotPanelViewModel Shell { get; }

    /// <inheritdoc />
    public FocusLayoutViewModel Layout { get; }

    /// <inheritdoc />
    public ChatViewModel ViewModel => Shell.SelectedTab;

    /// <inheritdoc />
    public PanelTheme Theme { get; private set; }

    /// <summary>
    /// True when the web pane can be used: asked for with ACADCOPILOT_PANEL=web (the built-in WPF pane is the default
    /// since 2026-12-03), the page is next to the plug-in (web\index.html) and the WebView2 runtime is installed.
    /// <paramref name="reason"/> says why not.
    /// </summary>
    public static bool CanUse(out string webRoot, out string? reason)
    {
        var pluginDir = Path.GetDirectoryName(typeof(WebCopilotPane).Assembly.Location) ?? AppContext.BaseDirectory;
        webRoot = Path.Combine(pluginDir, "web");
        if (!string.Equals(Environment.GetEnvironmentVariable(PanelVariable), "web", StringComparison.OrdinalIgnoreCase))
        {
            reason = $"the built-in panel is the default; set {PanelVariable}=web for the web panel";
            return false;
        }

        if (!File.Exists(Path.Combine(webRoot, "index.html")))
        {
            reason = $"no web panel at {webRoot}";
            return false;
        }

        try
        {
            PrepareLoader(pluginDir);
            var version = CoreWebView2Environment.GetAvailableBrowserVersionString();
            if (string.IsNullOrWhiteSpace(version))
            {
                reason = "the WebView2 runtime is not installed";
                return false;
            }

            reason = null;
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            reason = "WebView2 is not available: " + ex.Message;
            return false;
        }
    }

    /// <inheritdoc />
    public void ApplyTheme(PanelTheme theme)
    {
        if (theme == Theme)
        {
            return;
        }

        Theme = theme;
        ApplyColors();
        _bridge.Flush();
    }

    /// <inheritdoc />
    public void ShowSession(string? sessionId) => Shell.ShowSession(sessionId);

    /// <inheritdoc />
    void IWebPanelChannel.PostJson(string json)
    {
        if (_initialized && _webView.CoreWebView2 is { } core)
        {
            core.PostWebMessageAsJson(json);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _themeTimer?.Stop();
        _bridge.Dispose();
        _webView.Dispose();
    }

    private static void PrepareLoader(string pluginDir)
    {
        // AutoCAD does not look for native DLLs next to a plug-in: tell WebView2 where its loader is.
        if (File.Exists(Path.Combine(pluginDir, "WebView2Loader.dll")))
        {
            try
            {
                CoreWebView2Environment.SetLoaderDllFolderPath(pluginDir);
            }
            catch (InvalidOperationException)
            {
                // Already set or the loader is already loaded: fine.
            }
        }
    }

    private static QuickAskOptions? SafeQuickAsk()
    {
        try
        {
            return QuickAskOptions.Shared;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CopilotLog.Warn("Web panel: Quick Ask settings are not available", ex);
            return null;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_themeTimer is not null)
        {
            FollowAcadTheme();
            _themeTimer.Start();
        }

        if (_options.CheckProviderStatusOnLoad &&
            (ViewModel.LastStatusRefreshUtc is not { } last || DateTime.UtcNow - last > StatusRefreshAge))
        {
            _ = ViewModel.RefreshStatusesAsync();
        }

        if (!_initialized)
        {
            _ = InitializeAsync();
        }
    }

    private async Task InitializeAsync()
    {
        if (_initializing || _initialized || _disposed)
        {
            return;
        }

        _initializing = true;
        _retry.Visibility = Visibility.Collapsed;
        _status.Text = "Starting AI Copilot...";
        try
        {
            var userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AcadCopilot", "WebView2");
            Directory.CreateDirectory(userData);
            var environment = await CoreWebView2Environment.CreateAsync(null, userData);
            await _webView.EnsureCoreWebView2Async(environment);
            var core = _webView.CoreWebView2;
            var devTools = Environment.GetEnvironmentVariable(DevToolsVariable) == "1";
            var settings = core.Settings;
            settings.AreDevToolsEnabled = devTools;
            settings.AreBrowserAcceleratorKeysEnabled = devTools;
            settings.AreDefaultContextMenusEnabled = true;
            settings.IsStatusBarEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.IsPasswordAutosaveEnabled = false;
            settings.IsGeneralAutofillEnabled = false;
            settings.AreHostObjectsAllowed = false;

            core.SetVirtualHostNameToFolderMapping(PanelHost, _webRoot, CoreWebView2HostResourceAccessKind.DenyCors);
            core.AddWebResourceRequestedFilter($"https://{WebPanelMedia.Host}/*", CoreWebView2WebResourceContext.Image);
            core.WebResourceRequested += OnWebResourceRequested;
            core.WebMessageReceived += OnWebMessageReceived;
            core.NavigationStarting += OnNavigationStarting;
            core.NewWindowRequested += OnNewWindowRequested;
            core.NavigationCompleted += OnNavigationCompleted;
            core.ProcessFailed += OnProcessFailed;
            _initialized = true;
            // ?theme= paints AutoCAD's theme before the first snapshot arrives.
            core.Navigate($"https://{PanelHost}/index.html?theme={(Theme == PanelTheme.Dark ? "dark" : "light")}");
            CopilotLog.Info($"Web panel: WebView2 {environment.BrowserVersionString} started ({_webRoot}).");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CopilotLog.Warn("Web panel: WebView2 could not start", ex);
            ShowProblem("The AI Copilot panel could not start WebView2: " + ex.Message);
        }
        finally
        {
            _initializing = false;
        }
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (e.IsSuccess)
        {
            _status.Visibility = Visibility.Collapsed;
            _webView.Visibility = Visibility.Visible;
        }
        else
        {
            ShowProblem($"The AI Copilot page did not load ({e.WebErrorStatus}).");
        }
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        CopilotLog.Warn($"Web panel: WebView2 process failed ({e.ProcessFailedKind}, {e.Reason}).");
        if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited)
        {
            _initialized = false;
            ShowProblem("The AI Copilot panel stopped. Your chats are kept.");
        }
        else if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
        {
            _webView.CoreWebView2?.Reload();
        }
    }

    private void ShowProblem(string text)
    {
        _webView.Visibility = Visibility.Hidden;
        _status.Visibility = Visibility.Visible;
        _status.Text = text;
        _retry.Visibility = Visibility.Visible;
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        List<string>? files = null;
        try
        {
            if (e.AdditionalObjects is { Count: > 0 } objects)
            {
                files = [.. objects.OfType<CoreWebView2File>().Select(f => f.Path).Where(p => !string.IsNullOrWhiteSpace(p))];
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CopilotLog.Warn("Web panel: dropped files could not be read", ex);
        }

        _bridge.OnMessage(e.WebMessageAsJson, files);
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (_webView.CoreWebView2 is not { } core || !Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Host, WebPanelMedia.Host, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var found = _media.Resolve(uri.AbsolutePath);
        e.Response = found is { } media
            ? core.Environment.CreateWebResourceResponse(new MemoryStream(media.Bytes, writable: false), 200, "OK", $"Content-Type: {media.MimeType}\r\nCache-Control: max-age=3600")
            : core.Environment.CreateWebResourceResponse(null, 404, "Not Found", "Content-Type: text/plain");
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && string.Equals(uri.Host, PanelHost, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Links never navigate the panel away: http(s) links open in the user's browser.
        e.Cancel = true;
        if (uri is not null)
        {
            OpenExternal(uri);
        }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri))
        {
            OpenExternal(uri);
        }
    }

    private static void OpenExternal(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            CopilotLog.Warn("Web panel: the link could not be opened", ex);
        }
    }

    private void FollowAcadTheme()
    {
        if (AcadThemeProbe.TryGetCurrent() is { } theme && theme != Theme)
        {
            ApplyTheme(theme);
        }
    }

    private void ApplyColors()
    {
        // The panel's body colour, so the pane never flashes white while the page loads.
        var dark = Theme == PanelTheme.Dark;
        var body = dark ? Color.FromRgb(0x3B, 0x44, 0x53) : Color.FromRgb(0xF2, 0xF2, 0xF2);
        Background = new SolidColorBrush(body);
        _status.Foreground = new SolidColorBrush(dark ? Color.FromRgb(0xC5, 0xCD, 0xD8) : Color.FromRgb(0x46, 0x4C, 0x54));
        _webView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(body.R, body.G, body.B);
    }
}
