using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Recovery;
using RevitCopilot.Plugin.Revit;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;

namespace RevitCopilot.Plugin.Recovery;

/// <summary>An unfinished job offered for the drawing that just became active (or none).</summary>
public sealed class ResumeOfferEventArgs : EventArgs
{
    /// <summary>Creates the arguments.</summary>
    public ResumeOfferEventArgs(string? drawingId, ResumeInfo? offer)
    {
        DrawingId = drawingId;
        Offer = offer;
    }

    /// <summary>The <see cref="DrawingDirectory"/> id of the drawing the offer is about.</summary>
    public string? DrawingId { get; }

    /// <summary>The newest unfinished job of that drawing from an Revit session that has ended; null = nothing to offer.</summary>
    public ResumeInfo? Offer { get; }
}

/// <summary>
/// Crash recovery at start-up: when a drawing is opened (and for the drawing open when the plug-in starts), looks for an
/// unfinished job journal of that drawing written by an Revit session that has ended, and exposes it as
/// <see cref="CurrentOffer"/> / <see cref="OfferChanged"/> so the panel can show a "Resume previous job" card. Also
/// deletes journals and checkpoint copies older than 7 days once. Main thread; never throws into Revit.
/// </summary>
public static class ResumeMonitor
{
    private static readonly HashSet<string> ResumedSessions = new(StringComparer.OrdinalIgnoreCase);
    private static bool _started;
    private static UIControlledApplication? _application;

    /// <summary>Raised on Revit's main thread when the offer changes (a drawing with an unfinished job became active, or it was dismissed).</summary>
    public static event EventHandler<ResumeOfferEventArgs>? OfferChanged;

    /// <summary>The current offer (null when there is none).</summary>
    public static ResumeInfo? CurrentOffer { get; private set; }

    /// <summary>The drawing id the current offer is about.</summary>
    public static string? CurrentDrawingId { get; private set; }

    /// <summary>
    /// Starts watching opened models and checks the active one (call once from the add-in's start-up or first idle, in
    /// the API context; calling again does nothing).
    /// </summary>
    public static void Start(UIControlledApplication application, UIApplication? current)
    {
        if (_started)
        {
            return;
        }

        try
        {
            _started = true;
            _application = application;
            RecoveryJournal.CleanOnce();
            application.ControlledApplication.DocumentOpened += OnDocumentOpened;
            if (current?.ActiveUIDocument?.Document is { } active)
            {
                Check(active);
            }
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Resume monitor: start failed", ex);
        }
    }

    /// <summary>Stops watching (plug-in shutdown).</summary>
    public static void Stop()
    {
        if (!_started)
        {
            return;
        }

        _started = false;
        try
        {
            if (_application is { } application)
            {
                application.ControlledApplication.DocumentOpened -= OnDocumentOpened;
            }
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Resume monitor: stop failed", ex);
        }
    }

    /// <summary>
    /// Looks for an unfinished job of <paramref name="document"/>'s drawing left by an ended Revit session and updates
    /// <see cref="CurrentOffer"/>. Returns the offer (null when none). Main thread.
    /// </summary>
    public static ResumeInfo? Check(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var offer = RecoveryJournal.FindUnfinished(document, otherSessionsOnly: true).FirstOrDefault(o => !WasResumed(o.Session));
        if (offer is not null)
        {
            CopilotLog.Info($"Recovery: unfinished job found for {offer.DrawingTitle}: {offer.Summarize()}");
            Publish(DrawingDirectory.IdOf(document), offer);
        }

        return offer;
    }

    /// <summary>
    /// The user dismissed the card (or resumed the job): the journal is never offered again. Returns false when it was
    /// not found. Any thread.
    /// </summary>
    public static bool Dismiss(string session)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(session);
        bool dismissed;
        try
        {
            dismissed = RecoveryJournal.Store.Dismiss(session);
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Resume monitor: dismiss failed", ex);
            return false;
        }

        if (CurrentOffer is { } offer && string.Equals(offer.Session, session, StringComparison.OrdinalIgnoreCase))
        {
            Publish(null, null);
        }

        return dismissed;
    }

    /// <summary>
    /// The user clicked Resume on the card: the job is not offered again in this Revit session, but its journal stays
    /// (not dismissed) so the AI's get_resume_info still finds it; a new plan (update_plan) retires it later. Any thread.
    /// </summary>
    public static void MarkResumed(string session)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(session);
        lock (ResumedSessions)
        {
            ResumedSessions.Add(session);
        }

        if (CurrentOffer is { } offer && string.Equals(offer.Session, session, StringComparison.OrdinalIgnoreCase))
        {
            Publish(null, null);
        }
    }

    /// <summary>True after <see cref="MarkResumed"/> for <paramref name="session"/> in this Revit session.</summary>
    public static bool WasResumed(string session)
    {
        lock (ResumedSessions)
        {
            return ResumedSessions.Contains(session);
        }
    }

    /// <summary>
    /// The message the panel sends to the chat when the user clicks "Resume" on the card: it makes the AI read the
    /// journal and continue (with the job's summary in case get_resume_info finds nothing).
    /// </summary>
    public static string ResumePrompt(ResumeInfo offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        var job = offer.PlanTitle is { Length: > 0 } title ? $"'{title}'" : "the modelling job";
        return $"Resume {job} on {offer.DrawingTitle ?? "this model"} where it stopped. Call get_resume_info first, check the model, " +
               "then continue with what remains. The job as recorded: " + offer.Summarize();
    }

    private static void OnDocumentOpened(object? sender, DocumentOpenedEventArgs e)
    {
        try
        {
            if (e.Status == RevitAPIEventStatus.Succeeded && e.Document is { IsLinked: false } document)
            {
                Check(document);
            }
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Resume monitor: checking an opened drawing failed", ex);
        }
    }

    private static void Publish(string? drawingId, ResumeInfo? offer)
    {
        CurrentOffer = offer;
        CurrentDrawingId = drawingId;
        try
        {
            OfferChanged?.Invoke(null, new ResumeOfferEventArgs(drawingId, offer));
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Resume monitor: a listener failed", ex);
        }
    }
}
