using System.Text.Json.Nodes;
using RevitCopilot.Core.Interaction;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.Plugin.Tools;

/// <summary>
/// One Revit tool: its definition (name, title, LLM description, risk, strict input schema) and its handler.
/// The handler receives schema-validated arguments, runs on a thread-pool thread (use <see cref="ToolContext"/> to reach
/// Revit's API context), returns a <see cref="ToolResult"/> (failures as results; throw <see cref="ToolException"/> for
/// problems the AI can fix) and honours the cancellation token (Stop in the panel, or the bridge abandoning the call).
/// </summary>
/// <param name="Definition">What the LLM sees.</param>
/// <param name="Handler">The implementation.</param>
public sealed record ToolSpec(
    ToolDefinition Definition,
    Func<ToolContext, JsonObject, CancellationToken, Task<ToolResult>> Handler);

/// <summary>
/// All Revit tools of the add-in, exposed over the pipe (tools.list / tools.call) and through the MCP bridge.
/// The tools are contributed by partial methods in the other ToolRegistry.*.cs files (one file per family, so they can
/// be written independently; an unimplemented family adds nothing):
/// <list type="bullet">
/// <item>ToolRegistry.Model.cs: create_elements (walls, floors, roofs, doors, windows, rooms, stairs, levels ...).</item>
/// <item>ToolRegistry.Edit.cs: modify_elements, set_parameters, create_types, delete_elements, undo.</item>
/// <item>ToolRegistry.Inspect.cs: get_model_info, list_elements, get_element, list_types, list_views, capture_view ...</item>
/// <item>ToolRegistry.Views.cs: views, dimensions and tags, sheets, schedules, PDF / image export, the drawing set.</item>
/// <item>ToolRegistry.Accuracy.cs: validate_plan, check_model, setup_project (units, levels, types).</item>
/// <item>ToolRegistry.Learning.cs: learn_style_from_model (the other learning tools are answered by the MCP bridge).</item>
/// <item>ToolRegistry.Interaction.cs: pick_point, get_selection, select_elements.</item>
/// <item>ToolRegistry.Recovery.cs: create_checkpoint, list_checkpoints, restore_checkpoint, get_resume_info.</item>
/// <item>ToolRegistry.Services.cs: families, electrical / plumbing first drafts, presentation views.</item>
/// </list>
/// Names must be unique, valid (<see cref="ToolDefinition.IsValidName"/>) and must not use the bridge's reserved names
/// (ask_user, update_plan, revit_status); definitions must pass <see cref="ToolDefinition.Lint"/>.
/// </summary>
public sealed partial class ToolRegistry
{
    private readonly Dictionary<string, ToolSpec> _byName;

    /// <summary>Creates a registry from explicit specs (tests); validates them.</summary>
    /// <exception cref="ArgumentException">Invalid, duplicate or reserved tool definitions.</exception>
    public ToolRegistry(IEnumerable<ToolSpec> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        Tools = [.. tools];
        var problems = new List<string>();
        _byName = new Dictionary<string, ToolSpec>(StringComparer.Ordinal);
        foreach (var spec in Tools)
        {
            problems.AddRange(spec.Definition.Lint());
            if (BridgeTools.ReservedNames.Contains(spec.Definition.Name))
            {
                problems.Add($"Tool name '{spec.Definition.Name}' is reserved for the MCP bridge.");
            }

            if (!_byName.TryAdd(spec.Definition.Name, spec))
            {
                problems.Add($"Tool '{spec.Definition.Name}' is defined twice.");
            }
        }

        if (problems.Count > 0)
        {
            throw new ArgumentException("Invalid tool registry: " + string.Join(" ", problems), nameof(tools));
        }

        Definitions = [.. Tools.Select(t => t.Definition)];
    }

    /// <summary>All tools in registration order.</summary>
    public IReadOnlyList<ToolSpec> Tools { get; }

    /// <summary>All tool definitions in registration order (the tools.list answer).</summary>
    public IReadOnlyList<ToolDefinition> Definitions { get; }

    /// <summary>Number of tools.</summary>
    public int Count => Tools.Count;

