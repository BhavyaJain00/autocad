using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using AcadCopilot.Plugin.Resources;
using AcadCopilot.Plugin.ViewModels;
using AcadCopilot.Plugin.Voice;
using AcadCopilot.Core.Diagnostics;
using AcadCopilot.Core.Panel;

namespace AcadCopilot.Plugin.Views;

/// <summary>Options for <see cref="CopilotPane"/> (tests and hosts other than AutoCAD's dockable pane).</summary>
public sealed record CopilotPaneOptions
{
    /// <summary>Fixed theme; null follows AutoCAD's UI theme (UIThemeManager) and updates when it changes.</summary>
    public PanelTheme? Theme { get; init; }

    /// <summary>Attachment picker; null uses the Windows open-file dialog.</summary>
    public IFilePicker? FilePicker { get; init; }

    /// <summary>Panel settings file; null uses %LOCALAPPDATA%\AcadCopilot\panel.json.</summary>
    public string? PanelSettingsPath { get; init; }

    /// <summary>
    /// The settings file shared with the backend, where the Watch / Fast choice is kept; null uses
    /// %LOCALAPPDATA%\AcadCopilot\settings.json (the backend's default).
    /// </summary>
    public string? SettingsPath { get; init; }

    /// <summary>When true (default) the provider sign-in states are checked when the pane is shown.</summary>
    public bool CheckProviderStatusOnLoad { get; init; } = true;

    /// <summary>
    /// Voice input of the tabs; null uses Windows speech recognition (<see cref="WindowsSpeechEngineFactory"/>), which
    /// opens the microphone only when the mic button is clicked.
    /// </summary>
    public VoiceInputService? Voice { get; init; }

    /// <summary>False hides the mic button.</summary>
    public bool EnableVoice { get; init; } = true;

    /// <summary>Opens a folder (the knowledge folder link); null uses Windows Explorer.</summary>
    public Action<string>? OpenFolder { get; init; }

    /// <summary>Shows an exported picture selected in its folder ("Open exports folder"); null uses Windows Explorer.</summary>
    public Action<string>? RevealFile { get; init; }

    /// <summary>The "Learn from me" recorder of the session; null hides the Learning bar.</summary>
    public AcadCopilot.Plugin.Learning.IUserActionRecorder? Recorder { get; init; }

    /// <summary>
    /// The drawing link for the composer's 📍 Point button and the "5 objects selected" chip
    /// (<see cref="AcadCopilot.Plugin.Interaction.AcadDrawingInteraction"/> inside AutoCAD); null hides both.
    /// </summary>
    public AcadCopilot.Plugin.Interaction.IDrawingInteraction? Interaction { get; init; }

    /// <summary>False hides the ⚡ quick-prompt menu.</summary>
    public bool EnableQuickPrompts { get; init; } = true;

    /// <summary>
    /// Focus mode (more room for the drawing) inside AutoCAD (<see cref="AcadCopilot.Plugin.Palette.FocusLayoutController"/>);
    /// null hides the Focus button. The DRAWING AREA settings are shown either way.
    /// </summary>
    public AcadCopilot.Plugin.Palette.IFocusLayoutHost? FocusLayout { get; init; }
}

/// <summary>
/// The chat panel hosted in AutoCAD's dockable pane, laid out like a browser's AI side panel: a top bar with the chat menu
/// (<see cref="CopilotPanelViewModel"/>'s tabs), the ⋮ menu and ×; the conversation of the selected chat
/// (<see cref="ChatViewModel"/>, the pane's DataContext) or its greeting; and the rounded message box with the + menu,
/// the AI / model pill, Watch / Fast, the mic and Send.
/// </summary>
public partial class CopilotPane : UserControl, ICopilotPaneView
{
    private static readonly TimeSpan StatusRefreshAge = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ThemePollInterval = TimeSpan.FromSeconds(2);

    /// <inheritdoc />
    public event EventHandler? CloseRequested;

    /// <summary>Asks the host to hide the palette (the pane's × button).</summary>
    protected void RequestClose() => CloseRequested?.Invoke(this, EventArgs.Empty);

    private readonly CopilotPaneOptions _options;
    private readonly DispatcherTimer? _themeTimer;
    private readonly MenuParts[] _menus;
    private bool _stickToBottom = true;
    private ChatViewModel? _shownTab;

    /// <summary>
    /// Creates the pane for <paramref name="backend"/> (called on AutoCAD's main thread). A backend that is also an
    /// <see cref="ICopilotHub"/> (the plug-in's <see cref="CopilotBackend"/>) gets chat tabs; any other backend is one
    /// fixed conversation.
    /// </summary>
    public CopilotPane(ICopilotBackend backend)
        : this(backend, new CopilotPaneOptions())
    {
    }

