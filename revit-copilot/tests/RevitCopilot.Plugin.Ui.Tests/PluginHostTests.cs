using System.IO;
using RevitCopilot.Core.Interaction;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;
using RevitCopilot.Plugin.Tools;

namespace RevitCopilot.Plugin.Ui.Tests;

// Plug-in host pieces that run without Revit (no Revit type is touched here).
public sealed class ToolRegistryTests
{
    private static ToolSpec Spec(string name, ToolRisk risk = ToolRisk.Read) => new(
        new ToolDefinition { Name = name, Title = "Tool " + name, Description = "Does " + name + ".", Risk = risk, InputSchema = Schema.Object() },
        (_, _, _) => Task.FromResult(ToolResult.Ok()));

    [Fact]
    public void Default_registry_has_valid_unique_tools_including_get_model_info()
    {
        var registry = ToolRegistry.CreateDefault();

        Assert.True(registry.TryGet("get_model_info", out var info));
        Assert.Equal(ToolRisk.Read, info.Definition.Risk);
        Assert.All(registry.Definitions, d => Assert.Empty(d.Lint()));
        Assert.Equal(registry.Count, registry.Definitions.Select(d => d.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(registry.Definitions, d => BridgeTools.ReservedNames.Contains(d.Name));
        Assert.Empty(JsonSchemaValidator.Validate(info.Definition.InputSchema, new System.Text.Json.Nodes.JsonObject()));
    }

    [Fact]
    public void Tolerant_default_registry_reports_no_problems_and_keeps_every_tool()
    {
        var strict = ToolRegistry.CreateDefault();
        var tolerant = ToolRegistry.CreateDefault(out var problems);

        Assert.Empty(problems);
        Assert.Equal(strict.Definitions.Select(d => d.Name), tolerant.Definitions.Select(d => d.Name));
    }

    [Theory]
    [InlineData("nanm")]
    [InlineData("NaNft")]
    [InlineData("infinityft")]
    [InlineData("-Infinitymm")]
    [InlineData("1e400mm")]
    public void Non_finite_lengths_are_not_lengths(string text)
    {
        Assert.False(RevitUnits.TryParseLength(text, out var feet));
        Assert.Equal(0, feet);
    }

    [Fact]
    public void Ordinary_lengths_still_parse()
    {
        Assert.True(RevitUnits.TryParseLength("3048mm", out var feet));
        Assert.Equal(10, feet, 6);
        Assert.True(RevitUnits.TryParseLength("12'6\"", out feet));
        Assert.Equal(12.5, feet, 6);
    }

    [Fact]
    public void Duplicate_reserved_and_invalid_tools_are_rejected()
    {
        var duplicate = Assert.Throws<ArgumentException>(() => new ToolRegistry([Spec("draw_line"), Spec("draw_line")]));
        Assert.Contains("defined twice", duplicate.Message, StringComparison.Ordinal);
        var reserved = Assert.Throws<ArgumentException>(() => new ToolRegistry([Spec(BridgeTools.AskUser)]));
        Assert.Contains("reserved", reserved.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => new ToolRegistry([Spec("Bad Name")]));

        var registry = new ToolRegistry([Spec("draw_line", ToolRisk.Write), Spec("look")]);
        Assert.Equal(new[] { "draw_line", "look" }, registry.Definitions.Select(d => d.Name));
        Assert.False(registry.TryGet("missing", out _));
    }
}

public sealed class BridgeLocatorTests
{
    [Fact]
    public void Launch_points_at_the_bridge_with_the_pid_and_panel_flag()
    {
        var file = Path.Combine(Path.GetTempPath(), "RevitCopilotTests", Guid.NewGuid().ToString("N"), BridgeLocator.ExecutableName);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, string.Empty);
        var previous = Environment.GetEnvironmentVariable(BridgeLocator.OverrideEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(BridgeLocator.OverrideEnvironmentVariable, file);
            var launch = BridgeLocator.CreateLaunch(4321);

            Assert.Equal(file, launch.Command);
            Assert.Equal(new[] { "--pid", "4321", "--panel" }, launch.Arguments);
            Assert.Equal("revit", launch.ServerName);
            Assert.True(launch.Environment.TryGetValue("DOTNET_ROOT", out var root));
            Assert.True(Directory.Exists(Path.Combine(root, "host", "fxr")));
        }
        finally
        {
            Environment.SetEnvironmentVariable(BridgeLocator.OverrideEnvironmentVariable, previous);
            Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
        }
    }

    [Fact]
    public void A_missing_bridge_is_reported_with_its_path()
    {
        var previous = Environment.GetEnvironmentVariable(BridgeLocator.OverrideEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(BridgeLocator.OverrideEnvironmentVariable, null);
            Assert.Equal(Path.Combine(BridgeLocator.PluginDirectory, "bridge", BridgeLocator.ExecutableName), BridgeLocator.ExpectedPath);

            var missing = Path.Combine(Path.GetTempPath(), "RevitCopilotTests", Guid.NewGuid().ToString("N"), BridgeLocator.ExecutableName);
            Environment.SetEnvironmentVariable(BridgeLocator.OverrideEnvironmentVariable, missing);
            Assert.False(BridgeLocator.Exists);
            var error = Assert.Throws<FileNotFoundException>(() => BridgeLocator.CreateLaunch(1));
            Assert.Contains(missing, error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable(BridgeLocator.OverrideEnvironmentVariable, previous);
        }
    }
}
