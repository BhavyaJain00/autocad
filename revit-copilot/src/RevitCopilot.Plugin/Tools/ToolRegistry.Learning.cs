using RevitCopilot.Core.Learning;
using RevitCopilot.Plugin.Tools.Accuracy;

namespace RevitCopilot.Plugin.Tools;

/// <summary>
/// Learning tools of the add-in: learn_style_from_model (reads the user's own model and merges its habits into
/// style.md; the model is not changed). The other learning tools (remember_rule, save_recipe, save_lesson,
/// recall_knowledge, forget, recordings) only touch the knowledge files, so the MCP bridge implements them.
/// Compile-verified only (the handler needs Revit).
/// </summary>
public sealed partial class ToolRegistry
{
    static partial void AddLearningTools(List<ToolSpec> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        tools.Add(new ToolSpec(KnowledgeTools.LearnStyleFromModelDefinition(), StyleFromModel.LearnAsync));
    }
}