    /// <summary>Creates the pane with explicit options.</summary>
    public CopilotPane(ICopilotBackend backend, CopilotPaneOptions options)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(options);
        Backend = backend;
        _options = options;
        InitializeComponent();

        ApplyTheme(options.Theme ?? AcadThemeProbe.TryGetCurrent() ?? PanelTheme.Light);
        if (options.Theme is null)
        {
            _themeTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = ThemePollInterval };
            _themeTimer.Tick += (_, _) => FollowAcadTheme();
        }

        var created = CopilotShellFactory.Create(backend, options, Dispatcher);
        Shell = created.Shell;
        Layout = created.Layout;
        Shell.SelectedTabChanged += (_, _) => ShowSelectedTab();
        TabStrip.DataContext = Shell;
        ShellStrips.DataContext = Shell;
        ShowSelectedTab();

        // The top bar's menus open downwards, the message box's upwards.
        _menus =
        [
            new(ChatMenuButton, ChatMenuPopup, ChatMenu, Below: true, AlignRight: false),
            new(MoreButton, MorePopup, MoreMenu, Below: true, AlignRight: true),
            new(PlusButton, PlusPopup, PlusMenu, Below: false, AlignRight: false),
            new(ModelPill, ModelPopup, ModelMenu, Below: false, AlignRight: true),
        ];
        foreach (var menu in _menus)
        {
            SetUpMenu(menu);
        }

        CloseButton.Click += (_, _) => RequestClose();

        Composer.PreviewKeyDown += OnComposerPreviewKeyDown;
        Composer.SelectionChanged += (_, _) => ViewModel.ComposerCaret = Composer.CaretIndex;
        PreviewKeyDown += OnPanePreviewKeyDown;
        ConversationScroll.ScrollChanged += OnConversationScrollChanged;
        ComposerFrame.SizeChanged += (_, e) => ApplyCompactComposer(e.NewSize.Width);
        ComposerFrame.DragOver += OnComposerDragOver;
        ComposerFrame.Drop += OnComposerDrop;
        Loaded += OnLoaded;
        Unloaded += (_, _) =>
        {
            _themeTimer?.Stop();
            CloseMenus();
        };
    }

    /// <summary>Focus mode and the drawing-area settings (shared by the tabs; ⋮ > Focus mode).</summary>
    public FocusLayoutViewModel Layout { get; }

    /// <summary>
    /// True while the message box is narrower than <see cref="CompactComposerWidth"/>: the AI pill leaves out the model and
    /// Watch / Fast show their icon only, so Send / Stop always fit.
    /// </summary>
    public bool IsCompactComposer { get; private set; }

    /// <summary>The backend the view model talks to.</summary>
    public ICopilotBackend Backend { get; }

    /// <summary>The chat tabs.</summary>
    public CopilotPanelViewModel Shell { get; }

    /// <summary>The view model of the selected tab (the DataContext).</summary>
    public ChatViewModel ViewModel => Shell.SelectedTab;

    /// <summary>
    /// Where the plug-in reports the AutoCAD tool calls it runs (full arguments and results), so the CAD activity rows
    /// can list each command typed, what it created or erased, warnings and the capture_view picture. The same object
    /// is the backend's attached UI, so a caller holding the backend can use <c>backend.Ui as IToolActivitySink</c>.
    /// </summary>
    public IToolActivitySink ActivitySink => ViewModel;

    /// <summary>Shows the tab of chat session <paramref name="sessionId"/> (a question or approval waits there).</summary>
    public void ShowSession(string? sessionId) => Shell.ShowSession(sessionId);

    /// <summary>The theme currently applied.</summary>
    public PanelTheme Theme { get; private set; }

    /// <summary>True while one of the pane's pop-up menus (chats, ⋮, +, AI / model) is open.</summary>
    public bool IsMenuOpen => _menus.Any(menu => menu.Popup.IsOpen);

    /// <summary>Re-colors the panel (call on the UI thread, e.g. from AutoCAD's ThemeChanged event).</summary>
    public void ApplyTheme(PanelTheme theme)
    {
        var dictionaries = Resources.MergedDictionaries;
        var palette = PanelThemes.CreatePane(theme);
        if (dictionaries.Count > 0)
        {
            dictionaries[0] = palette;
        }
        else
        {
            dictionaries.Add(palette);
        }

        Theme = theme;
    }

    /// <summary>Closes any open pop-up menu.</summary>
    public void CloseMenus()
    {
        foreach (var menu in _menus)
        {
            menu.Toggle.IsChecked = false;
        }
    }

    /// <summary>
    /// Where the pop-up menu of <paramref name="popup"/> opens, in this pane's coordinates: the top-left corner of the popup
    /// (the menu card's shadow margin included) at its preferred place, before Windows keeps it on screen. Lays the menu out
    /// at its natural size. Off-screen renders use it to draw an open menu over the pane without opening a popup window.
    /// </summary>
    internal Point GetMenuOrigin(Popup popup)
    {
        var parts = _menus.Single(menu => ReferenceEquals(menu.Popup, popup));
        parts.Menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var (under, over) = MenuOffsets(parts.Menu.DesiredSize, parts.Toggle.RenderSize, parts.Menu.Margin, parts.AlignRight, scale: 1);
        var offset = parts.Below ? under : over;
        var corner = parts.Toggle.TranslatePoint(default, this);
        return new Point(corner.X + offset.X, corner.Y + offset.Y);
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
    }

    private void ShowSelectedTab()
    {
        var tab = Shell.SelectedTab;
        if (ReferenceEquals(_shownTab, tab))
        {
            return;
        }

        if (_shownTab is not null)
        {
            _shownTab.ComposerFocusRequested -= OnComposerFocusRequested;
        }

        _shownTab = tab;
        tab.ComposerFocusRequested += OnComposerFocusRequested;
        DataContext = tab;
        _stickToBottom = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => ConversationScroll.ScrollToEnd()));
    }

    private void OnComposerFocusRequested(object? sender, EventArgs e) => FocusComposer();

    private void FollowAcadTheme()
    {
        if (AcadThemeProbe.TryGetCurrent() is { } theme && theme != Theme)
        {
            ApplyTheme(theme);
        }
    }

    /// <summary>
    /// A pop-up menu: placed under (or above) its button, aligned to its left (or right) edge; any button in it closes it
    /// after its command ran; the keyboard moves into it when it opens and back to its button when it closes.
    /// </summary>
    private void SetUpMenu(MenuParts parts)
    {
        var (toggle, popup, menu, below, alignRight) = parts;
        popup.CustomPopupPlacementCallback = (popupSize, targetSize, _) => PlaceMenu(toggle, menu, popupSize, targetSize, below, alignRight);
        menu.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, _) =>
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => toggle.IsChecked = false))));
        popup.Opened += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            menu.MoveFocus(new TraversalRequest(FocusNavigationDirection.First))));
        popup.Closed += (_, _) =>
        {
            if (menu.IsKeyboardFocusWithin)
            {
                toggle.Focus();
            }
        };
    }

    private static CustomPopupPlacement[] PlaceMenu(FrameworkElement target, FrameworkElement menu, Size popupSize, Size targetSize, bool below, bool alignRight)
    {
        // Sizes come in the popup's own units (device pixels on a scaled screen): scale the card's shadow margin to match.
        var scale = target.ActualWidth > 0 ? targetSize.Width / target.ActualWidth : 1;
        var (under, over) = MenuOffsets(popupSize, targetSize, menu.Margin, alignRight, scale);
        return below
            ? [new CustomPopupPlacement(under, PopupPrimaryAxis.Horizontal), new CustomPopupPlacement(over, PopupPrimaryAxis.Horizontal)]
            : [new CustomPopupPlacement(over, PopupPrimaryAxis.Horizontal), new CustomPopupPlacement(under, PopupPrimaryAxis.Horizontal)];
    }

    // The two places of a menu card, as offsets from its button's top-left corner to the popup's: just under the button or
    // just over it, the card's edge on the button's left (or right) edge, its shadow margin hanging outside.
    private static (Point Under, Point Over) MenuOffsets(Size popupSize, Size targetSize, Thickness margin, bool alignRight, double scale)
    {
        var x = alignRight ? targetSize.Width - popupSize.Width + (margin.Right * scale) : -margin.Left * scale;
        var under = new Point(x, targetSize.Height - ((margin.Top - 4) * scale));
        var over = new Point(x, -popupSize.Height + ((margin.Bottom - 6) * scale));
        return (under, over);
    }

    /// <summary>A pop-up menu of the pane: its button, its popup, the card inside and where it opens.</summary>
    private readonly record struct MenuParts(ToggleButton Toggle, Popup Popup, FrameworkElement Menu, bool Below, bool AlignRight);

    private void OnComposerPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter && e.Key != Key.Return)
        {
            return;
        }

        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            return;
        }

        e.Handled = true;
        if (ViewModel.SendCommand.CanExecute(null))
        {
            _stickToBottom = true;
            ViewModel.SendCommand.Execute(null);
        }
        else if (ViewModel.IsBusy && ViewModel.AddToQueueCommand.CanExecute(null))
        {
            // Enter while this chat is working: the request waits in the queue and runs next.
            ViewModel.AddToQueueCommand.Execute(null);
        }
    }

    private void OnPanePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _menus.FirstOrDefault(menu => menu.Popup.IsOpen) is { Toggle: { } open })
        {
            // Esc closes an open menu first and leaves the keyboard on its button.
            e.Handled = true;
            open.IsChecked = false;
            open.Focus();
            return;
        }

        var voice = ViewModel.Voice;
        if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.Control && voice is not null)
        {
            // Ctrl+Space: start / stop voice input.
            e.Handled = true;
            voice.ToggleCommand.Execute(null);
            FocusComposer();
            return;
        }

        if (e.Key == Key.Escape && voice is { IsActive: true })
        {
            // Esc while listening stops listening (the words stay); a second Esc stops the AI.
            e.Handled = true;
            _ = voice.StopAsync(allowAutoSend: false);
            return;
        }

        if (e.Key == Key.Escape && ViewModel.IsQuickMenuOpen)
        {
            e.Handled = true;
            ViewModel.IsQuickMenuOpen = false;
            return;
        }

        if (e.Key == Key.Escape && ViewModel.ShowPickBanner)
        {
            // Esc in the panel while AutoCAD waits for a click ends the pick (as Esc in AutoCAD does).
            e.Handled = true;
            ViewModel.CancelPickCommand.Execute(null);
            return;
        }

        if (e.Key == Key.Escape && ViewModel.IsSettingsOpen && !VoiceLanguageCombo.IsDropDownOpen)
        {
            // Esc on the settings page goes back to the chat.
            e.Handled = true;
            ViewModel.ToggleSettingsCommand.Execute(null);
            return;
        }

        if (e.Key == Key.Escape && ViewModel.IsBusy)
        {
            e.Handled = true;
            ViewModel.StopCommand.Execute(null);
        }
    }

    private void OnConversationScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentHeightChange != 0)
        {
            if (_stickToBottom)
            {
                ConversationScroll.ScrollToEnd();
            }
        }
        else
        {
            _stickToBottom = ConversationScroll.VerticalOffset >= ConversationScroll.ScrollableHeight - 8;
        }
    }

    private void FocusComposer()
    {
        Composer.Focus();
        Composer.CaretIndex = ViewModel.PendingComposerCaret is { } caret ? Math.Clamp(caret, 0, Composer.Text.Length) : Composer.Text.Length;
    }

    /// <summary>
    /// Below this message-box width the AI pill shows only the AI's name and Watch / Fast only their icon, so the mic and
    /// Send / Stop always fit (the panel is then narrower than about 405 px).
    /// </summary>
    public const double CompactComposerWidth = 380;

    private void ApplyCompactComposer(double width)
    {
        var compact = width > 0 && width < CompactComposerWidth;
        IsCompactComposer = compact;
        var labels = compact ? Visibility.Collapsed : Visibility.Visible;
        WatchLabel.Visibility = labels;
        FastLabel.Visibility = labels;
        ModelPillModel.Visibility = labels;

        // A tighter AI pill leaves its name room next to the buttons of a working chat (queue, Stop).
        ModelPill.Padding = compact ? new Thickness(9, 0, 7, 0) : new Thickness(11, 0, 9, 0);

        // Icon only: a round 34 px button (the labelled padding leaves room for the text on the right).
        foreach (var pill in new[] { WatchPill, FastPill })
        {
            pill.Width = compact ? 34 : double.NaN;
            pill.Padding = compact ? new Thickness(0) : new Thickness(9, 0, 11, 0);
        }
    }

    // Queue rows can be dragged to a new place (the grip on the left); up / down buttons do the same from the keyboard.
    private Point _queueDragStart;
    private QueuedRequest? _queueDragItem;

    private void OnQueueGripMouseDown(object sender, MouseButtonEventArgs e)
    {
        _queueDragStart = e.GetPosition(this);
        _queueDragItem = (sender as FrameworkElement)?.DataContext as QueuedRequest;
    }

    private void OnQueueGripMouseMove(object sender, MouseEventArgs e)
    {
        if (_queueDragItem is not { } item || e.LeftButton != MouseButtonState.Pressed || sender is not DependencyObject source)
        {
            return;
        }

        var delta = e.GetPosition(this) - _queueDragStart;
        if (Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance && Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance)
        {
            return;
        }

        _queueDragItem = null;
        try
        {
            DragDrop.DoDragDrop(source, new DataObject(typeof(QueuedRequest), item), DragDropEffects.Move);
        }
        catch (InvalidOperationException ex)
        {
            CopilotLog.Warn("Queue drag failed", ex);
        }
    }

    private void OnQueueRowDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(QueuedRequest)) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnQueueRowDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(QueuedRequest)) is QueuedRequest dragged && (sender as FrameworkElement)?.DataContext is QueuedRequest target)
        {
            ViewModel.MoveQueued(dragged, ViewModel.Queue.IndexOf(target));
        }

        e.Handled = true;
    }

    private static void OnComposerDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnComposerDrop(object sender, DragEventArgs e)
    {
        try
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            {
                ViewModel.AddAttachments(files.Where(File.Exists));
            }
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            CopilotLog.Warn("Dropped files could not be read", ex);
        }

        e.Handled = true;
    }
}
