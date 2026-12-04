using System.Text.Json;
using System.Windows.Threading;
using AcadCopilot.Core.Diagnostics;
using AcadCopilot.Core.Learning;
using AcadCopilot.Plugin.QuickAsk;
using AcadCopilot.Plugin.ViewModels;

namespace AcadCopilot.Plugin.Web;

/// <summary>Where the bridge posts JSON messages (WebView2's PostWebMessageAsJson; a fake in tests).</summary>
public interface IWebPanelChannel
{
    /// <summary>Posts one JSON message to the page.</summary>
    void PostJson(string json);
}

/// <summary>
/// Connects the web panel to the panel's view models: posts a <see cref="WebSnapshot"/> whenever what the page shows
/// changed (checked a few times a second, faster while a chat works) and runs the page's commands. UI thread only.
/// </summary>
public sealed class WebPanelBridge : IDisposable
{
    /// <summary>Check interval while a chat works, a recording or the microphone runs, or just after a command.</summary>
    public static readonly TimeSpan FastInterval = TimeSpan.FromMilliseconds(120);

    /// <summary>Check interval when nothing happens.</summary>
    public static readonly TimeSpan SlowInterval = TimeSpan.FromMilliseconds(500);

    private static readonly TimeSpan FastAfterCommand = TimeSpan.FromSeconds(2);

    private readonly CopilotPanelViewModel _shell;
    private readonly FocusLayoutViewModel? _layout;
    private readonly Dispatcher _dispatcher;
    private readonly IWebPanelChannel _channel;
    private readonly Func<bool> _isDark;
    private readonly QuickAskOptions? _quickAsk;
    private readonly WebPanelSnapshotBuilder _builder;
    private readonly WebPanelCommandHandler _handler;
    private readonly DispatcherTimer _timer;
    private ChatViewModel? _focusTab;
    private string? _lastSnapshot;
    private DateTime _fastUntilUtc;
    private bool _ready;
    private bool _disposed;

    /// <summary>Creates the bridge (nothing is posted until the page says it is ready).</summary>
    public WebPanelBridge(
        CopilotPanelViewModel shell,
        FocusLayoutViewModel? layout,
        Dispatcher dispatcher,
        IWebPanelChannel channel,
        Func<bool> isDark,
        WebPanelMedia media,
        QuickAskOptions? quickAsk = null,
        Action<Uri>? openUrl = null,
        Action? closePanel = null)
    {
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
        _layout = layout;
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _isDark = isDark ?? throw new ArgumentNullException(nameof(isDark));
        _quickAsk = quickAsk;
        _builder = new WebPanelSnapshotBuilder(new WebIdRegistry(), media ?? throw new ArgumentNullException(nameof(media)));
        _handler = new WebPanelCommandHandler(shell, layout, _builder, quickAsk)
        {
            Toast = PostToast,
            OpenUrl = openUrl,
            ClosePanel = closePanel,
        };
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = SlowInterval };
        _timer.Tick += (_, _) => Tick();
        _shell.SelectedTabChanged += OnSelectedTabChanged;
        WatchFocus(_shell.SelectedTab);
    }

    /// <summary>True once the page said it is ready (snapshots are posted from then on).</summary>
    public bool IsReady => _ready;

    /// <summary>Snapshots posted so far (tests).</summary>
    public int PostedCount { get; private set; }

    /// <summary>
    /// A message from the page (JSON text of a HostCommand) and the paths of files sent with it. Commands run on the
    /// dispatcher after the WebView2 event returns, so a command that opens a dialog never blocks WebView2.
    /// </summary>
    public void OnMessage(string json, IReadOnlyList<string>? files = null)
    {
        if (_disposed)
        {
            return;
        }

        JsonElement command;
        try
        {
            using var document = JsonDocument.Parse(json);
            command = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            CopilotLog.Warn("Web panel: a message from the page is not JSON", ex);
            return;
        }

        _dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => Run(command, files)));
    }

    /// <summary>Runs a command now (UI thread) and posts the new state.</summary>
    public void Run(JsonElement command, IReadOnlyList<string>? files = null)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            if (command.TryGetProperty("cmd", out var name) && name.GetString() == "ready")
            {
                _ready = true;
                _timer.Start();
                Flush(force: true);
                return;
            }

            _handler.Handle(command, files);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CopilotLog.Warn("Web panel: a command failed", ex);
            PostToast("That did not work: " + ex.Message, true);
        }

        _fastUntilUtc = DateTime.UtcNow + FastAfterCommand;
        Flush();
    }

    /// <summary>Posts the snapshot if it changed (or always with <paramref name="force"/>).</summary>
    public void Flush(bool force = false)
    {
        if (!_ready || _disposed)
        {
            return;
        }

        string json;
        try
        {
            var snapshot = _builder.Build(_shell, _layout, _isDark(), _quickAsk);
            json = JsonSerializer.Serialize(new { type = "snapshot", snapshot }, WebPanelJson.Options);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CopilotLog.Warn("Web panel: the panel state could not be sent", ex);
            return;
        }

        if (!force && string.Equals(json, _lastSnapshot, StringComparison.Ordinal))
        {
            return;
        }

        _lastSnapshot = json;
        Post(json);
        PostedCount++;
    }

    /// <summary>Shows a short message over the message box.</summary>
    public void PostToast(string text, bool isError) =>
        Post(JsonSerializer.Serialize(new { type = "toast", text, isError }, WebPanelJson.Options));

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _shell.SelectedTabChanged -= OnSelectedTabChanged;
        WatchFocus(null);
    }

    private void Tick()
    {
        Flush();
        _timer.Interval = IsLively() ? FastInterval : SlowInterval;
    }

    private bool IsLively() =>
        DateTime.UtcNow < _fastUntilUtc ||
        _shell.Tabs.Any(t => t.IsBusy) ||
        _shell.Learning is { IsActive: true } ||
        _shell.SelectedTab.Voice is { IsActive: true } ||
        _shell.SelectedTab.IsPickingPoint;

    private void OnSelectedTabChanged(object? sender, EventArgs e)
    {
        WatchFocus(_shell.SelectedTab);
        Flush();
    }

    private void WatchFocus(ChatViewModel? tab)
    {
        if (_focusTab is not null)
        {
            _focusTab.ComposerFocusRequested -= OnFocusRequested;
        }

        _focusTab = tab;
        if (tab is not null)
        {
            tab.ComposerFocusRequested += OnFocusRequested;
        }
    }

    private void OnFocusRequested(object? sender, EventArgs e)
    {
        Flush();
        if (_ready)
        {
            Post("""{"type":"focusComposer"}""");
        }
    }

    private void Post(string json)
    {
        try
        {
            _channel.PostJson(json);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CopilotLog.Warn("Web panel: posting to the page failed", ex);
        }
    }
}
