using System.Globalization;
using System.Text.Json.Nodes;
using RevitCopilot.Core.Json;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Recovery;
using RevitCopilot.Plugin.Tools.Edit;

namespace RevitCopilot.Plugin.Tools;

/// <summary>
/// Editing tools (Tools/Edit): modify_elements (move, copy, rotate, mirror, change type, flip, join, attach),
/// set_parameters, create_types, delete_elements (Destructive: the panel asks first) and undo (the copilot's own calls,
/// with Revit's Undo, see <see cref="CopilotUndo"/>). Every write is ONE undo step "AI Copilot: &lt;title&gt;", all or
/// nothing. Compile-verified only (the handlers need Revit).
/// </summary>
public sealed partial class ToolRegistry
{
    /// <summary>Name of the modify tool.</summary>
    public const string EditModifyElementsTool = RevitToolNames.ModifyElements;

    /// <summary>Name of the parameter tool.</summary>
    public const string EditSetParametersTool = RevitToolNames.SetParameters;

    /// <summary>Name of the type tool.</summary>
    public const string EditCreateTypesTool = RevitToolNames.CreateTypes;

    /// <summary>Name of the delete tool.</summary>
    public const string EditDeleteElementsTool = RevitToolNames.DeleteElements;

    /// <summary>Name of the undo tool.</summary>
    public const string EditUndoTool = RevitToolNames.Undo;

    /// <summary>Most copilot calls one undo call undoes.</summary>
    public const int EditMaxUndo = 20;

