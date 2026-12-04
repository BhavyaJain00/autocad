using System.Windows.Threading;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Panel;
using RevitCopilot.Core.Recovery;
using RevitCopilot.Plugin.Pane;
using RevitCopilot.Plugin.Revit;

namespace RevitCopilot.Plugin.Recovery;

/// <summary>
/// The "Resume previous job" cards in the chat pane: when <see cref="ResumeMonitor"/> finds an unfinished job of a model
/// left by a Revit session that ended, the card goes into the tab working on that model (else the tab shown). Resume
/// sends <see cref="ResumeMonitor.ResumePrompt"/> in a tab bound to that model and stops offering the job in this session
/// (its journal stays for get_resume_info; the new chat's plan retires it); Dismiss retires the journal.
/// The active model is tracked from ViewActivated (the card's buttons run outside Revit's API context, where the
/// copilot must not read Revit). Main (UI) thread.
/// </summary>
internal static class ResumeCards
{
    private static PaneHost? _pane;
    private static UIControlledApplication? _application;
    private static volatile string? _activeDrawingId;

    /// <summary>Starts showing offers in <paramref name="pane"/> (start-up).</summary>
    public static void Attach(PaneHost pane)
    {
        ArgumentNullException.ThrowIfNull(pane);
        if (_pane is not null)
        {
            return;
        }

        _pane = pane;
        ResumeMonitor.OfferChanged += OnOfferChanged;
        if (ResumeMonitor.CurrentOffer is { } pending)
        {
            Show(pending, ResumeMonitor.CurrentDrawingId);
        }
    }

    /// <summary>Tracks which model is active (first idle, API context).</summary>
    public static void TrackActiveModel(UIControlledApplication application, UIApplication current)
    {
        ArgumentNullException.ThrowIfNull(application);
        if (_application is null)
        {
            _application = application;
            application.ViewActivated += OnViewActivated;
        }

        try
        {
            _activeDrawingId = current?.ActiveUIDocument?.Document is { } document ? DrawingDirectory.IdOf(document) : null;
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Resume cards: could not read the active model", ex);
        }
    }

    /// <summary>Stops (shutdown).</summary>
    public static void Detach()
    {
        ResumeMonitor.OfferChanged -= OnOfferChanged;
        if (_application is { } application)
        {
            try
            {
                application.ViewActivated -= OnViewActivated;
            }
            catch (Exception ex)
            {
                CopilotLog.Warn("Resume cards: could not detach ViewActivated", ex);
            }
        }

        _application = null;
        _pane = null;
    }

    private static void OnViewActivated(object? sender, ViewActivatedEventArgs e)
    {
        try
        {
            _activeDrawingId = e.CurrentActiveView?.Document is { } document ? DrawingDirectory.IdOf(document) : null;
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Resume cards: could not read the activated model", ex);
        }
    }

    // ResumeMonitor raises this on Revit's main thread, which is also the pane's UI thread; marshal if it ever is not.
    private static void OnOfferChanged(object? sender, ResumeOfferEventArgs e)
    {
        if (e.Offer is not { } offer)
        {
            return;
        }

        var drawingId = e.DrawingId;
        if (_pane?.Pane is DispatcherObject ui && !ui.CheckAccess())
        {
            _ = ui.Dispatcher.InvokeAsync(() => Show(offer, drawingId));
            return;
        }

        Show(offer, drawingId);
    }

    // The card goes into the tab working on that model, else the tab shown.
    private static void Show(ResumeInfo offer, string? drawingId)
    {
        try
        {
            if (_pane?.Pane is not { } pane)
            {
                return;
            }

            var shell = pane.Shell;
            var tab = (drawingId is null ? null : shell.TabForDrawing(drawingId)) ?? shell.SelectedTab;
            // The card calls the first callback after Resume too: only a Dismiss retires the journal.
            tab.ShowResumeOffer(offer, Forget, job => Resume(job, drawingId));
            CopilotLog.Info($"Recovery: offered to resume the unfinished job of {offer.DrawingTitle} (journal {offer.Session}).");
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Could not show the unfinished job card", ex);
        }
    }

    // Sends the resume prompt in a tab bound to the job's model (a new tab binds to the active model, so that model must
    // be the active one). False keeps the card open. UI thread.
    private static bool Resume(ResumeInfo offer, string? drawingId)
    {
        if (_pane?.Pane is not { } pane)
        {
            return false;
        }

        var shell = pane.Shell;
        var selected = shell.SelectedTab;
        var tab = drawingId is null ? selected : shell.TabForDrawing(drawingId);
        if (tab is null)
        {
            var title = offer.DrawingTitle ?? "the model of that job";
            if (!string.Equals(_activeDrawingId, drawingId, StringComparison.Ordinal))
            {
                selected.ShowNotice($"Switch to {title} in Revit first, then click Resume again.");
                return false;
            }

            tab = selected.Backend is ICopilotSession { Drawing: null } && !selected.IsBusy ? selected : shell.NewTab();
            if (tab is null)
            {
                selected.ShowNotice("Close a chat tab first (too many are open), then click Resume again.");
                return false;
            }
        }

        shell.SelectTab(tab);
        var job = offer.PlanTitle is { Length: > 0 } plan ? $": {plan}" : string.Empty;
        tab.SendOrQueue("Resume previous job" + job, ResumeMonitor.ResumePrompt(offer));
        ResumeMonitor.MarkResumed(offer.Session);
        CopilotLog.Info($"Recovery: resuming the unfinished job of {offer.DrawingTitle} (journal {offer.Session}).");
        return true;
    }

    // Dismiss retires the journal; after a Resume it must stay, or the AI's get_resume_info would find nothing.
    private static void Forget(ResumeInfo offer)
    {
        if (!ResumeMonitor.WasResumed(offer.Session))
        {
            ResumeMonitor.Dismiss(offer.Session);
        }
    }
}
