using RevitCopilot.Plugin.Tools.Services;

namespace RevitCopilot.Plugin.Tools;

/// <summary>
/// Services and presentation tools (Tools/Services): load_family (Revit content library or a .rfa path),
/// place_services_legend (electrical / plumbing fixture schedules and the "to be checked" note on the plan's sheet),
/// set_presentation_style (visual style, shadows, sun, background, surface colours) and export_view_png (a PNG in
/// Documents\RevitCopilot Exports with a preview). Compile-verified only (the handlers need Revit).
/// </summary>
public sealed partial class ToolRegistry
{
    static partial void AddServicesTools(List<ToolSpec> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        tools.Add(new ToolSpec(ServicesDefinitions.LoadFamilyDefinition(), FamilyLoader.LoadAsync));
        tools.Add(new ToolSpec(ServicesDefinitions.PlaceServicesLegendDefinition(), ServicesLegendWriter.PlaceAsync));
        tools.Add(new ToolSpec(ServicesDefinitions.SetPresentationStyleDefinition(), PresentationStyler.ApplyAsync));
        tools.Add(new ToolSpec(ServicesDefinitions.ExportViewPngDefinition(), ViewPngExporter.ExportAsync));
    }
}
