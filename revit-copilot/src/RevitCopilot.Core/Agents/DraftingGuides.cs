using System.Globalization;
using System.Text.Json.Nodes;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.Core.Agents;

/// <summary>A built-in guide: rarely needed know-how kept out of the per-turn instructions.</summary>
/// <param name="Name">Guide name ("Elevation").</param>
/// <param name="Keywords">Lower-case words that select it (any of them in the recall query).</param>
/// <param name="Text">The guidance.</param>
public sealed record DraftingGuide(string Name, IReadOnlyList<string> Keywords, string Text);

/// <summary>
/// Built-in guides for Revit drawings and elements that are not needed in every turn (the dog-legged stair and stair
/// plan, elevations, sections, the site plan, furniture, wall/door/window layouts, electrical and plumbing drafts, colour
/// presentation views, the full drawing set, project setup, room sizes, Vastu). The instructions point at them; the MCP
/// bridge adds the matching guides to every recall_knowledge answer (also when nothing was learned yet), next to the
/// user's own recipes.
/// </summary>
public static class DraftingGuides
{
    /// <summary>Most guides returned for one query.</summary>
    public const int MaxPerQuery = 2;

    // Added to the query words when a layout word and a wall / door / window word appear together ("door layout").
    private const string OpeningLayoutWord = "wall/door/window layout";

