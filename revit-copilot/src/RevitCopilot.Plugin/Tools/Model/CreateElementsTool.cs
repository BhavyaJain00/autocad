using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;

namespace RevitCopilot.Plugin.Tools.Model;

/// <summary>
/// create_elements: new model elements (levels, grids, walls, floors, ceilings, roofs, doors, windows, openings, rooms,
/// room separators, columns, beams, stairs, components, model / detail lines, text) as ONE undo step, all or nothing.
/// Every item is checked before the model is touched (<see cref="ItemArgs.Check"/>); then each item is built by its
/// builder inside <see cref="ToolContext.WriteAsync{T}"/> with a step (commit; Watch mode also redraws and pauses)
/// after it (and after each wall of a chain). Any failing item rolls the whole call back with a message naming the item and the fix.
/// </summary>
internal static class CreateElementsTool
{
    /// <summary>Tool name.</summary>
    public const string Name = "create_elements";

    /// <summary>Most items in one call.</summary>
    public const int MaxItems = 200;

    /// <summary>Most points in one list.</summary>
    public const int MaxPoints = 500;

    /// <summary>The description the LLM reads.</summary>
    public const string Description = """
        Create NEW Revit model elements in ONE undo step ("AI Copilot: <title>"), all or nothing: levels, grids, walls, wall chains, floors, ceilings, roofs, doors, windows, wall openings, rooms, room separators, columns, beams, stairs, any loaded component (furniture, fixtures, lights), model lines, detail lines and text. Items are built in order, so later items can use levels and walls made earlier in the same call. Every item is checked first; if any item fails NOTHING is kept and the error names the item (items[i]) and the fix. In Watch mode the user sees each item (each wall of a chain) appear.
        UNITS: lengths 10'6" or 10'-6" (feet-inches); bare numbers and 9" are INCHES; 3.5m, 230mm also work. Points "x,y" in plan (x east, y north, project coordinates), e.g. "12'6,30'"; in points / outline lists and in "to", "@dx,dy" is relative to the previous point. Heights come from levels (z is ignored). Angles: degrees counter-clockwise from east; directions also north / south / east / west.
        LEVEL (name or id): the item's level, else the call's level, else the active plan view's level, else the lowest level.
        TYPES: family_type = a type by name ('Generic - 8"', 'Single-Flush: 36" x 84"'), id, or a family name. Or give sizes and the type is found or created (listed in warnings): thickness for wall / floor / roof (e.g. 'Brick - 9"', one core layer), width + height for doors / windows (e.g. '36" x 84"' in the family), width + depth for columns / beams, size for text (3/32").
        ITEMS (* = required):
        - level: name*, elevation*, plan_views (floor + ceiling plan named like the level; default true)
        - grid: from*, to*, name
        - wall: from*, to*, family_type | thickness, height (unconnected) | top_level (+ top_offset) [default: up to the next level above, else 10'], base_offset, location_line: center (default) | exterior | interior | core_center | core_exterior | core_interior = the line of the wall that lies on from-to, structural, flip
        - walls: points* (a chain, one wall per segment), closed, + the wall fields. Outer walls: list points CLOCKWISE seen from above so exteriors face out (the result reports exteriorSide / exteriorFacesOut).
        - floor: outline* (closed polygon, first point not repeated), holes (polygons, e.g. the stair opening), family_type | thickness, offset (above the level)
        - ceiling: outline*, holes, family_type, height (above the level; default 9', lower under a low level above)
        - roof: outline*, kind: flat (default) | hip | gable, slope (degrees or "1:4" rise:run; default 30), overhang (grows the outline outward), gable_edges (edge i = point i to i+1; default for a rectangle: the 2 short sides), family_type | thickness, offset
        - door / window: at* (point on the wall's centre line), wall (id; default: the nearest wall of the level, within 2'), family_type and/or width + height, sill (window default 3'), mark, facing_toward (point: the door swings toward it / the window's exterior faces it), hinge_near (door: hinge on the jamb nearest this point)
        - opening: from*, to* (two points on the wall), head* (top, above the level), sill (default 0), wall
        - room: at* (point inside), name*, number. Reports its area; a room that is not enclosed is reported in warnings.
        - room_separator: from + to | points (+ closed); needs a floor plan of the level
        - column: at*, family_type, width + depth, base_level (default: the item level), top_level (default: next level up), structural, rotation
        - beam: from*, to*, family_type, width + depth; top at the level
        - stair: start* (bottom of the first flight, on its centre line), direction* (the way the first flight climbs), kind: straight (default) | dog_legged | l_shaped, width (flight; default 3'6"), base_level, top_level (default: next level up), risers (default: height / 7" rounded up), first_risers (default: half), tread (default 10"), landing_depth (default = width), gap (between dog-legged flights; default 0), turn: left (default) | right, family_type
        - component: family_type* (a LOADED family type; if it is not loaded call load_family first), at*, rotation, offset (above the level), host (id of the wall / floor / ceiling for hosted or face-based families; wall-hosted ones default to the nearest wall within 2'), view (2D detail components)
        - model_line: from + to | points (+ closed), on the level
        - detail_line: from + to | points (+ closed), view (plan or drafting; default: the active view)
        - text_note: at*, text*, view, size (paper size, e.g. 3/32") | family_type
        RETURNS per item {index, type, ids, summary} (lengths as {ft, ftIn, mm}), createdIds, and warnings: Revit's warnings plus notes (types created, points snapped to walls, rooms not enclosed).
        EXAMPLE (20' x 30' plan, 9" walls on centre lines): {"title":"Ground floor","level":"Ground Floor","items":[{"type":"walls","points":["0,0","0,30'","20',30'","20',0"],"closed":true,"thickness":"9\""},{"type":"door","at":"10',0","width":"3'","height":"7'","facing_toward":"10',5'"},{"type":"window","at":"0,15'","width":"4'","height":"4'"},{"type":"room","at":"10',15'","name":"Living"}]}
        """;

