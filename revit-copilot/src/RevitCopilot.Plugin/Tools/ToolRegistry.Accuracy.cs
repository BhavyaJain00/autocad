using RevitCopilot.Plugin.Tools.Accuracy;

namespace RevitCopilot.Plugin.Tools;

/// <summary>
/// Accuracy tools (Tools/Accuracy): validate_plan (Core's pure checks of a plan in numbers; the accepted plan is saved
/// per model), check_model (one level of the model against that plan) and setup_project (units, levels and plans, wall,
/// floor, door and window types, project information as one undo step). Compile-verified only (the handlers need Revit).
/// </summary>
public sealed partial class ToolRegistry
{
    static partial void AddAccuracyTools(List<ToolSpec> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        tools.Add(new ToolSpec(AccuracyDefinitions.ValidatePlan(), AccuracyHandlers.ValidatePlanAsync));
        tools.Add(new ToolSpec(AccuracyDefinitions.CheckModelDefinition(), AccuracyHandlers.CheckModelAsync));
        tools.Add(new ToolSpec(AccuracyDefinitions.SetupProjectDefinition(), ProjectSetup.RunAsync));
    }
}
