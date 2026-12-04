using System.Windows.Threading;
using RevitCopilot.Core;
using RevitCopilot.Core.Panel;
using RevitCopilot.Plugin.Resources;
using RevitCopilot.Plugin.ViewModels;

namespace RevitCopilot.Plugin.Views;

/// <summary>
/// The chat pane in the AI Copilot palette: the WPF pane (<see cref="CopilotPane"/>) or the web pane
/// (<see cref="Web.WebCopilotPane"/>, WebView2). Both run the same view models.
/// </summary>
public interface ICopilotPaneView
{
    /// <summary>The chat tabs.</summary>
    CopilotPanelViewModel Shell { get; }

    /// <summary>The Focus button and the drawing-area settings.</summary>
    FocusLayoutViewModel Layout { get; }

    /// <summary>The selected tab.</summary>
    ChatViewModel ViewModel { get; }

    /// <summary>The theme currently applied.</summary>
    PanelTheme Theme { get; }

    /// <summary>Re-colors the pane (UI thread).</summary>
    void ApplyTheme(PanelTheme theme);

    /// <summary>Shows the tab of chat session <paramref name="sessionId"/>.</summary>
    void ShowSession(string? sessionId);

    /// <summary>The pane's own × button was pressed (the palette has no title bar): the host hides the palette.</summary>
    event EventHandler? CloseRequested;
}

/// <summary>Creates the panel's view models the same way for both panes.</summary>
internal static class CopilotShellFactory
{
    /// <summary>The tabs view model and the drawing-area view model for <paramref name="backend"/>.</summary>
    public static (CopilotPanelViewModel Shell, FocusLayoutViewModel Layout) Create(
        ICopilotBackend backend,
        CopilotPaneOptions options,
        Dispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(options);
        var filePicker = options.FilePicker ?? new WpfFilePicker();
        var panelSettings = new PanelSettingsStore(options.PanelSettingsPath);
        var copilotSettings = new CopilotSettingsStore(options.SettingsPath);
        var voice = options.EnableVoice ? options.Voice ?? new Voice.VoiceInputService() : null;
        var knowledge = (backend as CopilotBackend)?.Knowledge.Directory ?? AppPaths.Knowledge;
        var hub = backend as ICopilotHub;
        var quickPrompts = options.EnableQuickPrompts ? new QuickPromptsViewModel(panelSettings) : null;
        CopilotPanelViewModel? shell = null;
        var layout = new FocusLayoutViewModel(options.FocusLayout, panelSettings, problem => shell?.SelectedTab.ShowNotice(problem, isError: true));
        shell = new CopilotPanelViewModel(
            hub ?? new SingleSessionHub(backend),
            session => new ChatViewModel(session, dispatcher, filePicker, panelSettings, copilotSettings, voice)
            {
                KnowledgeDirectory = knowledge,
                FolderOpener = options.OpenFolder,
                FileRevealer = options.RevealFile,
                Interaction = options.Interaction,
                QuickPrompts = quickPrompts,
                Layout = layout,
            },
            canCreateTabs: hub is not null,
            recorder: options.Recorder);
        return (shell, layout);
    }
}
