using Autodesk.Revit.UI;
using RevitCopilot.Core.Panel;

namespace RevitCopilot.Plugin.Revit;

/// <summary>
/// The hooks of "click to point" / "select and ask" (<see cref="Interaction.RevitDrawingInteraction"/>), "Learn from
/// me" (<see cref="Learning.RevitActionRecorder"/>) and focus mode (<see cref="Palette.RevitFocusLayout"/>, which also
/// restores the ribbon when Revit closes). OnStartup, Revit's main thread; RevitApp disposes the interaction and the
/// recorder when Revit closes.
/// </summary>
internal static partial class HostServices
{
    static partial void CreateInteractionPart(UIControlledApplication application, RevitDispatcher dispatcher, CopilotBackend backend, ref Interaction.IDrawingInteraction? interaction) =>
        interaction = new Interaction.RevitDrawingInteraction(application, dispatcher, backend.DrawingQueue);

    static partial void CreateRecorderPart(RevitDispatcher dispatcher, RevisionTracker revisions, CopilotBackend backend, ref Learning.IUserActionRecorder? recorder) =>
        recorder = new Learning.RevitActionRecorder(dispatcher, revisions, backend.Knowledge);

    static partial void CreateFocusLayoutPart(UIControlledApplication application, RevitDispatcher dispatcher, ref Palette.IFocusLayoutHost? focus) =>
        focus = new Palette.RevitFocusLayout(application).Controller;
}