    /// <summary>All guides.</summary>
    public static IReadOnlyList<DraftingGuide> All { get; } =
    [
        new(
            "Dog-legged stair",
            ["stair", "stairs", "staircase", "steps", "dog-legged", "doglegged", "flight", "landing", "tread", "treads", "riser", "risers"],
            "One stair item in create_elements: kind dog_legged, start = the foot of the first flight, direction it climbs, turn left or right, width 3'0-3'6, base_level and top_level, " +
            "risers (riser at most 7\": 18 risers of 7\" for 10'6 floor to floor, 9 per flight), tread 10\" or more (8 treads of 10\" = 6'8 per flight), landing_depth at least the width. " +
            "In plan it needs about 7'6x10'6 to 8'x12' (two flights side by side plus the landing). Put it near the entrance against outer walls, the landing clear of doors (a window on the landing wall lights it). " +
            "Every upper floor repeats it level to level; the floor above gets a hole over it (floor item holes = the stair's outline) with 7' headroom under the flight above. " +
            "Stair plan: create_views kind callout around the stair in the floor plan (parent, min, max), scale 1/2\"=1'-0\" or 1/4\", dimensions of the flights, landing and width (add_dimensions); UP / DN come with the stair's path. Show it in the section too."),
        new(
            "Elevation",
            ["elevation", "elevations", "facade", "façade"],
            "Elevations are views of the 3D model: never draw them with lines. create_views kind elevation, direction all (the four sides at once) or north / south / east / west, " +
            "named FRONT / REAR / LEFT / RIGHT ELEVATION (front = the road side), scale 1/8\"=1'-0\" (1/4\" for one house per sheet). The elevation is only as good as the model, so complete it first: " +
            "GROUND FLOOR at the plinth (1'6 above GROUND LEVEL), floor to floor 10'6, parapet 3' walls, sills 3'0, lintels and door heads 7'0, ventilators with 7'0 heads, chajjas (slab projections) when asked. " +
            "The level heads show the heights by themselves (add_dimensions works only in plans); text_note items for materials. " +
            "set_view_properties: crop to the building with a little ground, detail level medium, visual style hidden line for line drawings (shaded or realistic with shadows for presentation: recall_knowledge \"presentation\"). " +
            "capture_view to check, then put them on the elevations sheet (A-201)."),
        new(
            "Section",
            ["section", "sections", "sectional", "cut"],
            "A section is a view: create_views kind section with from and to = its line in plan through the stair and a toilet or kitchen (it looks to the left of from -> to), depth, " +
            "named SECTION A-A (B-B ...), scale 1/4\"=1'-0\" or 1/8\". The cut shows the modelled walls, floors and slabs (5\"), stair and openings: put plinth 1'6, floor to floor 10'6 and parapet 3' in the model, never in lines. " +
            "Foundations are not modelled: a text_note \"FOUNDATIONS INDICATIVE - BY STRUCTURAL ENGINEER\" (and a dashed detail_line outline if wanted). " +
            "The level heads give the heights; tag the rooms that are cut. set_view_properties: crop to the building with about 3' of ground, detail level medium. " +
            "The section mark appears on the plans by itself. capture_view to check, then put it on the sections sheet (A-301)."),
        new(
            "Site plan",
            ["site", "plot", "compound", "setback", "setbacks", "gate", "road", "location", "key"],
            "create_views kind site_plan (or a GROUND FLOOR plan named SITE PLAN), scale 1/16\" or 1/8\"=1'-0\". Plot boundary as model or detail lines; compound wall as 9\" walls with height 5'0 " +
            "along the boundary with a gate opening (12' for cars, 3'-4' wicket); the building comes from the model; setbacks dimensioned on all four sides (add_dimensions points items from the boundary to the outer faces); " +
            "the road along the facing side as detail lines with its width and a text_note \"ROAD\"; parking with a 6'x14' car (component or detail lines); text_notes for plot area and built-up area; " +
            "north arrow, title and scale on the sheet (A-001). Setbacks come from local bylaws: use the user's numbers and mark assumed ones."),
        new(
            "Furniture",
            ["furniture", "furnish", "furnished", "bed", "beds", "sofa", "dining", "wardrobe", "kitchen", "counter", "toilet", "wc", "basin"],
            "Furniture is family instances: component items in create_elements at their points and rotation on the level. list_types {category: furniture, casework or plumbing_fixtures} first and use what fits; else load_family {search}. " +
            "The local Revit library is often empty: when nothing is found, ask_user to load the family (Insert > Load Autodesk Family, or Load Family from their folder), then list_types again. " +
            "Show it on a duplicate floor plan named FURNITURE LAYOUT. Double bed 6'x6'6 head against a wall, single bed 3'x6'6, side tables 1'6x1'6, wardrobe 2' deep (2'-6' wide), sofa 3' deep, centre table 2'x4', " +
            "dining 3'x5' with 1'6x1'6 chairs, kitchen counter 2' deep along two walls (L) with a sink 2'x1'6 under the window and the hob 2'x1'8 away from the door, fridge 2'6x2'6; " +
            "toilet: WC 1'6x2'3 (EWC) or Indian WC 1'6x2'0, basin 1'6x1'4, shower area 3'x3'. Keep 2'6-3' clear in front of beds and counters and never block door swings or windows. " +
            "Still no family: say so and offer a simple outline (detail lines + text_note) on the furniture plan, called an outline, never a placed family."),
        new(
            "Electrical layout",
            ["electrical", "electric", "wiring", "switchboard", "socket", "sockets", "light", "lights", "fan", "fans", "db", "earthing"],
            "First draft for the electrician, on a new floor plan of the level named ELECTRICAL LAYOUT - <FLOOR> (create_views). list_types {category: electrical} for the loaded switches, sockets, lights and fans; " +
            "load_family for missing ones (search \"switch\", \"receptacle\", \"light\", \"fan\"); when nothing loads, ask_user to load them (Insert > Load Autodesk Family) or draw 2D symbols (detail_line + text_note), called symbols, never fixtures. " +
            "Then component items per room (switchboard 4'-0\" high on the door latch side, sockets 1'-0\", a fan and a light per room, 15A points for kitchen, geyser and washing machine, " +
            "AC 7'-0\", DB near the main door; host = the wall id for wall devices), wiring runs as detail lines from the switchboards in that view, then place_services_legend (legend + the DRAFT note). " +
            "Never give loads, wire sizes or MCB ratings as designed. Full norms: recipe \"Electrical layout (first draft)\"."),
        new(
            "Plumbing layout",
            ["plumbing", "drainage", "drain", "water", "supply", "pipe", "pipes", "stack", "shaft", "trap", "chamber", "tank", "sewer"],
            "First draft for the plumber, on a new floor plan of the level named PLUMBING LAYOUT - <FLOOR> (create_views). list_types {category: plumbing} first; load_family for missing fixtures (search \"water closet\", \"basin\", \"sink\", \"floor drain\"); " +
            "when nothing loads, ask_user to load them (Insert > Load Autodesk Family) or draw 2D symbols (detail_line + text_note), called symbols, never fixtures. " +
            "Component items for fixtures and traps; supply runs (solid) and drainage runs (dashed) as detail lines in that view, stacks on outer walls or in shafts, inspection chambers in the setback, " +
            "slopes 1:40-1:60 as text_notes on the outlet runs, then place_services_legend (legend + the DRAFT note). Never give pipe sizes, slopes " +
            "or venting as designed. Full norms: recipe \"Plumbing layout (first draft)\"."),
        new(
            "Presentation view",
            ["presentation", "colour", "color", "colored", "coloured", "render", "rendering", "png", "export"],
            "Colour presentation from the model, no hand colouring: duplicate the finished elevation (or a 3D view) and keep the line version. set_presentation_style on the copy: visual style realistic or shaded, " +
            "shadows on with the sun from the front-left, a sky background, colours per category or element as graphic overrides (walls cream, accent walls, stone or brick cladding, slab bands white, " +
            "glass blue, doors wood, railings dark metal). capture_view to check, then export_view_png for a shareable PNG (Documents\\RevitCopilot Exports; 2400 px, 3000-4000 px for print). " +
            "No photo-realistic rendering. Recipe \"Colour presentation elevation\"."),
        new(
            "Wall, door and window layouts",
            [OpeningLayoutWord, "layouts", "schedule", "schedules", "joinery", "centreline", "centerline", "marking", "working"],
            "Working drawings for the site, one per level: create_views kind layout with layout walls, doors, windows or furniture (named GROUND FLOOR - WALL LAYOUT ...; walls / doors / windows layouts " +
            "hide furniture and tag their elements; create_drawing_set includes them). WALL LAYOUT (centre-line / marking plan): add_dimensions chains to the wall faces on all four sides plus the overall sizes, " +
            "grids on the wall centrelines when the user wants them, a text_note with the wall thicknesses (9\" outer, 4-1/2\" inner). " +
            "DOOR AND WINDOW LAYOUT: the marks (MD, D, D1, W1, W2, KW, V) tagged, openings dimensioned from the nearest wall corner, and a door schedule and a window schedule " +
            "(create_views kind schedule, category doors / windows: mark, width, height, sill, count) on the same sheet. Scale 1/4\"=1'-0\" (1/8\" for large plans). capture_view and check_model to check."),
        new(
            "Vastu",
            ["vastu", "vaastu"],
            "Only when the user asks for it. Usual placements: entrance E or N, kitchen SE (cooking facing east), master bedroom SW, pooja NE, " +
            "toilets NW or W, stair S, SW or W, overhead tank SW, underground sump NE. Treat them as preferences after the plot, road side and " +
            "light; say which ones could not be met."),
        new(
            "Full drawing set",
            ["full", "set", "sheet", "sheets", "pdf", "drawings", "submission", "titleblock"],
            "From the approved, built model: plan_drawing_set first (what exists and what is missing: site plan, floor plans per level, furniture, wall/door/window layouts, 4 elevations, " +
            "a section through the stair, stair plan, door and window schedules, area statement), update_plan with its stages, then create_drawing_set (only the missing views and sheets) or " +
            "create_views + create_sheets part by part, asking before each new kind of drawing (recall_knowledge with its guide: stair, elevation, section, site plan, furniture). " +
            "Levels unless the user says otherwise: plinth 1'6, floors 10'6, sill 3', lintel 7', parapet 3'. Sheets A3 unless asked (A-001 site, A-101 plans, A-201 elevations, A-301 sections), " +
            "every view with its title and scale, project and client in the title block (project info), \"NOT FOR CONSTRUCTION - CHECK BY ARCHITECT/ENGINEER\" as a text_note on each sheet; " +
            "capture_view each sheet to check. export_pdf only when the user wants the PDF (they approve it; give them the path)."),
        new(
            "Project setup",
            ["setup", "set-up", "template", "units", "levels", "level", "types", "type", "settings"],
            "setup_project does this in one undo step; by hand (create_types, level items) only if it fails. Units: feet and fractional inches. Levels: GROUND LEVEL at 0 (natural ground), GROUND FLOOR at the plinth (1'6), " +
            "FIRST FLOOR, SECOND FLOOR ... every floor_height (10'6), TERRACE on top and PARAPET 3' above it, each with its floor plan; the template's Level 1 / Level 2 are renamed, never duplicated. " +
            "Types: walls Brick - 9\" and Brick - 4 1/2\", floor RCC Slab - 5\", doors MD 3'6x7', D 3'x7', D1 2'6x7', windows W1 4'x4', W2 5'x4', KW 3'x3', V 2'x1'6 (sill 5'6). " +
            "Project info (name, client, address) for the title blocks. A model from the user's own template: keep its levels and types (list_types) and only add what is missing."),
        new(
            "Room sizes (India)",
            ["room", "rooms", "size", "sizes", "minimum", "minimums", "bylaw", "bylaws", "proportion", "accuracy", "validate", "clear"],
            "validate_plan checks these typical minimum clear sizes (Indian residential practice, never a bylaw; the user's rules change them, e.g. " +
            "remember_rule \"Bedrooms at least 9'x10'\"): bedroom 10'x10', master bedroom 11'x12', living 11'x12', kitchen 7'x10' (counter 2' deep), " +
            "toilet (WC) 4'6x7', bath + WC 5'x7', dining 8'x10', pooja 4'x4', parking 9'x17' per car, passage 3'6 (3' at least), stair flight 3'3 " +
            "(3' at least) with risers 6-7\" (6 1/2\" typical) and treads 10\" or more, doors main 3'6 / rooms 3' / toilets 2'6, windows 1/10 to 1/8 of " +
            "the floor area, walls 9\" outer / 4 1/2\" inner, floor to floor 10' to 10'6. Habitable rooms need a window on an outside wall, toilets a " +
            "ventilator (or a shaft), kitchens an outside window; keep living rooms and bedrooms within 2:1. Sizes are whole inches; Revit room areas are measured to the wall faces."),
    ];

