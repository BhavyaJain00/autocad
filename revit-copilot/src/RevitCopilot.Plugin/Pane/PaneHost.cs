using System.Windows;
using Autodesk.Revit.UI;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Panel;
using RevitCopilot.Plugin.Revit;
using RevitCopilot.Plugin.Views;

namespace RevitCopilot.Plugin.Pane;

/// <summary>
/// Revit's dockable pane "AI Copilot" that hosts the WPF chat pane (<see cref="CopilotPane"/>), docked on the RIGHT of
/// the views like a browser's AI side panel. Revit only accepts dockable panes during start-up, so the pane (and its
/// view models) is created in OnStartup; Revit remembers where the user docked it and whether it was open.
/// Show / Hide must run in the API context (an external command or the dispatcher).
/// </summary>
public sealed class PaneHost : IDockablePaneProvider, IDisposable
{
    /// <summary>Fixed id of the dockable pane (Revit keys its saved dock state on it).</summary>
    public static readonly DockablePaneId PaneId = new(new Guid("6B1E2F4C-3A8D-4C5E-9F7A-2D1C3B4E5F60"));

    /// <summary>Pane title.</summary>
    public const string Title = "AI Copilot";

    /// <summary>Docked width on the first start, device-independent pixels.</summary>
    public const double DefaultWidth = 460;

    private readonly CopilotBackend _backend;
    private readonly RevitDispatcher _dispatcher;
    private readonly CopilotPaneOptions _options;
    private ICopilotPaneView? _pane;
    private UIControlledApplication? _application;

    /// <summary>Creates the host (the pane itself is created by <see cref="Register"/>).</summary>
    public PaneHost(CopilotBackend backend, RevitDispatcher dispatcher, CopilotPaneOptions options)
    {
        _backend = backend;
        _dispatcher = dispatcher;
        _options = options;
    }

    /// <summary>The chat pane, once created.</summary>
    public ICopilotPaneView? Pane => _pane;

    /// <summary>True when the pane is shown (best effort; API context or main thread).</summary>
    public bool IsVisible
    {
        get
        {
            try
            {
                return _application is { } app && DockablePane.PaneIsRegistered(PaneId) && app.GetDockablePane(PaneId).IsShown();
            }
            catch (Exception ex)
            {
                CopilotLog.Warn("Could not read the pane visibility", ex);
                return false;
            }
        }
    }

    /// <summary>Creates the chat pane and registers the dockable pane. Call from OnStartup.</summary>
    public void Register(UIControlledApplication application)
    {
        ArgumentNullException.ThrowIfNull(application);
        _application = application;
        _pane = new CopilotPane(_backend, _options);
        _pane.CloseRequested += (_, _) =>
        {
            CopilotLog.Info("Pane: closed from the panel's × button.");
            _ = _dispatcher.InvokeAsync(app => Hide(app));
        };
        application.RegisterDockablePane(PaneId, Title, this);
        CopilotLog.Info("Dockable pane registered.");
    }

    /// <inheritdoc />
    public void SetupDockablePane(DockablePaneProviderData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        data.FrameworkElement = (FrameworkElement)_pane!;
        data.VisibleByDefault = true;
        data.InitialState = new DockablePaneState
        {
            DockPosition = DockPosition.Right,
            MinimumWidth = 320,
        };
        try
        {
            data.EditorInteraction = new EditorInteraction(EditorInteractionType.KeepAlive);
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not set the pane's editor interaction", ex);
        }
    }

    /// <summary>Shows the pane. API context.</summary>
    public void Show(UIApplication app)
    {
        try
        {
            app.GetDockablePane(PaneId).Show();
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not show the AI Copilot pane", ex);
        }
    }

    /// <summary>Hides the pane. API context.</summary>
    public void Hide(UIApplication app)
    {
        try
        {
            app.GetDockablePane(PaneId).Hide();
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not hide the AI Copilot pane", ex);
        }
    }

    /// <summary>Shows the pane when hidden, hides it when shown. API context.</summary>
    public void Toggle(UIApplication app)
    {
        try
        {
            var pane = app.GetDockablePane(PaneId);
            if (pane.IsShown())
            {
                pane.Hide();
            }
            else
            {
                pane.Show();
            }
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not toggle the AI Copilot pane", ex);
        }
    }

    /// <summary>Shows the pane on the tab of <paramref name="sessionId"/>. API context.</summary>
    public void Reveal(UIApplication app, string? sessionId)
    {
        // Always Show: IsShown() is also true for a pane on a background tab, and Show is harmless when it is in front.
        Show(app);
        _pane?.ShowSession(sessionId);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_pane is IDisposable disposable)
        {
            try
            {
                disposable.Dispose();
            }
            catch (Exception ex)
            {
                CopilotLog.Warn("Releasing the chat pane failed", ex);
            }
        }
    }
}
