using Autodesk.Revit.UI;
using RevitCopilot.Core.Panel;
using RevitCopilot.Plugin.Pane;
using RevitCopilot.Plugin.Recovery;

namespace RevitCopilot.Plugin.Revit;

/// <summary>
/// The crash-recovery part's hooks: the copilot's undo history starts listening to model changes at start-up (undo and
/// restore_checkpoint need every change), the "Resume previous job" cards attach to the pane, and on the first idle the
/// resume monitor checks the open model for an unfinished job of an ended Revit session.
/// </summary>
internal static partial class HostServices
{
    static partial void PaneCreatedRecoveryPart(PaneHost pane, CopilotBackend backend)
    {
        if (RevitApp.Current?.Revisions is { } revisions)
        {
            UndoHistory.Attach(revisions);
        }

        ResumeCards.Attach(pane);
    }

    static partial void FirstIdleRecoveryPart(RevitApp app, UIApplication uiApplication)
    {
        if (app.Revisions is { } revisions)
        {
            UndoHistory.Attach(revisions);
        }

        if (app.Application is { } application)
        {
            ResumeCards.TrackActiveModel(application, uiApplication);
            ResumeMonitor.Start(application, uiApplication);
        }
    }

    static partial void ShutdownRecoveryPart(RevitApp app)
    {
        ResumeMonitor.Stop();
        ResumeCards.Detach();
        UndoHistory.Detach();
    }
}