    /// <summary>The guides whose keywords appear in <paramref name="query"/> (best first, at most <see cref="MaxPerQuery"/>).</summary>
    public static IReadOnlyList<DraftingGuide> Match(string? query)
    {
        var words = Words(query);
        if (words.Count == 0)
        {
            return [];
        }

        return [.. All
            .Select(g => (Guide: g, Score: g.Keywords.Count(words.Contains) + (words.Contains(g.Name.ToLowerInvariant()) ? 2 : 0)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .Take(MaxPerQuery)
            .Select(x => x.Guide)];
    }

    /// <summary>
    /// Adds the guides matching <paramref name="query"/> to a successful recall_knowledge result ("guides" in its data and
    /// a note in its message); with an empty query it lists the guide names. Failed results are returned unchanged.
    /// </summary>
    public static ToolResult AddTo(ToolResult result, string? query)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!result.Success)
        {
            return result;
        }

        var data = result.Data is JsonObject obj ? (JsonObject)obj.DeepClone() : new JsonObject();
        if (Words(query).Count == 0)
        {
            data["builtInGuides"] = new JsonArray([.. All.Select(g => (JsonNode)g.Name)]);
            return result with { Data = data };
        }

        var guides = Match(query);
        if (guides.Count == 0)
        {
            return result;
        }

        data["guides"] = new JsonArray([.. guides.Select(g => (JsonNode)new JsonObject { ["name"] = g.Name, ["text"] = g.Text })]);
        var names = string.Join(", ", guides.Select(g => g.Name));
        var message = string.Create(CultureInfo.InvariantCulture, $"{result.Message} Built-in guide: {names} (the user's rules, style and recipes take precedence).").Trim();
        return result with { Data = data, Message = message };
    }

    private static HashSet<string> Words(string? query)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(query))
        {
            return words;
        }

        foreach (var raw in query.ToLowerInvariant().Split([' ', ',', ';', '.', '/', '(', ')', '"', '\'', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            words.Add(raw);
            if (raw.Contains('-', StringComparison.Ordinal))
            {
                foreach (var part in raw.Split('-', StringSplitOptions.RemoveEmptyEntries))
                {
                    words.Add(part);
                }
            }
        }

        if (words.Contains("site") && words.Contains("plan"))
        {
            words.Add("site plan");
        }

        if ((words.Contains("layout") || words.Contains("layouts")) &&
            words.Overlaps(["wall", "walls", "door", "doors", "window", "windows", "opening", "openings"]))
        {
            words.Add(OpeningLayoutWord);
        }

        return words;
    }
}