    /// <summary>The create_elements definition (Risk Write: it only adds elements, no approval).</summary>
    public static ToolDefinition Definition() => new()
    {
        Name = Name,
        Title = "Create model elements",
        Risk = ToolRisk.Write,
        Description = Description,
        InputSchema = Schema.Object(
            Schema.Req("title", Schema.String("Short name of this batch, used for the undo step (\"Ground floor walls\", \"Doors and windows\").", minLength: 1, maxLength: 80)),
            Schema.Opt("level", Schema.NameOrId("Default level for items without their own (\"Ground Floor\"). Default: the active plan view's level, else the lowest level.")),
            Schema.Req("items", Schema.Array(
                string.Create(CultureInfo.InvariantCulture, $"The elements to create, in order (1-{MaxItems}). Batch a whole stage (all walls of a floor, all doors and windows) into one call."),
                ItemSchema(),
                minItems: 1,
                maxItems: MaxItems))),
    };

    /// <summary>The handler: check every item, then build them all in one undo step.</summary>
    public static async Task<ToolResult> RunAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var args = new ToolArguments(arguments);
        var title = args.GetString("title").Trim() is { Length: > 0 } given ? given : "Create elements";
        var raw = args.GetArray("items");
        var errors = new List<string>();
        var notes = new List<string>();
        var items = new List<ItemArgs>();
        for (var i = 0; i < raw.Count; i++)
        {
            if (ItemArgs.Check(i, raw[i], errors, notes) is { } item)
            {
                items.Add(item);
            }
        }

        if (errors.Count > 0)
        {
            return ToolResult.Fail(
                string.Create(CultureInfo.InvariantCulture, $"Nothing was created: {errors.Count} problem(s) in the items. Fix them all and send the call again."),
                errors);
        }

