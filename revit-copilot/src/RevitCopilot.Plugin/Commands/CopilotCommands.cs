using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Plugin.Revit;

namespace RevitCopilot.Plugin.Commands;

/// <summary>Lets the ribbon buttons work with no model open (Revit's home screen) too.</summary>
public sealed class AlwaysAvailable : IExternalCommandAvailability
{
    /// <inheritdoc />
    public bool IsCommandAvailable(UIApplication applicationData, CategorySet selectedCategories) => true;
}

/// <summary>Ribbon "AI Copilot": shows the chat pane when hidden, hides it when shown.</summary>
[Transaction(TransactionMode.Manual)]
[Regeneration(RegenerationOption.Manual)]
public sealed class TogglePaneCommand : IExternalCommand
{
    /// <inheritdoc />
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            if (RevitApp.Current is not { Pane: { } pane })
            {
                TaskDialog.Show("AI Copilot", "The chat panel is not available: " + (RevitApp.Current?.StartupError ?? "see " + CopilotLog.FilePath));
                return Result.Cancelled;
            }

            pane.Toggle(commandData.Application);
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            CopilotLog.Error("AI Copilot command failed", ex);
            message = ex.Message;
            return Result.Failed;
        }
    }
}

/// <summary>Ribbon "Status": connection, tools, chats and folders of the copilot.</summary>
[Transaction(TransactionMode.ReadOnly)]
[Regeneration(RegenerationOption.Manual)]
public sealed class StatusCommand : IExternalCommand
{
    /// <inheritdoc />
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            var lines = RevitApp.Current?.DescribeStatus() ?? ["AI Copilot did not start. Log: " + CopilotLog.FilePath];
            var dialog = new TaskDialog("AI Copilot status")
            {
                MainInstruction = "AI Copilot " + RevitHost.PluginVersion,
                MainContent = string.Join(Environment.NewLine, lines),
            };
            dialog.Show();
            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            CopilotLog.Error("AI Copilot status failed", ex);
            message = ex.Message;
            return Result.Failed;
        }
    }
}
