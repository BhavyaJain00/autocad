using System.IO;
using System.Reflection;
using Autodesk.Revit.UI;
using RevitCopilot.Core.Diagnostics;

namespace RevitCopilot.Plugin.Revit;

/// <summary>Facts about the hosting Revit session (product, version, process, active model).</summary>
public static class RevitHost
{
    private static string _versionYear = "2027";
    private static string _versionBuild = string.Empty;
    private static string _productName = "Revit 2027";

    /// <summary>The Revit process id.</summary>
    public static int ProcessId { get; } = Environment.ProcessId;

    /// <summary>Version of this add-in ("0.1.0").</summary>
    public static string PluginVersion { get; } =
        typeof(RevitHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(RevitHost).Assembly.GetName().Version?.ToString(3)
        ?? "0.0.0";

    /// <summary>Product year ("2027").</summary>
    public static string VersionYear => _versionYear;

    /// <summary>Revit's build ("27.0.10.28").</summary>
    public static string Release => string.IsNullOrEmpty(_versionBuild) ? _versionYear : _versionBuild;

    /// <summary>"Revit 2027" (or the product's own name, e.g. "Autodesk Revit 2027").</summary>
    public static string ProductName => _productName;

    /// <summary>Reads the version facts once at start-up (OnStartup).</summary>
    public static void Initialize(UIControlledApplication application)
    {
        try
        {
            var app = application.ControlledApplication;
            _versionYear = string.IsNullOrWhiteSpace(app.VersionNumber) ? _versionYear : app.VersionNumber.Trim();
            _versionBuild = app.SubVersionNumber ?? string.Empty;
            _productName = "Revit " + _versionYear;
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not read Revit's version", ex);
        }
    }

    /// <summary>File name of the active model ("House.rvt"), or null when none is open. API context or main thread.</summary>
    public static string? ActiveDocumentTitle()
    {
        try
        {
            var document = RevitDispatcher.Current?.UiApplication?.ActiveUIDocument?.Document;
            return document is null ? null : DrawingDirectory.Title(document);
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not read the active model name", ex);
            return null;
        }
    }

    /// <summary>
    /// Tells the user something short (start-up problems): Revit has no command line, so a task dialog when called from a
    /// command, otherwise only the log.
    /// </summary>
    public static void WriteLine(string message, bool dialog = false)
    {
        CopilotLog.Info("User message: " + message);
        if (!dialog)
        {
            return;
        }

        try
        {
            TaskDialog.Show("AI Copilot", message);
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not show a message", ex);
        }
    }

    /// <summary>Folder of the add-in DLL.</summary>
    public static string PluginDirectory =>
        Path.GetDirectoryName(typeof(RevitHost).Assembly.Location) ?? AppContext.BaseDirectory;
}
