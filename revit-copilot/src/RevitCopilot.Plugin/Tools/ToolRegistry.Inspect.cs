using System.Globalization;
using System.Text.Json.Nodes;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;
using RevitCopilot.Plugin.Tools.Inspect;

namespace RevitCopilot.Plugin.Tools;

/// <summary>
/// Inspection tools, all read-only (Risk Read, no transaction): get_model_info, list_elements, get_element, list_types,
/// list_views and capture_view. The work is done by <see cref="InspectQueries"/>, <see cref="ElementSummary"/>,
/// <see cref="ParameterReader"/>, <see cref="InspectLookup"/> and <see cref="ViewCapture"/> (Tools/Inspect).
/// Compile-verified only: nothing here has run inside Revit yet.
/// </summary>
public sealed partial class ToolRegistry
{
    /// <summary>The inspection tools' definitions (pure; also used by tests).</summary>
    public static IReadOnlyList<ToolDefinition> InspectDefinitions() =>
    [
        new()
        {
            Name = "get_model_info",
            Title = "Model info",
            Risk = ToolRisk.Read,
            Description =
                "Read the state of the chat's Revit model. Call it before you start and to re-sync after the user worked. Returns: " +
                "product; model {id, title, path, saved, modified, readOnly, familyDocument, active}; units (project length / area " +
                "units and how 12'-6 1/2\" displays); projectInfo {name, number, address, client ...}; levels sorted by elevation " +
                "[{id, name, elevation, hasPlanView, planView, toNextLevel = floor-to-floor height}]; activeView {id, name, kind, " +
                "level, scale}; phases; counts (walls, doors, windows, floors, roofs, ceilings, rooms, stairs, railings, columns, beams, " +
                "furniture, casework, plumbing / lighting / electrical fixtures, generic models, grids, text notes, dimensions, views, " +
                "sheets, roomsNotPlacedOrNotEnclosed); extents of the walls (overall width x depth of the house); otherOpenModels; " +
                "revision (increases on every change, also the user's own). Lengths are {ft, ftIn, mm}; points {x, y, z?, ftIn} " +
                "in feet (project internal coordinates).",
            InputSchema = Schema.Object(),
        },
        new()
        {
            Name = "list_elements",
            Title = "List elements",
            Risk = ToolRisk.Read,
            Description =
                "List the model's elements with their geometry, filtered and paged. All filters are optional and combine: " +
                "category (walls, doors, windows, floors, roofs, ceilings, rooms, stairs, railings, columns, beams, furniture, casework, " +
                "plumbing_fixtures, lighting_fixtures, electrical_fixtures, generic_models, levels, grids, text_notes, dimensions, " +
                "lines, room_separation_lines, views, sheets, or a Revit name like \"OST_Walls\"; default: all building elements), " +
                "level (elements on that level), view (\"active\", \"Floor Plan: Level 1\" or an id: what is visible in that view), " +
                "type_name (part of \"Family: Type\", e.g. \"9\\\"\" or \"Brick\"), name_contains (name, room name or number, text, mark), " +
                "within {min, max} (elements whose bounding box touches that box, e.g. {\"min\": \"0,0\", \"max\": \"20',15'\"}). " +
                "Returns {total, byCategory, elements, nextOffset}. Element summaries: walls {start, end, length, thickness, height, " +
                "baseLevel, topLevel, locationLine, type}; doors / windows {host (wall id), point, alongWall (centre from the wall's " +
                "start), width, height, sill, head, handFlipped, facingFlipped, fromRoom, toRoom}; rooms {name, number, level, area " +
                "{sqft, sqm}, perimeter, point, bbox, enclosed}; floors / roofs / ceilings {type, thickness, offset, area, bbox}; stairs " +
                "{risers, riserHeight, treadDepth, runWidth, baseLevel, topLevel}; other families {type \"Family: Type\", point, " +
                "rotation, level, host}; text {text, position}. Call get_element for every parameter of one element.",
            InputSchema = Schema.Object(
                Schema.Opt("category", Schema.String("Category: friendly name (\"walls\", \"doors\", \"rooms\" ...), \"OST_...\" or Revit's category name.", minLength: 1, maxLength: 80)),
                Schema.Opt("level", Schema.NameOrId("Only elements on this level, e.g. \"Level 1\" or \"First Floor\".")),
                Schema.Opt("view", Schema.NameOrId("Only elements visible in this view: \"active\", \"Floor Plan: Level 1\", a sheet number or an id.")),
                Schema.Opt("type_name", Schema.String("Part of the type label \"Family: Type\" (case-insensitive), e.g. \"9\\\"\" or \"Single-Flush\".", minLength: 1, maxLength: 120)),
                Schema.Opt("name_contains", Schema.String("Part of the element / room name or number, text note text or mark (case-insensitive), e.g. \"Bedroom\".", minLength: 1, maxLength: 120)),
                Schema.Opt("within", Schema.Object(
                    "A box in plan: elements whose bounding box touches it. Give z only to limit heights.",
                    Schema.Req("min", Schema.Point("One corner.")),
                    Schema.Req("max", Schema.Point("The opposite corner.")))),
                Schema.Opt("offset", Schema.Integer("Skip this many matches (paging; use nextOffset).", 0, 1_000_000)),
                Schema.Opt("limit", Schema.Integer($"Most elements returned (default {InspectQueries.DefaultLimit}).", 1, InspectQueries.MaxLimit))),
        },
        new()
        {
            Name = "get_element",
            Title = "Element details",
            Risk = ToolRisk.Read,
            Description =
                "Everything about one element by id: the list_elements summary (with bounding box; rooms also their boundary corners " +
                "as \"x,y\" points), all instance parameters in Properties-palette order [{name, value as Revit shows it, raw (internal " +
                "units: feet, sq ft, radians; element ids as text), ftIn for lengths, storage, readOnly, group}], hosted doors / " +
                "windows / openings of a wall or floor (with alongWall), and with include_type the type's parameters and key sizes. " +
                "Use the parameter names with set_parameters.",
            InputSchema = Schema.Object(
                Schema.Req("id", Schema.ElementId("The element.")),
                Schema.Opt("include_type", Schema.Boolean("Also the type's parameters and sizes (default false)."))),
        },
        new()
        {
            Name = "list_types",
            Title = "List types",
            Risk = ToolRisk.Read,
            Description =
                "The types of a category, to choose what to place or check sizes: walls {width, kind, function, layers [{function, " +
                "width, material}]}, doors / windows {width, height, e.g. 3'-0\" x 7'-0\"}, floors / roofs / ceilings {thickness, " +
                "layers}, stairs {maxRiserHeight, minTreadDepth, minRunWidth}, or any other family category. Every type has {id, " +
                "label \"Family: Type\" (use it as the type name), used = instances in the model}; loadedFamilies lists the families " +
                "of the category. When the size you need is missing (e.g. a 9\" wall or a 2'-6\" x 7'-0\" door), create it with " +
                "create_types or load a family with load_family.",
            InputSchema = Schema.Object(
                Schema.Req("category", Schema.String("Category: \"walls\", \"doors\", \"windows\", \"floors\", \"roofs\", \"ceilings\", \"stairs\", \"furniture\", \"plumbing_fixtures\" ... or \"OST_...\".", minLength: 1, maxLength: 80)),
                Schema.Opt("name_contains", Schema.String("Only types whose \"Family: Type\" label contains this (case-insensitive).", minLength: 1, maxLength: 120))),
        },
        new()
        {
            Name = "list_views",
            Title = "List views and sheets",
            Risk = ToolRisk.Read,
            Description =
                "The model's views and sheets: views [{id, name, kind (floor_plan, ceiling_plan, structural_plan, area_plan, " +
                "elevation, section, detail, 3d, drafting, legend, schedule ...), level, scale \"1:100\", viewTemplate, onSheet " +
                "(sheet number or null)}] and sheets [{id, number, name, placed: the views and schedules on it}]. View templates " +
                "are left out unless include_templates. Filter with kind and name_contains; views are paged (offset, limit, nextOffset).",
            InputSchema = Schema.Object(
                Schema.Opt("kind", Schema.String("Which views (default all; \"sheet\" = only sheets).", ["all", "floor_plan", "ceiling_plan", "structural_plan", "area_plan", "elevation", "section", "detail", "3d", "drafting", "legend", "schedule", "sheet", "walkthrough", "rendering"])),
                Schema.Opt("include_templates", Schema.Boolean("Also list view templates (default false).")),
                Schema.Opt("name_contains", Schema.String("Only views / sheets whose name (or sheet number) contains this.", minLength: 1, maxLength: 120)),
                Schema.Opt("offset", Schema.Integer("Skip this many views (paging).", 0, 1_000_000)),
                Schema.Opt("limit", Schema.Integer($"Most views returned (default {InspectQueries.MaxLimit}).", 1, InspectQueries.MaxLimit))),
        },
        new()
        {
            Name = "capture_view",
            Title = "Picture of a view",
            Risk = ToolRisk.Read,
            Description =
                "A PNG picture of a view or sheet, returned as an image you can look at: check what was built, the layout, overlaps, " +
                "tags and dimensions, or show the user. view = \"active\" (default), a view name (\"Level 1\", \"Floor Plan: Level 1\", " +
                "\"South\", \"{3D}\"), a sheet number (\"A101\") or an id; the view need not be open. width_px = pixels of the longer " +
                "side (400-2000, default 1200; more for detail, less for an overview). Returns the image plus the view facts {name, " +
                "kind, scale, level, detailLevel, crop}: plans crop {min, max, width, depth} in model coordinates; elevations and " +
                "sections crop {left, right (bottom corners, model coordinates), width, height (as seen in the view), viewDepth, " +
                "bottom, top}. Schedules cannot be pictured.",
            InputSchema = Schema.Object(
                Schema.Opt("view", Schema.NameOrId("The view or sheet (default \"active\").")),
                Schema.Opt("width_px", Schema.Integer($"Pixels of the longer side (default {ViewCapture.DefaultSize}).", ViewCapture.MinSize, ViewCapture.MaxSize))),
        },
    ];

