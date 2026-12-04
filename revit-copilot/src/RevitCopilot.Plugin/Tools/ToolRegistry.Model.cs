using RevitCopilot.Plugin.Tools.Model;

namespace RevitCopilot.Plugin.Tools;

/// <summary>
/// Model tools: create_elements (levels, grids, walls, floors, ceilings, roofs, doors, windows, openings, rooms,
/// room separators, columns, beams, stairs, components, model / detail lines, text) as one undo step. The Revit work
/// lives in Tools/Model (<see cref="CreateElementsTool"/> and its builders).
/// </summary>
public sealed partial class ToolRegistry
{
    static partial void AddModelTools(List<ToolSpec> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        tools.Add(new ToolSpec(CreateElementsTool.Definition(), CreateElementsTool.RunAsync));
    }
}
