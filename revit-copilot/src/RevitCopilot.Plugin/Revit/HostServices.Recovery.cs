using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Panel;
using RevitCopilot.Plugin.Pane;
using RevitCopilot.Plugin.Recovery;

namespace RevitCopilot.Plugin.Revit;

/// <summary>
/// The crash-recovery part's hooks: the copilot's undo history starts listening to model changes at start-up (undo and
/// restore_checkpoint need every change) and forgets a model's steps when Revit clears its Undo list (Synchronize with
/// Central, Reload Latest), the "Resume previous job" cards attach to the pane, and on the first idle the resume monitor
/// checks the open model for an unfinished job of an ended Revit session.
/// </summary>
internal static partial class HostServices
{
    private static ControlledApplication? _undoResetSource;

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
            WatchUndoListResets(application.ControlledApplication);
        }
    }

    static partial void ShutdownRecoveryPart(RevitApp app)
    {
        ResumeMonitor.Stop();
        ResumeCards.Detach();
        StopWatchingUndoListResets();
        UndoHistory.Detach();
    }

    // Synchronize with Central and Reload Latest clear the model's Undo list: the recorded steps are gone too.
    private static void WatchUndoListResets(ControlledApplication application)
    {
        if (_undoResetSource is not null)
        {
            return;
        }

        try
        {
            application.DocumentSynchronizedWithCentral += OnSynchronizedWithCentral;
            application.DocumentReloadedLatest += OnReloadedLatest;
            _undoResetSource = application;
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Undo history: could not watch Synchronize with Central / Reload Latest", ex);
        }
    }

    private static void StopWatchingUndoListResets()
    {
        if (_undoResetSource is not { } application)
        {
            return;
        }

        _undoResetSource = null;
        try
        {
            application.DocumentSynchronizedWithCentral -= OnSynchronizedWithCentral;
            application.DocumentReloadedLatest -= OnReloadedLatest;
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Undo history: could not stop watching Synchronize with Central / Reload Latest", ex);
        }
    }

    private static void OnSynchronizedWithCentral(object? sender, DocumentSynchronizedWithCentralEventArgs e) => ResetUndoHistory(e);

    private static void OnReloadedLatest(object? sender, DocumentReloadedLatestEventArgs e) => ResetUndoHistory(e);

    private static void ResetUndoHistory(RevitAPIPostDocEventArgs e)
    {
        try
        {
            if (e.Status == RevitAPIEventStatus.Succeeded && e.Document is { } document)
            {
                UndoHistory.Reset(DrawingDirectory.IdOf(document));
            }
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Undo history: could not reset after Synchronize with Central / Reload Latest", ex);
        }
    }
}