    static partial void AddInspectTools(List<ToolSpec> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        foreach (var definition in InspectDefinitions())
        {
            tools.Add(new ToolSpec(definition, definition.Name switch
            {
                "get_model_info" => InspectModelInfoAsync,
                "list_elements" => InspectListElementsAsync,
                "get_element" => InspectGetElementAsync,
                "list_types" => InspectListTypesAsync,
                "list_views" => InspectListViewsAsync,
                _ => InspectCaptureViewAsync,
            }));
        }
    }

    // Reads the chat's model in the API context. The chat's drawing id is taken here, on the calling thread, because
    // dispatcher items do not carry the caller's async-local values (see InspectLookup.ChatDocument).
    private static Task<T> InspectReadAsync<T>(
        ToolContext context,
        Func<Autodesk.Revit.UI.UIApplication, Autodesk.Revit.DB.Document, T> read,
        CancellationToken cancellationToken)
    {
        var drawingId = RevitDispatcher.ExpectedDrawingId;
        return context.InvokeAsync(app => read(app, InspectLookup.ChatDocument(app, drawingId)), cancellationToken);
    }

    private static async Task<ToolResult> InspectModelInfoAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var data = await InspectReadAsync(context, (app, document) => InspectQueries.ModelInfo(app, document), cancellationToken).ConfigureAwait(false);
        data["revision"] = context.Revision;
        var title = data["model"]?["title"]?.GetValue<string>() ?? "model";
        var counts = data["counts"] as JsonObject;
        int Count(string name) => counts?[name] is JsonValue value && value.TryGetValue<int>(out var n) ? n : 0;
        var levels = (data["levels"] as JsonArray)?.Count ?? 0;
        var units = data["units"]?["length"]?.GetValue<string>() ?? "?";
        return ToolResult.Ok(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{title}: {levels} level(s), {Count("walls")} walls, {Count("doors")} doors, {Count("windows")} windows, {Count("rooms")} rooms, {Count("floors")} floors; length units {units}."),
            data);
    }

    private static async Task<ToolResult> InspectListElementsAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var args = new ToolArguments(arguments);
        var data = await InspectReadAsync(context, (app, document) => InspectQueries.ListElements(app, document, args), cancellationToken).ConfigureAwait(false);
        var total = data["total"]?.GetValue<int>() ?? 0;
        var returned = data["returned"]?.GetValue<int>() ?? 0;
        var offset = data["offset"]?.GetValue<int>() ?? 0;
        var message = total == 0
            ? "No elements match."
            : string.Create(CultureInfo.InvariantCulture, $"{returned} of {total} matching elements (from {offset + 1}).");
        if (data["nextOffset"] is JsonValue next)
        {
            message += string.Create(CultureInfo.InvariantCulture, $" More: call again with offset {next.GetValue<int>()}.");
        }

        return ToolResult.Ok(message, data);
    }

    private static async Task<ToolResult> InspectGetElementAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var includeType = arguments["include_type"] is JsonValue include && include.TryGetValue<bool>(out var flag) && flag;
        var data = await InspectReadAsync(context, (_, document) => InspectQueries.GetElement(document, arguments["id"], includeType), cancellationToken).ConfigureAwait(false);
        var line = ElementSummary.OneLine(data, withLocation: true);
        var category = data["category"]?.GetValue<string>() ?? "Element";
        var id = data["id"]?.GetValue<string>() ?? "?";
        var parameters = (data["parameters"] as JsonArray)?.Count ?? 0;
        return ToolResult.Ok(
            string.Create(CultureInfo.InvariantCulture, $"{category} {id}{(line.Length > 0 ? ": " + line : string.Empty)} ({parameters} parameters)."),
            data);
    }

    private static async Task<ToolResult> InspectListTypesAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var args = new ToolArguments(arguments);
        var category = args.GetStringOrNull("category") ?? string.Empty;
        var nameContains = args.GetStringOrNull("name_contains");
        var data = await InspectReadAsync(context, (_, document) => InspectQueries.ListTypes(document, category, nameContains), cancellationToken).ConfigureAwait(false);
        var total = data["total"]?.GetValue<int>() ?? 0;
        var families = (data["loadedFamilies"] as JsonArray)?.Count ?? 0;
        var what = data["category"]?.GetValue<string>() ?? category;
        var message = total == 0
            ? $"No {what} types{(nameContains is null ? string.Empty : $" matching '{nameContains}'")} in this model. Create one with create_types, or load a family with load_family."
            : string.Create(CultureInfo.InvariantCulture, $"{total} {what} type(s){(families > 0 ? $" from {families} loaded famil{(families == 1 ? "y" : "ies")}" : string.Empty)}.");
        return ToolResult.Ok(message, data);
    }

    private static async Task<ToolResult> InspectListViewsAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var args = new ToolArguments(arguments);
        var kind = args.GetStringOrNull("kind") ?? "all";
        var templates = args.GetBool("include_templates");
        var nameContains = args.GetStringOrNull("name_contains");
        var offset = (int)Math.Max(0, args.GetLong("offset", 0));
        var limit = (int)Math.Clamp(args.GetLong("limit", InspectQueries.MaxLimit), 1, InspectQueries.MaxLimit);
        var data = await InspectReadAsync(context, (_, document) => InspectQueries.ListViews(document, kind, templates, nameContains, offset, limit), cancellationToken).ConfigureAwait(false);
        var views = (data["views"] as JsonArray)?.Count;
        var total = data["totalViews"]?.GetValue<int>();
        var sheets = (data["sheets"] as JsonArray)?.Count;
        var parts = new List<string>();
        if (views is { } v)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{v} of {total} view(s)"));
        }

        if (sheets is { } s)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{s} sheet(s)"));
        }

        var message = string.Join(", ", parts) + ".";
        if (data["nextOffset"] is JsonValue next)
        {
            message += string.Create(CultureInfo.InvariantCulture, $" More views: offset {next.GetValue<int>()}.");
        }

        return ToolResult.Ok(message, data);
    }

    private static async Task<ToolResult> InspectCaptureViewAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var size = arguments["width_px"] is JsonValue width && width.TryGetValue<int>(out var pixels) ? pixels : ViewCapture.DefaultSize;
        var (image, facts) = await InspectReadAsync(
            context,
            (app, document) =>
            {
                var view = InspectLookup.FindView(app, document, arguments["view"]);
                context.Log($"Picturing '{view.Name}' ({view.Id.Value}) at {size} px.");
                return (ViewCapture.Export(document, view, size), ViewCapture.Facts(view));
            },
            cancellationToken).ConfigureAwait(false);
        var data = new JsonObject
        {
            ["picture"] = new JsonObject { ["width"] = image.Width, ["height"] = image.Height, ["mimeType"] = image.MimeType },
            ["view"] = facts,
        };
        var name = facts["name"]?.GetValue<string>() ?? "view";
        var scale = facts["scale"]?.GetValue<string>();
        var message = string.Create(
            CultureInfo.InvariantCulture,
            $"Picture of '{name}' ({image.Width} x {image.Height} px{(scale is null ? string.Empty : ", scale " + scale)}).");
        return ToolResult.Ok(message, data) with { Images = [image] };
    }
}