    /// <summary>The editing tools' definitions (pure; also used by tests).</summary>
    public static IReadOnlyList<ToolDefinition> EditDefinitions() =>
    [
        new()
        {
            Name = EditModifyElementsTool,
            Title = "Modify elements",
            Risk = ToolRisk.Write,
            Description =
                "Change existing elements of the chat's model as ONE undo step (all or nothing; in Watch mode each operation shows in turn). " +
                "operations run in order, each {op, ids, ...}: " +
                "move {by:\"dx,dy[,dz]\"} e.g. by \"0,4'6\\\"\" = 4'-6\" north; " +
                "copy {by, count?} = copies at by, 2*by ... (new ids returned; doors/windows only along their own wall, or together with their wall); " +
                "rotate {angle (degrees, counter-clockwise; negative = clockwise), center? \"x,y\" (default: centre of the elements)}; " +
                "mirror {axis:{from:\"x,y\", to:\"x,y\"}, copy? (default false = mirror the originals; true = keep them and add mirrored copies)}; " +
                "change_type {type: \"Basic Wall: Brick 9in\" or \"Brick 9in\" or id} (a new size? call create_types first); " +
                "flip_hand (door/window swing left<->right); flip_facing (door/window opens in<->out; walls: swaps exterior side); " +
                "join / unjoin: ids[0] with each other id (walls with floors, columns, beams); " +
                "attach_top / detach_top {target: roof, floor or ceiling id}: walls' tops follow it. " +
                "Lengths: \"12'6\" (feet-inches), \"9\\\"\" or 9 (inches), \"3.5m\". Wall heights, levels, offsets, sill heights, marks, room names: use set_parameters. " +
                "Pinned elements are refused (ask the user). Returns per-operation results, createdIds, modifiedIds (and deletedIds when change_type replaced an element).",
            InputSchema = Schema.Object(
                Schema.Req("title", Schema.String("Short title of the change for the Undo list, e.g. \"Move kitchen door 2'0\\\" east\".", minLength: 1, maxLength: 80)),
                Schema.Req("operations", Schema.Array(
                    "Operations, done in order.",
                    Schema.Object(
                        "One operation.",
                        Schema.Req("op", Schema.String("The operation.", ModifyOperations.Names)),
                        Schema.Req("ids", Schema.ElementIds("Elements to change (join/unjoin: the first is joined with each of the others; attach_top: walls).", 1, ModifyOperations.MaxIds)),
                        Schema.Opt("by", Schema.Point("move / copy: the offset dx,dy[,dz] (x east, y north, z up).")),
                        Schema.Opt("count", Schema.Integer("copy: number of copies (default 1).", 1, ModifyOperations.MaxCopies)),
                        Schema.Opt("angle", Schema.Number("rotate: degrees, counter-clockwise.", -360, 360)),
                        Schema.Opt("center", Schema.Point("rotate: centre of rotation (default: centre of the elements).")),
                        Schema.Opt("axis", Schema.Object(
                            "mirror: the mirror line in plan (the mirror plane is vertical through it).",
                            Schema.Req("from", Schema.Point("A point of the mirror line.")),
                            Schema.Req("to", Schema.Point("Another point of the mirror line.")))),
                        Schema.Opt("copy", Schema.Boolean("mirror: true = keep the originals and add mirrored copies; default false.")),
                        Schema.Opt("type", Schema.NameOrId("change_type: the new type (\"Family: Type\" or the type name).")),
                        Schema.Opt("target", Schema.ElementId("attach_top / detach_top: the roof, floor or ceiling."))),
                    1,
                    ModifyOperations.MaxOperations))),
        },
        new()
        {
            Name = EditSetParametersTool,
            Title = "Set parameters",
            Risk = ToolRisk.Write,
            Description =
                "Set parameters of elements in the chat's model (ONE undo step, all or nothing). items: [{id, parameters: {\"Name as in Revit's Properties\": value}}]; " +
                "names are case-insensitive; BuiltInParameter names work too (\"WALL_USER_HEIGHT_PARAM\"). Values follow the parameter's kind: lengths with units " +
                "(\"10'\", \"3'6\\\"\", \"9\\\"\"; a bare number = INCHES), angles in degrees, slopes (roof \"Slope\") in degrees (30) or as text in the project's slope format (\"6:12\"), areas in sq ft (or \"12 m2\"), yes/no as true/false, text, and references " +
                "by name: levels (\"Base Constraint\": \"Ground Floor\", \"Top Constraint\": \"First Floor\" or \"Unconnected\"), types (\"Type\"), phases, materials. " +
                "Examples: wall {\"Unconnected Height\": \"10'\", \"Base Offset\": \"0\", \"Location Line\": \"Core Centerline\"}; window {\"Sill Height\": \"3'\"}; " +
                "room {\"Name\": \"Kitchen\", \"Number\": \"G-03\"}; door {\"Mark\": \"D1\", \"Comments\": \"teak\"}. Read-only (computed) parameters fail. " +
                "A TYPE parameter (a door's Width, a wall's thickness) belongs to the type: set it on the type's id (changes EVERY element of that type), or " +
                "make a new type with create_types and change_type to it. Returns the new values as Revit shows them.",
            InputSchema = Schema.Object(
                Schema.Req("title", Schema.String("Short title for the Undo list, e.g. \"Wall heights 10'\".", minLength: 1, maxLength: 80)),
                Schema.Req("items", Schema.Array(
                    "Elements and the parameters to set on each.",
                    Schema.Object(
                        "One element.",
                        Schema.Req("id", Schema.ElementId("The element (or a type, to change a type parameter).")),
                        Schema.Req("parameters", new JsonObject
                        {
                            ["type"] = "object",
                            ["description"] = "Parameter name -> value, e.g. {\"Unconnected Height\": \"10'\", \"Comments\": \"by AI\"}.",
                            ["additionalProperties"] = new JsonObject
                            {
                                ["type"] = new JsonArray("string", "number", "boolean"),
                                ["description"] = "The value: length text, number, true/false or text (names for levels, types, phases, materials).",
                            },
                        })),
                    1,
                    ParameterSetter.MaxItems))),
        },
        new()
        {
            Name = EditCreateTypesTool,
            Title = "Create types",
            Risk = ToolRisk.Write,
            Description =
                "Create new types by duplicating an existing one with your sizes, so elements can use them (create_elements type, modify_elements change_type). " +
                "items: [{category, name, from?, thickness?, width?, height?, depth?, material?}]. walls / floors / roofs / ceilings: thickness (ONE core layer) and " +
                "material (by name; created when missing), e.g. {category:\"walls\", name:\"Brick 9in\", thickness:\"9\\\"\", material:\"Brick, Common\"}, " +
                "{category:\"walls\", name:\"Brick 4.5in\", thickness:\"4 1/2\\\"\"}, {category:\"floors\", name:\"RCC Slab 5in\", thickness:\"5\\\"\"}. doors / windows: " +
                "width and height, e.g. {category:\"doors\", name:\"Door 3'0\\\" x 7'0\\\"\", width:\"3'\", height:\"7'\"}, {category:\"windows\", name:\"Window 4'0\\\" x 4'0\\\"\", " +
                "width:\"4'\", height:\"4'\"}. columns: width and depth (9\" x 12\"). from = the type to copy (name or id; default a Generic or common one; doors/windows " +
                "copy a loaded family, so load_family first if none is loaded). A type that already has the name is reused unchanged and reported. Returns the type ids.",
            InputSchema = Schema.Object(
                Schema.Opt("title", Schema.String("Short title for the Undo list (default \"Create types\").", minLength: 1, maxLength: 80)),
                Schema.Req("items", Schema.Array(
                    "Types to create.",
                    Schema.Object(
                        "One type.",
                        Schema.Req("category", Schema.String("The category.", TypeCreator.Categories)),
                        Schema.Req("name", Schema.String("The new type's name, e.g. \"Brick 9in\" (no \\ : { } [ ] | ; < > ? ` ~).", minLength: 1, maxLength: 120)),
                        Schema.Opt("from", Schema.NameOrId("The existing type to copy (default: a Generic or common one of the category).")),
                        Schema.Opt("thickness", Schema.Length("walls / floors / roofs / ceilings: total thickness (one core layer).")),
                        Schema.Opt("width", Schema.Length("doors / windows / columns: width.")),
                        Schema.Opt("height", Schema.Length("doors / windows: height.")),
                        Schema.Opt("depth", Schema.Length("columns: depth of the section.")),
                        Schema.Opt("material", Schema.String("walls / floors / roofs / ceilings: material name of the layer, e.g. \"Brick, Common\" or \"Concrete, Cast-in-Place\".", minLength: 1, maxLength: 120))),
                    1,
                    TypeCreator.MaxItems))),
        },
        new()
        {
            Name = EditDeleteElementsTool,
            Title = "Delete elements",
            Risk = ToolRisk.Destructive,
            Description =
                "Delete elements from the chat's model (the user approves first; ONE undo step). ids from list_elements, get_selection or earlier results. " +
                "Revit also deletes what depends on them (a wall's doors and windows, their tags, dimensions to them): the result lists everything deleted, by " +
                "category. Ids that no longer exist are skipped and reported. Pinned elements are skipped unless includePinned is true (only after the user said so). " +
                "To remove the copilot's own last call, undo is usually better.",
            InputSchema = Schema.Object(
                Schema.Req("ids", Schema.ElementIds("Elements to delete.", 1, Deleter.MaxIds)),
                Schema.Opt("includePinned", Schema.Boolean("true = also delete pinned elements (only when the user confirmed); default false.")),
                Schema.Opt("title", Schema.String("Short title for the Undo list (default \"Delete N elements\").", minLength: 1, maxLength: 80))),
        },
        new()
        {
            Name = EditUndoTool,
            Title = "Undo the copilot's last calls",
            Risk = ToolRisk.Write,
            Description =
                "Undo the copilot's own last call(s) in the chat's model with Revit's Undo (each copilot call that changed the model is one undo step). " +
                "count = how many of the copilot's calls, newest first (default 1). It refuses when the newest step on Revit's Undo list is the USER's own " +
                "change (undoing it would remove the user's work): then fix things with modify_elements / set_parameters, or remove them with delete_elements. " +
                "Works on the model shown in Revit (the chat's model must be the active one) and only for changes made in this Revit session. " +
                "Returns the calls undone (titles) and the element ids removed or brought back.",
            InputSchema = Schema.Object(
                Schema.Opt("count", Schema.Integer("How many of the copilot's calls to undo, newest first (default 1).", 1, EditMaxUndo))),
        },
    ];

