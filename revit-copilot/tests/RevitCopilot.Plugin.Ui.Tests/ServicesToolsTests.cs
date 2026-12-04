using System.Text.Json.Nodes;
using RevitCopilot.Core.Learning;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Tools;

namespace RevitCopilot.Plugin.Ui.Tests;

// The services / presentation tools are registered with the add-in (no Revit type is touched here; the tool bodies
// need Revit and are compile-verified only).
public sealed class ServicesToolsTests
{
    [Theory]
    [InlineData("load_family")]
    [InlineData("place_services_legend")]
    [InlineData("set_presentation_style")]
    [InlineData("export_view_png")]
    public void The_services_and_presentation_tools_are_registered_as_write_tools(string name)
    {
        var registry = ToolRegistry.CreateDefault();
        Assert.True(registry.TryGet(name, out var spec), name + " is not registered.");
        Assert.Equal(ToolRisk.Write, spec.Definition.Risk);
        Assert.Empty(spec.Definition.Lint());
        Assert.NotNull(spec.Handler);
    }

    // The built-in recipes (Core\Learning\BuiltIn) are tool calls the AI repeats: every step must name a registered tool
    // and its arguments must pass that tool's schema.
    [Fact]
    public void The_built_in_recipes_call_registered_tools_with_valid_arguments()
    {
        var registry = ToolRegistry.CreateDefault();
        Assert.Equal(3, BuiltInKnowledge.Recipes.Count);
        foreach (var builtIn in BuiltInKnowledge.Recipes)
        {
            var steps = JsonNode.Parse(KnowledgeStore.ParseRecipe(builtIn.Slug, builtIn.Markdown).Steps)!.AsArray();
            foreach (var step in steps)
            {
                var tool = step!["tool"]!.GetValue<string>();
                Assert.True(registry.TryGet(tool, out var spec), $"{builtIn.Slug}: {tool} is not registered.");
                var errors = JsonSchemaValidator.Validate(spec.Definition.InputSchema, step["arguments"]?.DeepClone() ?? new JsonObject());
                Assert.True(errors.Count == 0, $"{builtIn.Slug}: {tool}: {string.Join("; ", errors)}");
            }
        }
    }
}