    /// <summary>The add-in's registry: every tool family in a fixed order.</summary>
    /// <exception cref="ArgumentException">Invalid, duplicate or reserved tool definitions.</exception>
    public static ToolRegistry CreateDefault() => new(DefaultSpecs());

    /// <summary>
    /// The add-in's registry for start-up: a tool that fails <see cref="ToolDefinition.Lint"/>, uses a reserved name or
    /// repeats a name is left out (listed in <paramref name="problems"/>) instead of failing the whole registry; a tool
    /// family that throws while it registers is left out too.
    /// </summary>
    public static ToolRegistry CreateDefault(out IReadOnlyList<string> problems)
    {
        var found = new List<string>();
        var specs = new List<ToolSpec>();
        foreach (var (family, add) in Families())
        {
            var part = new List<ToolSpec>();
            try
            {
                add(part);
                specs.AddRange(part);
            }
            catch (Exception ex)
            {
                found.Add($"The {family} tools could not be registered: {ex.Message}");
            }
        }

        var kept = new List<ToolSpec>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var spec in specs)
        {
            var name = spec.Definition.Name;
            var lint = spec.Definition.Lint().ToList();
            if (BridgeTools.ReservedNames.Contains(name))
            {
                lint.Add($"Tool name '{name}' is reserved for the MCP bridge.");
            }

            if (names.Contains(name))
            {
                lint.Add($"Tool '{name}' is defined twice.");
            }

            if (lint.Count > 0)
            {
                found.Add($"Tool '{name}' left out: {string.Join(" ", lint)}");
                continue;
            }

            names.Add(name);
            kept.Add(spec);
        }

        problems = found;
        return new ToolRegistry(kept);
    }

    private static List<ToolSpec> DefaultSpecs()
    {
        var tools = new List<ToolSpec>();
        foreach (var (_, add) in Families())
        {
            add(tools);
        }

        return tools;
    }

    private static IEnumerable<(string Family, Action<List<ToolSpec>> Add)> Families() =>
    [
        // Lambdas, not method groups: a family without an implementation (partial method) cannot become a delegate.
        ("inspection", t => AddInspectTools(t)),
        ("model", t => AddModelTools(t)),
        ("editing", t => AddEditTools(t)),
        ("view", t => AddViewTools(t)),
        ("accuracy", t => AddAccuracyTools(t)),
        ("learning", t => AddLearningTools(t)),
        ("interaction", t => AddInteractionTools(t)),
        ("recovery", t => AddRecoveryTools(t)),
        ("services", t => AddServicesTools(t)),
    ];

    /// <summary>Looks a tool up by name.</summary>
    public bool TryGet(string name, out ToolSpec spec)
    {
        if (name is not null && _byName.TryGetValue(name, out var found))
        {
            spec = found;
            return true;
        }

        spec = null!;
        return false;
    }

    /// <summary>Model tools (ToolRegistry.Model.cs).</summary>
    static partial void AddModelTools(List<ToolSpec> tools);

    /// <summary>Editing tools: modify, parameters, types, delete, undo (ToolRegistry.Edit.cs).</summary>
    static partial void AddEditTools(List<ToolSpec> tools);

    /// <summary>Inspection tools (ToolRegistry.Inspect.cs).</summary>
    static partial void AddInspectTools(List<ToolSpec> tools);

    /// <summary>Views, annotation, sheets and export (ToolRegistry.Views.cs).</summary>
    static partial void AddViewTools(List<ToolSpec> tools);

    /// <summary>Accuracy tools (ToolRegistry.Accuracy.cs).</summary>
    static partial void AddAccuracyTools(List<ToolSpec> tools);

    /// <summary>Learning tools (ToolRegistry.Learning.cs).</summary>
    static partial void AddLearningTools(List<ToolSpec> tools);

    /// <summary>Interaction tools (ToolRegistry.Interaction.cs).</summary>
    static partial void AddInteractionTools(List<ToolSpec> tools);

    /// <summary>Checkpoints and crash recovery (ToolRegistry.Recovery.cs).</summary>
    static partial void AddRecoveryTools(List<ToolSpec> tools);

    /// <summary>Services and presentation (ToolRegistry.Services.cs).</summary>
    static partial void AddServicesTools(List<ToolSpec> tools);
}