    static partial void AddEditTools(List<ToolSpec> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        foreach (var definition in EditDefinitions())
        {
            tools.Add(new ToolSpec(definition, definition.Name switch
            {
                EditModifyElementsTool => EditModifyElementsAsync,
                EditSetParametersTool => EditSetParametersAsync,
                EditCreateTypesTool => EditCreateTypesAsync,
                EditDeleteElementsTool => EditDeleteElementsAsync,
                _ => EditUndoAsync,
            }));
        }
    }

    private static async Task<ToolResult> EditModifyElementsAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var title = EditSupport.Title(arguments, "Modify elements");
        var operations = arguments["operations"] as JsonArray ?? throw new ToolException("operations: give at least one operation {op, ids, ...}.");
        var (outcome, warnings) = await EditSupport.WriteAsync(
            context,
            title,
            scope => (ModifyOperations.Run(scope, operations), scope.Warnings),
            cancellationToken).ConfigureAwait(false);
        var ops = outcome.Operations.Select(o => CopilotJson.TryGetString(o?["op"]) ?? "?").ToList();
        var message = string.Create(
            CultureInfo.InvariantCulture,
            $"{title}: {ops.Count} operation(s) done ({string.Join(", ", ops)}); {outcome.Created.Distinct().Count()} element(s) created, {outcome.Modified.Distinct().Count()} changed. One undo step.");
        return ToolResult.Ok(message, new JsonObject { ["operations"] = outcome.Operations }) with
        {
            CreatedIds = [.. outcome.Created.Distinct()],
            ModifiedIds = [.. outcome.Modified.Distinct()],
            DeletedIds = [.. outcome.Deleted.Distinct()],
            Warnings = [.. warnings, .. outcome.Notes],
        };
    }

    private static async Task<ToolResult> EditSetParametersAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var title = EditSupport.Title(arguments, "Set parameters");
        var items = arguments["items"] as JsonArray ?? throw new ToolException("items: give at least one {id, parameters}.");
        var (outcome, warnings) = await EditSupport.WriteAsync(
            context,
            title,
            scope => (ParameterSetter.Run(scope, items), scope.Warnings),
            cancellationToken).ConfigureAwait(false);
        var count = outcome.Items.Sum(i => (i?["set"] as JsonObject)?.Count ?? 0);
        var message = string.Create(CultureInfo.InvariantCulture, $"{title}: set {count} parameter value(s) on {outcome.Modified.Distinct().Count()} element(s). One undo step.");
        return ToolResult.Ok(message, new JsonObject { ["items"] = outcome.Items }) with
        {
            ModifiedIds = [.. outcome.Modified.Distinct()],
            Warnings = [.. warnings],
        };
    }

    private static async Task<ToolResult> EditCreateTypesAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var items = arguments["items"] as JsonArray ?? throw new ToolException("items: give at least one {category, name, ...}.");
        var names = items.Select(i => CopilotJson.TryGetString(i?["name"])).OfType<string>().ToList();
        var title = EditSupport.Title(arguments, "Create types: " + string.Join(", ", names.Take(3)) + (names.Count > 3 ? " ..." : string.Empty));
        var (outcome, warnings) = await EditSupport.WriteAsync(
            context,
            title,
            scope => (TypeCreator.Run(scope, items), scope.Warnings),
            cancellationToken).ConfigureAwait(false);
        var summaries = outcome.Items.OfType<JsonObject>()
            .Select(i => $"'{CopilotJson.TryGetString(i["label"])}' (id {CopilotJson.TryGetString(i["id"])}{(i["created"]?.GetValue<bool>() == true ? string.Empty : ", existing")})");
        var message = $"Types ready: {string.Join(", ", summaries)}.";
        return ToolResult.Ok(message, new JsonObject { ["types"] = outcome.Items }) with
        {
            CreatedIds = [.. outcome.Created],
            Warnings = [.. warnings, .. outcome.Notes],
        };
    }

    private static async Task<ToolResult> EditDeleteElementsAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var ids = arguments["ids"] as JsonArray ?? throw new ToolException("ids: give the ids to delete.");
        var title = EditSupport.Title(arguments, string.Create(CultureInfo.InvariantCulture, $"Delete {ids.Count} element(s)"));
        var includePinned = CopilotJson.TryGetBool(arguments["includePinned"], out var pinnedFlag) && pinnedFlag;
        var (outcome, warnings) = await EditSupport.WriteAsync(
            context,
            title,
            scope => (Deleter.Run(scope, ids, includePinned), scope.Warnings),
            cancellationToken).ConfigureAwait(false);
        return ToolResult.Ok(outcome.Message + " One undo step (undo brings it back).", outcome.Data) with
        {
            DeletedIds = [.. outcome.Deleted],
            Warnings = [.. warnings, .. outcome.Notes],
        };
    }

    private static async Task<ToolResult> EditUndoAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var count = 1;
        if (CopilotJson.TryGetDouble(arguments["count"], out var requested))
        {
            count = (int)Math.Clamp(Math.Round(requested), 1, EditMaxUndo);
        }

        var target = await CopilotUndo.TargetAsync(context, cancellationToken).ConfigureAwait(false);
        var outcome = await CopilotUndo.UndoAsync(context, target, count, null, cancellationToken).ConfigureAwait(false);
        var remaining = UndoHistory.Snapshot(target.DrawingId).CopilotStepsOnTop;
        var undone = new JsonArray();
        foreach (var step in outcome.Steps)
        {
            undone.Add(new JsonObject
            {
                ["title"] = step.Step.Title,
                ["madeAt"] = step.Step.Utc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                ["elementsRemoved"] = step.Change.Deleted.Count,
                ["elementsBack"] = step.Change.Added.Count,
                ["elementsChanged"] = step.Change.Modified.Count,
            });
        }

        var data = new JsonObject
        {
            ["model"] = target.Title,
            ["undone"] = undone,
            ["copilotCallsStillUndoable"] = remaining,
        };
        if (outcome.BlockedBy is { } blocker)
        {
            data["newestStepIsTheUsers"] = blocker.Title;
        }

        if (outcome.Steps.Count == 0)
        {
            var advice = outcome.BlockedBy is not null
                ? " Nothing was undone. To change what the copilot made, use modify_elements / set_parameters, or delete_elements to remove it (ids from earlier results or list_elements)."
                : " Nothing was undone.";
            var errors = new List<string> { (outcome.StoppedBecause ?? "Nothing could be undone.") + advice };
            errors.AddRange(outcome.Notes);
            return ToolResult.Fail(errors[0], errors) with { Data = data };
        }

        var message = string.Create(
            CultureInfo.InvariantCulture,
            $"Undid the copilot's last {outcome.Steps.Count} call(s) in {target.Title}: {string.Join(", ", outcome.Steps.Select(s => "'" + s.Step.Title + "'"))}.");
        if (outcome.Steps.Count < count && outcome.StoppedBecause is { } reason)
        {
            message += $" Stopped before {count}: {reason}";
        }

        message += " The user can bring them back with Revit's Redo (Ctrl+Y) until something new is changed.";
        return ToolResult.Ok(message, data) with
        {
            DeletedIds = [.. outcome.Steps.SelectMany(s => s.Change.Deleted).Distinct()],
            CreatedIds = [.. outcome.Steps.SelectMany(s => s.Change.Added).Distinct()],
            ModifiedIds = [.. outcome.Steps.SelectMany(s => s.Change.Modified).Distinct()],
            Warnings = [.. outcome.Notes],
        };
    }
}
