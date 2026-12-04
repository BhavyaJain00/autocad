using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Tools;

namespace RevitCopilot.Plugin.Ui.Tests;

// The view and drawing-set tools are registered with the add-in with the right risks (no Revit type is touched here;
// the tool bodies need Revit and are compile-verified only).
public sealed class SheetsToolsTests
{
    [Theory]
    [InlineData("create_views", ToolRisk.Write)]
    [InlineData("set_view_properties", ToolRisk.Write)]
    [InlineData("add_dimensions", ToolRisk.Write)]
    [InlineData("tag_elements", ToolRisk.Write)]
    [InlineData("plan_drawing_set", ToolRisk.Read)]
    [InlineData("create_drawing_set", ToolRisk.Write)]
    [InlineData("create_sheets", ToolRisk.Write)]
    [InlineData("export_pdf", ToolRisk.Destructive)]
    public void The_drawing_set_tools_are_registered(string name, ToolRisk risk)
    {
        var registry = ToolRegistry.CreateDefault();
        Assert.True(registry.TryGet(name, out var spec), name + " is not registered.");
        Assert.Equal(risk, spec.Definition.Risk);
        Assert.Empty(spec.Definition.Lint());
        Assert.NotNull(spec.Handler);
    }
}
