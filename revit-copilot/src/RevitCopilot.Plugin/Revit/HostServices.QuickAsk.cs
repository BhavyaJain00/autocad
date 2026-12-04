using Autodesk.Revit.UI;
using RevitCopilot.Plugin.Commands;
using RevitCopilot.Plugin.QuickAsk;

namespace RevitCopilot.Plugin.Revit;

/// <summary>
/// Quick Ask's hooks: the ribbon buttons "Quick Ask" and "AI Button" (after "AI Copilot"), the floating AI button,
/// box and shortcut on Revit's first Idling, and their release when Revit closes.
/// </summary>
internal static partial class HostServices
{
    static partial void ExtraRibbonButtonsQuickAskPart(string assemblyPath, string availabilityClass, List<PushButtonData> buttons) =>
        QuickAskRibbon.AddButtons(assemblyPath, availabilityClass, buttons);

    static partial void FirstIdleQuickAskPart(RevitApp app, UIApplication uiApplication) =>
        QuickAskService.Start(app, uiApplication);

    static partial void ShutdownQuickAskPart(RevitApp app) => QuickAskService.Stop();
}
