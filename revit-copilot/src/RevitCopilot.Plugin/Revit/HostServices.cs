using Autodesk.Revit.UI;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Panel;
using RevitCopilot.Plugin.Pane;

namespace RevitCopilot.Plugin.Revit;

/// <summary>
/// The optional parts of the add-in, wired into <see cref="RevitApp"/> through partial methods so each part lives in its
/// own file (HostServices.&lt;Part&gt;.cs next to the part): an unimplemented part simply does nothing. Every hook is
/// guarded: a failing part is logged and never stops the add-in.
/// </summary>
internal static partial class HostServices
{
    /// <summary>"Learn from me": the recorder of the user's own model changes (null = Learning bar hidden).</summary>
    public static Learning.IUserActionRecorder? CreateRecorder(RevitDispatcher dispatcher, RevisionTracker revisions, CopilotBackend backend)
    {
        Learning.IUserActionRecorder? recorder = null;
        Guard("Learn from me", () => CreateRecorderPart(dispatcher, revisions, backend, ref recorder));
        return recorder;
    }

    /// <summary>The composer's Point button and selection chip (null = hidden).</summary>
    public static Interaction.IDrawingInteraction? CreateInteraction(UIControlledApplication application, RevitDispatcher dispatcher, CopilotBackend backend)
    {
        Interaction.IDrawingInteraction? interaction = null;
        Guard("Point and selection", () => CreateInteractionPart(application, dispatcher, backend, ref interaction));
        return interaction;
    }

    /// <summary>Focus mode (more room for the views while the panel is open); null hides the Focus button.</summary>
    public static Palette.IFocusLayoutHost? CreateFocusLayout(UIControlledApplication application, RevitDispatcher dispatcher)
    {
        Palette.IFocusLayoutHost? focus = null;
        Guard("Focus mode", () => CreateFocusLayoutPart(application, dispatcher, ref focus));
        return focus;
    }

    /// <summary>Called once the dockable pane and its view models exist (OnStartup).</summary>
    public static void PaneCreated(PaneHost pane, CopilotBackend backend) =>
        Guard("Resume cards", () => PaneCreatedRecoveryPart(pane, backend));

    /// <summary>More ribbon buttons after "AI Copilot" (e.g. Quick Ask).</summary>
    public static IReadOnlyList<PushButtonData> ExtraRibbonButtons(string assemblyPath, string availabilityClass)
    {
        var buttons = new List<PushButtonData>();
        Guard("Quick Ask button", () => ExtraRibbonButtonsQuickAskPart(assemblyPath, availabilityClass, buttons));
        return buttons;
    }

    /// <summary>Revit's first Idling after start-up (API context; main window, ribbon and first model exist).</summary>
    public static void FirstIdle(RevitApp app, UIApplication uiApplication)
    {
        Guard("Crash recovery", () => FirstIdleRecoveryPart(app, uiApplication));
        Guard("Quick Ask", () => FirstIdleQuickAskPart(app, uiApplication));
    }

    /// <summary>Revit is closing.</summary>
    public static void Shutdown(RevitApp app)
    {
        Guard("Crash recovery shutdown", () => ShutdownRecoveryPart(app));
        Guard("Quick Ask shutdown", () => ShutdownQuickAskPart(app));
    }

    static partial void CreateRecorderPart(RevitDispatcher dispatcher, RevisionTracker revisions, CopilotBackend backend, ref Learning.IUserActionRecorder? recorder);

    static partial void CreateInteractionPart(UIControlledApplication application, RevitDispatcher dispatcher, CopilotBackend backend, ref Interaction.IDrawingInteraction? interaction);

    static partial void CreateFocusLayoutPart(UIControlledApplication application, RevitDispatcher dispatcher, ref Palette.IFocusLayoutHost? focus);

    static partial void PaneCreatedRecoveryPart(PaneHost pane, CopilotBackend backend);

    static partial void ExtraRibbonButtonsQuickAskPart(string assemblyPath, string availabilityClass, List<PushButtonData> buttons);

    static partial void FirstIdleRecoveryPart(RevitApp app, UIApplication uiApplication);

    static partial void FirstIdleQuickAskPart(RevitApp app, UIApplication uiApplication);

    static partial void ShutdownRecoveryPart(RevitApp app);

    static partial void ShutdownQuickAskPart(RevitApp app);

    private static void Guard(string part, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            CopilotLog.Error($"AI Copilot: '{part}' could not start", ex);
        }
    }
}
