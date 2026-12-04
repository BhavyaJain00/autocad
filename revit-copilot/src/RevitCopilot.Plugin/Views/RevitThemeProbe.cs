using System.IO;
using System.Runtime.CompilerServices;
using RevitCopilot.Plugin.Resources;
using RevitCopilot.Core.Diagnostics;

namespace RevitCopilot.Plugin.Views;

/// <summary>
/// Reads Revit's UI theme (UIThemeManager.CurrentTheme: Dark or Light). Returns null when Revit's API is not loaded
/// (unit tests render the pane without Revit) or the value cannot be read.
/// </summary>
internal static class RevitThemeProbe
{
    private static bool _failureLogged;

    /// <summary>The current Revit theme, or null when unavailable.</summary>
    public static PanelTheme? TryGetCurrent()
    {
        try
        {
            return ReadTheme();
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or TypeLoadException or MissingMethodException or DllNotFoundException or TypeInitializationException)
        {
            // RevitAPIUI.dll is not loaded (outside Revit).
            return null;
        }
        catch (Exception ex)
        {
            if (!_failureLogged)
            {
                _failureLogged = true;
                CopilotLog.Warn("Could not read Revit's UI theme; using the light theme", ex);
            }

            return null;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PanelTheme ReadTheme()
    {
        return Autodesk.Revit.UI.UIThemeManager.CurrentTheme == Autodesk.Revit.UI.UITheme.Dark ? PanelTheme.Dark : PanelTheme.Light;
    }
}