        Outcome outcome;
        try
        {
            outcome = await context.WriteAsync(title, scope => Build(scope, context, args.Node("level"), items, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (ToolException ex)
        {
            context.Log("Rolled back: " + ex.Message);
            var hint = ex.Message.StartsWith("items[", StringComparison.Ordinal) ? " (the items before it were fine)" : string.Empty;
            return ToolResult.Fail($"Nothing was created: the whole call was undone{hint}. Fix and send it again. {ex.Message}");
        }

        var counts = outcome.Counts.Select(c => string.Create(CultureInfo.InvariantCulture, $"{c.Key} {c.Value}"));
        var warnings = notes.Concat(outcome.Notes).Concat(outcome.RevitWarnings.Select(w => "Revit: " + w)).ToList();
        var data = new JsonObject
        {
            ["title"] = title,
            ["level"] = outcome.DefaultLevel,
            ["created"] = outcome.Ids.Count,
            ["items"] = outcome.Items,
            ["undoStep"] = RevitDispatcher.TransactionPrefix + title,
            ["elapsedMs"] = watch.ElapsedMilliseconds,
        };
        var message = string.Create(
            CultureInfo.InvariantCulture,
            $"Created {outcome.Ids.Count} element(s) from {items.Count} item(s) ({string.Join(", ", counts)}) as one undo step.") +
            (warnings.Count > 0 ? string.Create(CultureInfo.InvariantCulture, $" {warnings.Count} note(s) in warnings.") : string.Empty);
        return ToolResult.Ok(message, data) with
        {
            CreatedIds = [.. outcome.Ids],
            Warnings = warnings,
        };
    }

    // Runs inside the write (API context): one item after the other, a step (commit) after each.
    private static Outcome Build(WriteScope scope, ToolContext context, JsonNode? callLevel, List<ItemArgs> items, CancellationToken cancellationToken)
    {
        var session = new ModelSession(scope, context, callLevel, cancellationToken);
        var results = new JsonArray();
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            session.BeginItem(item);
            var warningsBefore = scope.WarningLog.Count;
            ItemOutcome built;
            try
            {
                built = Dispatch(session, item);
                session.Step();
            }
            catch (ToolException ex) when (!ex.Message.StartsWith(item.Label, StringComparison.Ordinal))
            {
                throw new ToolException($"{item.Label}: {ex.Message}", ex);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                context.Warn($"{item.Label} failed", ex);
                throw new ToolException($"{item.Label}: Revit refused it: {ex.Message} Check this item's points, sizes and level.", ex);
            }
            catch (Exception ex) when (ex is not ToolException and not OperationCanceledException)
            {
                context.Warn($"{item.Label} crashed", ex);
                throw new ToolException($"{item.Label}: unexpected {ex.GetType().Name}: {ex.Message}", ex);
            }

            var entry = new JsonObject
            {
                ["index"] = item.Index,
                ["type"] = item.Type,
                ["ids"] = new JsonArray([.. built.Ids.Select(id => (JsonNode?)RevitIds.Text(id))]),
                ["summary"] = built.Summary,
            };
            // Every item ends with a commit (session.Step), so the warnings logged since it began are its own.
            if (scope.WarningLog.Count > warningsBefore)
            {
                entry["revitWarnings"] = new JsonArray([.. scope.WarningLog.Skip(warningsBefore).Distinct(StringComparer.Ordinal).Select(w => (JsonNode?)w)]);
            }

            results.Add(entry);
            counts[item.Type] = counts.GetValueOrDefault(item.Type) + 1;
        }

        var defaultLevel = string.Empty;
        try
        {
            defaultLevel = session.DefaultLevel.Name;
        }
        catch (ToolException)
        {
            // Every item named its own level and the call's level does not exist: nothing to report.
        }

        // scope.Warnings is passed live (not copied): the last transaction commits after this returns, and any warnings
        // it reports must be reported too.
        return new Outcome(
            [.. session.AllIds.Select(id => id.Value)],
            results,
            counts,
            [.. session.Notes],
            scope.Warnings,
            defaultLevel);
    }

    private static ItemOutcome Dispatch(ModelSession session, ItemArgs item) => item.Type switch
    {
        "level" => DatumBuilder.BuildLevel(session, item),
        "grid" => DatumBuilder.BuildGrid(session, item),
        "wall" => WallBuilder.BuildWall(session, item),
        "walls" => WallBuilder.BuildWalls(session, item),
        "floor" => SlabBuilder.BuildFloor(session, item),
        "ceiling" => SlabBuilder.BuildCeiling(session, item),
        "roof" => SlabBuilder.BuildRoof(session, item),
        "door" => HostedBuilder.BuildDoor(session, item),
        "window" => HostedBuilder.BuildWindow(session, item),
        "opening" => HostedBuilder.BuildOpening(session, item),
        "room" => RoomBuilder.BuildRoom(session, item),
        "room_separator" => RoomBuilder.BuildSeparator(session, item),
        "column" => FamilyBuilder.BuildColumn(session, item),
        "beam" => FamilyBuilder.BuildBeam(session, item),
        "stair" => StairBuilder.BuildStair(session, item),
        "component" => FamilyBuilder.BuildComponent(session, item),
        "model_line" => AnnotationBuilder.BuildModelLines(session, item),
        "detail_line" => AnnotationBuilder.BuildDetailLines(session, item),
        "text_note" => AnnotationBuilder.BuildTextNote(session, item),
        _ => throw item.Error("unknown item type."),
    };

    // One item: a flat object whose "type" says which fields are used (see the description).
    private static JsonObject ItemSchema() => Schema.Object(
        "One element. type decides which fields are used; fields its type does not use are ignored with a note.",
        Schema.Req("type", Schema.String("What to create.", ItemArgs.Types)),
        Schema.Opt("name", Schema.String("level: its name (\"First Floor\"); grid: its label (\"A\", \"1\"); room: the room name (\"Bed Room 1\").", maxLength: 120)),
        Schema.Opt("elevation", Len("level: height above project zero (\"10'6\").")),
        Schema.Opt("plan_views", Schema.Boolean("level: also create its floor plan and ceiling plan (default true).")),
        Schema.Opt("from", Pt("wall, grid, beam, opening, lines: start point.")),
        Schema.Opt("to", Pt("wall, grid, beam, opening, lines: end point (\"@dx,dy\" = relative to from).")),
        Schema.Opt("points", Schema.Array("walls, room_separator, model_line, detail_line: points in order (\"@dx,dy\" = relative to the previous one).", Pt("A point."), minItems: 2, maxItems: MaxPoints)),
        Schema.Opt("closed", Schema.Boolean("walls and lines: also join the last point back to the first (default false).")),
        Schema.Opt("family_type", Schema.NameOrId("The Revit type: \"Family: Type\", the type name or a family name. component: required.")),
        Schema.Opt("thickness", Len("wall, walls, floor, roof: total thickness; finds or creates a type of it (9\" brick, 4-1/2\" partition, 5\" slab).")),
        Schema.Opt("height", Len("wall: unconnected height; door, window: opening height; ceiling: height above the level.")),
        Schema.Opt("top_level", Schema.NameOrId("wall, column, stair: the level it reaches (default: the next level above).")),
        Schema.Opt("top_offset", Len("wall: offset from top_level (e.g. 3' parapet above the terrace level).")),
        Schema.Opt("base_offset", Len("wall: offset of the wall base from its level.")),
        Schema.Opt("location_line", Schema.String("wall, walls: which line of the wall lies on the points (default center).", ItemArgs.LocationLines)),
        Schema.Opt("structural", Schema.Boolean("wall: structural wall; column: structural column (default: structural when such a type is loaded).")),
        Schema.Opt("flip", Schema.Boolean("wall, walls: swap the exterior and interior sides.")),
        Schema.Opt("level", Schema.NameOrId("This item's level (overrides the call's level).")),
        Schema.Opt("outline", Schema.Array("floor, ceiling, roof: closed polygon, first point not repeated.", Pt("A corner."), minItems: 3, maxItems: MaxPoints)),
        Schema.Opt("holes", Schema.Array("floor, ceiling: openings, each a closed polygon inside the outline.", Schema.Array("A hole.", Pt("A corner."), minItems: 3, maxItems: MaxPoints), maxItems: 50)),
        Schema.Opt("offset", Len("floor, roof: height offset from the level; component: height above the level.")),
        Schema.Opt("kind", Schema.String("roof: flat | hip | gable; stair: straight | dog_legged | l_shaped.", ["flat", "hip", "gable", "straight", "dog_legged", "l_shaped"])),
        Schema.Opt("slope", Angle("roof: slope in degrees (30) or rise:run (\"1:4\"). Default 30.")),
        Schema.Opt("overhang", Len("roof: eaves overhang beyond the outline.")),
        Schema.Opt("gable_edges", Schema.Array("roof (gable): edges that end in a vertical gable; edge i runs from outline point i to point i+1.", Schema.Integer("Edge index.", minimum: 0), maxItems: 100)),
        Schema.Opt("at", Pt("door, window: point on the wall's centre line; room: point inside; column, component, text_note: insertion point.")),
        Schema.Opt("wall", Schema.ElementId("door, window, opening: the host wall (default: the nearest wall of the level within 2').")),
        Schema.Opt("width", Len("door, window: opening width; column, beam: section width (b); stair: flight width.")),
        Schema.Opt("sill", Len("window: sill height (default 3'); opening: bottom above the level (default 0).")),
        Schema.Opt("head", Len("opening: top above the level.")),
        Schema.Opt("mark", Schema.String("door, window: Mark (\"D1\", \"W2\").", maxLength: 60)),
        Schema.Opt("facing_toward", Pt("door: a point on the side the door swings to; window: a point outside (exterior side).")),
        Schema.Opt("hinge_near", Pt("door: a point near the hinge jamb.")),
        Schema.Opt("number", Schema.String("room: room number (default: automatic).", maxLength: 30)),
        Schema.Opt("depth", Len("column, beam: section depth (h).")),
        Schema.Opt("base_level", Schema.NameOrId("column, stair: bottom level (default: the item level).")),
        Schema.Opt("rotation", Angle("column, component: rotation in degrees counter-clockwise.")),
        Schema.Opt("start", Pt("stair: bottom of the first flight, on its centre line.")),
        Schema.Opt("direction", Angle("stair: the way the first flight climbs: degrees from east (90 = north) or north / south / east / west.")),
        Schema.Opt("risers", Schema.Integer("stair: total risers (default: floor height / 7\" rounded up).", minimum: 3, maximum: 200)),
        Schema.Opt("first_risers", Schema.Integer("stair (dog_legged, l_shaped): risers in the first flight (default: half).", minimum: 2, maximum: 200)),
        Schema.Opt("tread", Len("stair: tread (going) depth (default 10\").")),
        Schema.Opt("landing_depth", Len("stair: landing depth along the first flight (default: the flight width).")),
        Schema.Opt("gap", Len("stair (dog_legged): gap between the two flights (default 0).")),
        Schema.Opt("turn", Schema.String("stair: which way the second flight turns, seen climbing the first (default left).", ["left", "right"])),
        Schema.Opt("host", Schema.ElementId("component: the wall / floor / ceiling a hosted or face-based family goes on.")),
        Schema.Opt("view", Schema.NameOrId("detail_line, text_note, 2D components: plan or drafting view by name (a floor plan wins over the ceiling plan of the same name; \"Ceiling Plan: Level 1\" picks it), or id (default: the active view).")),
        Schema.Opt("text", Schema.String("text_note: the text.", maxLength: 2000)),
        Schema.Opt("size", Len("text_note: text height on paper (3/32\", 1/8\").")));

    // Same types as Schema.Length / Schema.Point, without repeating the unit help on every field (the tool
    // description explains units once): keeps the schema compact for the LLM.
    private static JsonObject Len(string description) => Typed(description, "string", "number");

    private static JsonObject Pt(string description) => Typed(description, "string", "array");

    private static JsonObject Angle(string description) => Typed(description, "number", "string");

    private static JsonObject Typed(string description, string first, string second) => new()
    {
        ["type"] = new JsonArray(first, second),
        ["description"] = description,
    };

    /// <summary>What the write returns to the handler.</summary>
    private sealed record Outcome(
        IReadOnlyList<long> Ids,
        JsonArray Items,
        IReadOnlyDictionary<string, int> Counts,
        IReadOnlyList<string> Notes,
        IReadOnlyList<string> RevitWarnings,
        string DefaultLevel);
}
