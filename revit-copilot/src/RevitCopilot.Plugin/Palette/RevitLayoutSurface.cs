using System.Runtime.InteropServices;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using RevitCopilot.Core.Diagnostics;
using ComponentManager = Autodesk.Windows.ComponentManager;
using RibbonAutoHideMode = Autodesk.Internal.Windows.RibbonAutoHideMode;

namespace RevitCopilot.Plugin.Palette;

/// <summary>
/// <see cref="ILayoutSurface"/> inside Revit 2027. The ribbon is AdWindows' <c>Autodesk.Windows.ComponentManager.Ribbon</c>
/// (the same ribbon control as AutoCAD's) and its minimise state is <c>RibbonControl.AutoHideMode</c>
/// (<c>Autodesk.Internal.Windows.RibbonAutoHideMode</c>: None = full ribbon, HidePanelBar = tab names, HidePanel = panel
/// titles, CollapsePanels = panel buttons), which is what the ribbon's own minimise button cycles and is fully
/// reversible. Revit has no system variables, and its navigation bar and ViewCube are per-view user-interface settings
/// without an API, so those members report "cannot" (null / false) and focus mode leaves them alone; the active drawing
/// is reported as none so the controller does not try (and report) the ViewCube. Main thread only; never throws.
/// Compile-verified only: nothing here has run inside Revit yet.
/// </summary>
internal sealed class RevitLayoutSurface : ILayoutSurface
{
    /// <inheritdoc />
    public int? RibbonMode
    {
        get
        {
            try
            {
                return ComponentManager.Ribbon is { CanRibbonAutoHide: true } ribbon ? (int)ribbon.AutoHideMode : null;
            }
            catch (Exception ex) when (ex is InvalidOperationException or NullReferenceException or COMException)
            {
                CopilotLog.Warn("Could not read the ribbon state", ex);
                return null;
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>Always null in Revit: focus mode only minimises the ribbon (the ViewCube is a per-view setting).</remarks>
    public string? ActiveDrawingId => null;

    /// <inheritdoc />
    public int? ActiveViewCube => null;

    /// <inheritdoc />
    public bool TrySetRibbonMode(int mode)
    {
        try
        {
            if (ComponentManager.Ribbon is not { CanRibbonAutoHide: true } ribbon || !Enum.IsDefined(typeof(RibbonAutoHideMode), mode))
            {
                return false;
            }

            ribbon.AutoHideMode = (RibbonAutoHideMode)mode;
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NullReferenceException or COMException)
        {
            CopilotLog.Warn($"Could not set the ribbon state to {mode}", ex);
            return false;
        }
    }

    /// <inheritdoc />
    /// <remarks>Revit has no system variables: always null.</remarks>
    public int? GetSystemVariable(string name) => null;

    /// <inheritdoc />
    /// <remarks>Revit has no system variables: always false.</remarks>
    public bool TrySetSystemVariable(string name, int value) => false;

    /// <inheritdoc />
    /// <remarks>The ViewCube has no API in Revit: always false.</remarks>
    public bool TrySetActiveViewCube(int value) => false;
}

/// <summary>
/// Connects <see cref="FocusLayoutController"/> (over <see cref="RevitLayoutSurface"/>, state in
/// %LOCALAPPDATA%\RevitCopilot\focus-layout.json) to Revit: at start-up a ribbon that a crash left minimised is put back
/// (again on the first idle when the ribbon was not ready yet), and when Revit closes focus mode is switched off so the
/// user's ribbon comes back. Created in OnStartup by <c>HostServices.CreateFocusLayoutPart</c>; main thread only; never
/// throws into Revit.
/// </summary>
internal sealed class RevitFocusLayout : IDisposable
{
    private readonly UIControlledApplication _application;
    private bool _idleQueued;
    private bool _disposed;

    /// <summary>Creates the controller, recovers after a crash and follows Revit closing.</summary>
    public RevitFocusLayout(UIControlledApplication application, FocusLayoutStore? store = null)
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
        Store = store ?? new FocusLayoutStore();
        Controller = new FocusLayoutController(new RevitLayoutSurface(), Store);
        Recover();
        if (Store.Load().HasSomethingToRestore)
        {
            // The ribbon may not exist yet during start-up: try once more when Revit is idle.
            try
            {
                application.Idling += OnIdling;
                _idleQueued = true;
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException)
            {
                CopilotLog.Warn("Focus mode: could not wait for Revit's first idle to restore the ribbon", ex);
            }
        }

        try
        {
            application.ApplicationClosing += OnApplicationClosing;
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException)
        {
            CopilotLog.Warn("Focus mode: could not follow Revit closing (the ribbon is restored at the next start instead)", ex);
        }
    }

    /// <summary>Focus mode for the panel.</summary>
    public FocusLayoutController Controller { get; }

    /// <summary>Where focus mode remembers what to put back.</summary>
    public FocusLayoutStore Store { get; }

    /// <summary>Switches focus mode off (the user's ribbon comes back) and detaches from Revit.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        TurnOff();
        try
        {
            _application.ApplicationClosing -= OnApplicationClosing;
            if (_idleQueued)
            {
                _idleQueued = false;
                _application.Idling -= OnIdling;
            }
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException)
        {
            CopilotLog.Warn("Focus mode: detaching from Revit's events failed", ex);
        }
    }

    private void Recover()
    {
        try
        {
            Controller.RecoverIfNeeded();
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or NullReferenceException)
        {
            CopilotLog.Warn("Focus mode: could not restore the layout left by the last session", ex);
        }
    }

    private void TurnOff()
    {
        try
        {
            if (Controller.IsFocusMode)
            {
                _ = Controller.SetFocusMode(false);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or NullReferenceException)
        {
            CopilotLog.Warn("Focus mode: could not restore the layout", ex);
        }
    }

    private void OnIdling(object? sender, IdlingEventArgs e)
    {
        if (_idleQueued)
        {
            _idleQueued = false;
            try
            {
                _application.Idling -= OnIdling;
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException)
            {
                CopilotLog.Warn("Focus mode: could not stop waiting for idle", ex);
            }
        }

        if (!_disposed)
        {
            Recover();
        }
    }

    // Revit is closing (not cancellable): the user's ribbon comes back before the window goes away.
    private void OnApplicationClosing(object? sender, ApplicationClosingEventArgs e) => Dispose();
}
