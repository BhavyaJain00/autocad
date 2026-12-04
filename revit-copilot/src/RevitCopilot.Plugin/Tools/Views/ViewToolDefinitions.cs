using System.Text.Json.Nodes;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.Plugin.Tools.Views;

/// <summary>Definitions (names, LLM descriptions, strict schemas) of the views and sheets tools.</summary>
internal static class ViewToolDefinitions
{
    private const string ScaleHelp = "Scale: \"1/4\\\" = 1'-0\\\"\" (48, default for plans, elevations, sections), \"1/8\\\"\" (96), \"3/16\\\"\", \"1/2\\\"\" (24), \"1/16\\\"\" (192), \"1:100\", or a number like 48.";

    /// <summary>create_views.</summary>
    public static ToolDefinition CreateViews() => new()
    {
        Name = "create_views",
        Title = "Create views",
        Risk = ToolRisk.Write,
        Description =
            "Creates views of the model as ONE undo step; returns their ids and names (made unique with \" (2)\" when taken). Items by kind:\n" +
            "- floor_plan / ceiling_plan {level (default the ground level), name? (default \"GROUND FLOOR PLAN\"), scale?, template?, type?}\n" +
            "- site_plan {level?}: ground level seen from above the roof, topography / property lines / planting shown, 1/16\" scale unless given.\n" +
            "- area_plan {level, scheme?}\n" +
            "- elevation {direction: north|south|east|west|all (default all), around?}: one marker per side 15' outside the building, view cropped to the building; \"north\" = the north face (\"NORTH ELEVATION\").\n" +
            "- section {from, to, depth?, height?}: the section line in plan; it looks to the LEFT of from->to (drawn west->east it looks north). Default: as deep as the building, 4' below the lowest level to 5' above the top. Named SECTION A-A, B-B ...\n" +
            "- callout {parent (plan / section / elevation), min, max}: enlarged view of that rectangle (staircase plan), 1/2\" scale unless given.\n" +
            "- 3d {mode: isometric (default) | perspective (from the south-east at eye height)}; drafting; legend (copies an existing legend).\n" +
            "- schedule {category: doors|windows|rooms|areas|walls|floors|furniture|plumbing_fixtures ..., fields?, sort_by?, itemize? (default true), totals?}: default fields doors Mark/Type/Width/Height/Count, windows Mark/Type/Width/Height/Sill Height/Count, rooms Number/Name/Area/Level (Area totalled = area statement).\n" +
            "- layout {layout: walls|doors|windows|furniture, level}: a new plan \"GROUND FLOOR - DOOR LAYOUT\": furniture and fixtures hidden (shown in the furniture layout), walls / doors / windows tagged (rooms in the furniture layout). Dimension it with add_dimensions.\n" +
            ScaleHelp + " Points \"x,y\" in feet-inches. Example: {title:\"Ground floor drawings\", items:[{kind:\"floor_plan\", level:\"Level 1\"}, {kind:\"elevation\", direction:\"all\"}, {kind:\"section\", from:\"-5',14'6\", to:\"40',14'6\"}, {kind:\"layout\", layout:\"doors\", level:\"Level 1\"}, {kind:\"schedule\", category:\"doors\"}]}. Then create_sheets (or create_drawing_set for the whole set).",
        InputSchema = Schema.Object(
            Schema.Req("title", Schema.String("Undo step name, e.g. \"Ground floor views\".", minLength: 1, maxLength: 120)),
            Schema.Req("items", Schema.Array("Views to make, in order.", ViewItem(), minItems: 1, maxItems: 40))),
    };

    /// <summary>set_active_view.</summary>
    public static ToolDefinition SetActiveView() => new()
    {
        Name = "set_active_view",
        Title = "Open view",
        Risk = ToolRisk.Write,
        Description = "Opens a view or sheet in Revit so the user sees it (only in the active model). Revit may switch a moment later when it is idle; the result says whether it switched. Example: {view:\"GROUND FLOOR PLAN\"} or {view:\"A-101\"} (sheet number).",
        InputSchema = Schema.Object(
            Schema.Req("view", Schema.NameOrId("The view (\"Level 1\", \"Floor Plan: Level 1\", \"South\") or sheet number (\"A-101\")."))),
    };

    /// <summary>set_view_properties.</summary>
    public static ToolDefinition SetViewProperties() => new()
    {
        Name = "set_view_properties",
        Title = "Set view properties",
        Risk = ToolRisk.Write,
        Description =
            "Changes a view as one undo step: name, scale, detail level, visual style, discipline, view template (\"none\" removes it), crop region, plan view range, category visibility. " +
            "Settings a view template controls cannot change (the result says so; remove the template first). " + ScaleHelp +
            " Examples: {view:\"Level 1\", scale:\"1/4\\\"\", detail_level:\"medium\"}; {view:\"SITE PLAN\", view_range:{top:\"60'\", cut:\"50'\", bottom:\"-5'\", depth:\"-10'\"}}; {view:\"GROUND FLOOR - WALL LAYOUT\", hide_categories:[\"furniture\", \"plumbing_fixtures\"]}; {view:\"Level 1\", crop:{min:\"-5',-5'\", max:\"45',65'\"}}.",
        InputSchema = Schema.Object(
            Schema.Req("view", Schema.NameOrId("The view.")),
            Schema.Opt("name", Schema.String("New name (made unique).", minLength: 1, maxLength: 200)),
            Schema.Opt("scale", ScaleSchema("New scale.")),
            Schema.Opt("detail_level", Schema.String("Detail level.", ViewSettings.DetailLevels)),
            Schema.Opt("visual_style", Schema.String("Visual style (hidden = hidden line, consistent = consistent colors).", ViewSettings.VisualStyles)),
            Schema.Opt("discipline", Schema.String("View discipline.", ViewSettings.Disciplines)),
            Schema.Opt("template", Schema.NameOrId("View template to assign (e.g. \"Architectural Plan\"), or \"none\" to remove it.")),
            Schema.Opt("crop", Schema.Object(
                "Crop the view to this rectangle (plans: \"x,y\" corners; elevations / sections: \"x,y,z\" corners) and turn cropping on.",
                Schema.Req("min", Schema.Point("One corner.")),
                Schema.Req("max", Schema.Point("The opposite corner.")))),
            Schema.Opt("crop_active", Schema.Boolean("Crop the view (true) or not.")),
            Schema.Opt("crop_visible", Schema.Boolean("Show the crop region frame.")),
            Schema.Opt("view_range", Schema.Object(
                "Plan view range: offsets from the view's level; top >= cut >= bottom >= depth.",
                Schema.Opt("top", Schema.Length("Top of the range, e.g. \"7'6\\\"\".")),
                Schema.Opt("cut", Schema.Length("Cut plane, e.g. \"4'\".")),
                Schema.Opt("bottom", Schema.Length("Bottom, e.g. \"0\".")),
                Schema.Opt("depth", Schema.Length("View depth, e.g. \"0\" or \"-1'\".")))),
            Schema.Opt("hide_categories", Schema.Array("Categories to hide: " + ViewLookup.CategoryWords + ".", Schema.String("Category."), minItems: 1, maxItems: 60)),
            Schema.Opt("show_categories", Schema.Array("Categories to show again.", Schema.String("Category."), minItems: 1, maxItems: 60))),
    };

    /// <summary>add_dimensions.</summary>
    public static ToolDefinition AddDimensions() => new()
    {
        Name = "add_dimensions",
        Title = "Add dimensions",
        Risk = ToolRisk.Write,
        Description =
            "Adds dimension strings to a plan view (one undo step), measured to wall faces. Each item draws line {from, to} straight ACROSS the walls (from outside the building to outside the other side, at right angles to the walls):\n" +
            "- wall_chain: a chain through both faces of every wall the line crosses (rooms and wall thicknesses), placed 3'6\" beyond the outermost wall face.\n" +
            "- overall: outside face to outside face, placed 6' beyond (outside the chain).\n" +
            "- points: between the wall faces / grids nearest to points [\"x,y\", ...] (faces at right angles to the line), placed at the line itself.\n" +
            "side: auto (the side of the building nearest the line, default) | north | south | east | west | at_line; offset overrides the distance. The result lists every segment in feet-inches: compare them with the plan. " +
            "Example (a 30'x45' house, walls 9\"): {title:\"Ground floor dimensions\", view:\"GROUND FLOOR - WALL LAYOUT\", items:[{kind:\"wall_chain\", line:{from:\"-5',10'\", to:\"35',10'\"}, side:\"south\"}, {kind:\"overall\", line:{from:\"-5',10'\", to:\"35',10'\"}, side:\"south\"}, {kind:\"wall_chain\", line:{from:\"15',-5'\", to:\"15',50'\"}, side:\"west\"}]}.",
        InputSchema = Schema.Object(
            Schema.Req("title", Schema.String("Undo step name.", minLength: 1, maxLength: 120)),
            Schema.Opt("view", Schema.NameOrId("Plan view (default: the active view).")),
            Schema.Req("items", Schema.Array(
                "Dimension strings.",
                Schema.Object(
                    Schema.Req("kind", Schema.String("wall_chain, overall or points.", Dimensioner.Kinds)),
                    Schema.Req("line", Schema.Object(
                        "A line drawn across the walls to dimension.",
                        Schema.Req("from", Schema.Point("Start, outside the building.")),
                        Schema.Req("to", Schema.Point("End, outside the other side.")))),
                    Schema.Opt("side", Schema.String("Where the dimension line goes.", Dimensioner.Sides)),
                    Schema.Opt("offset", Schema.Length("Distance from the outermost wall face (or from the line for at_line).")),
                    Schema.Opt("points", Schema.Array("kind points: points at the faces / grids to measure between.", Schema.Point("Point."), minItems: 2, maxItems: 40))),
                minItems: 1,
                maxItems: 40))),
    };

    /// <summary>tag_elements.</summary>
    public static ToolDefinition TagElements() => new()
    {
        Name = "tag_elements",
        Title = "Tag elements",
        Risk = ToolRisk.Write,
        Description =
            "Tags elements in a view (one undo step): rooms get room tags at their room point, doors on the room side, windows outside the wall, walls beside their middle, others at their location. " +
            "untagged_only (default true) skips elements already tagged in the view. Reports counts per category and missing tag families (load them with load_family). " +
            "Example: {view:\"GROUND FLOOR PLAN\", categories:[\"rooms\", \"doors\", \"windows\"]}.",
        InputSchema = Schema.Object(
            Schema.Opt("view", Schema.NameOrId("Plan, elevation or section view (default: the active view).")),
            Schema.Opt("categories", Schema.Array("Categories to tag: rooms, doors, windows, walls, furniture, areas, plumbing_fixtures ... (default: the categories of ids).", Schema.String("Category."), minItems: 1, maxItems: 20)),
            Schema.Opt("ids", Schema.ElementIds("Tag only these elements.", maxItems: 500)),
            Schema.Opt("untagged_only", Schema.Boolean("Skip elements already tagged in this view (default true).")),
            Schema.Opt("leader", Schema.Boolean("Tags with leaders (default false)."))),
    };

    /// <summary>create_sheets.</summary>
    public static ToolDefinition CreateSheets() => new()
    {
        Name = "create_sheets",
        Title = "Create sheets",
        Risk = ToolRisk.Write,
        Description =
            "Creates sheets with a title block and places views on them (one undo step). An existing sheet with the same number gets the views added (and is renamed to name, reported). " +
            "Views go in rows inside the title block's drawing area (the title strip on the right kept free) unless at gives the view's centre in sheet inches from the sheet's lower-left (\"12,9\"); views that do not fit are scaled down one standard scale (reported). " +
            "A view can be on one sheet only (schedules and legends on several, once per sheet). title_block: a loaded title block type, e.g. \"E1 30 x 42 Horizontal\" (default: the first loaded). " +
            "Numbers: A-001 site, A-101.. plans, A-201.. elevations, A-301.. sections, A-401 stair, A-501 schedules. " +
            "Example: {title:\"Plan sheets\", sheets:[{number:\"A-101\", name:\"GROUND FLOOR PLAN\", views:[{view:\"GROUND FLOOR PLAN\"}]}, {number:\"A-501\", name:\"SCHEDULES\", views:[{view:\"DOOR SCHEDULE\"}, {view:\"WINDOW SCHEDULE\"}]}]}.",
        InputSchema = Schema.Object(
            Schema.Req("title", Schema.String("Undo step name.", minLength: 1, maxLength: 120)),
            Schema.Req("sheets", Schema.Array(
                "Sheets to create or fill.",
                Schema.Object(
                    Schema.Req("number", Schema.String("Sheet number, e.g. \"A-101\".", minLength: 1, maxLength: 40)),
                    Schema.Req("name", Schema.String("Sheet name, e.g. \"GROUND FLOOR PLAN\".", minLength: 1, maxLength: 200)),
                    Schema.Opt("title_block", Schema.NameOrId("Title block type (\"E1 30 x 42 Horizontal\", \"Family: Type\"), or \"none\".")),
                    Schema.Req("views", Schema.Array(
                        "Views to place (may be empty).",
                        Schema.Object(
                            Schema.Req("view", Schema.NameOrId("View or schedule.")),
                            Schema.Opt("at", Schema.Point("Centre on the sheet, in inches from the sheet's lower-left, e.g. \"15,11\"."))),
                        minItems: 0,
                        maxItems: 20))),
                minItems: 1,
                maxItems: 60))),
    };

    /// <summary>plan_drawing_set.</summary>
    public static ToolDefinition PlanDrawingSet() => new()
    {
        Name = "plan_drawing_set",
        Title = "Plan drawing set",
        Risk = ToolRisk.Read,
        Description =
            "Proposes the house's full drawing set from the model (levels with walls, rooms, stair, existing views and sheets): site plan (A-001), floor plans per floor (A-101..), wall / door / window / furniture layouts per floor, front elevation (A-201), side & rear elevations (A-202), section through the stair (A-301), staircase plan (A-401), door and window schedules + area statement (A-501). " +
            "For each drawing: key, kind, level, scale, whether a suitable view exists (and its sheet), and a Markdown table to show the user. Scales fit the paper when paper is given. " +
            "Then call create_drawing_set (include: keys to make only some). Example: {paper:\"A1\", front:\"east\"}.",
        InputSchema = Schema.Object(
            Schema.Opt("paper", Schema.String("Sheet size for choosing scales: A3, A2, A1, A0, ARCH_D, ARCH_E1 ... (default: as the title block).", maxLength: 20)),
            Schema.Opt("scale", ScaleSchema("Plan / elevation / section scale (default 1/4\" = 1'-0\", or what fits the paper).")),
            Schema.Opt("front", Schema.String("The side facing the road (front elevation); default south.", ["north", "south", "east", "west"]))),
    };

    /// <summary>create_drawing_set.</summary>
    public static ToolDefinition CreateDrawingSet() => new()
    {
        Name = "create_drawing_set",
        Title = "Create drawing set",
        Risk = ToolRisk.Write,
        Description =
            "Creates the drawing set planned by plan_drawing_set in ONE undo step: the missing views (site plan, floor plans, layouts with tags, elevations, section through the stair, staircase callout, schedules, area statement) and the sheets with the views placed (existing views are reused; their sheet title becomes the drawing title; existing sheets with a planned number keep their name). " +
            "Dimensions are left to add_dimensions. Reports what was created and what was skipped (and why). " +
            "Example: {title:\"Drawing set\", paper:\"A1\", include:[\"site_plan\", \"plan_ground_floor\", \"elevation_front\", \"section_stair\", \"schedule_doors\"]}.",
        InputSchema = Schema.Object(
            Schema.Req("title", Schema.String("Undo step name.", minLength: 1, maxLength: 120)),
            Schema.Opt("include", Schema.Array("Drawing keys from plan_drawing_set (default: all).", Schema.String("Key."), minItems: 1, maxItems: 80)),
            Schema.Opt("paper", Schema.String("Sheet size: A3, A2, A1, A0, ARCH_D, ARCH_E1 ... (picks the title block and scales).", maxLength: 20)),
            Schema.Opt("scale", ScaleSchema("Plan / elevation / section scale.")),
            Schema.Opt("title_block", Schema.NameOrId("Title block type, e.g. \"E1 30 x 42 Horizontal\" (default: one matching paper, else the first loaded).")),
            Schema.Opt("front", Schema.String("The side facing the road; default south.", ["north", "south", "east", "west"]))),
    };

    /// <summary>export_pdf.</summary>
    public static ToolDefinition ExportPdf() => new()
    {
        Name = "export_pdf",
        Title = "Export PDF",
        Risk = ToolRisk.Destructive,
        Description =
            "Exports sheets (default: all sheets, by number) or views to PDF in Documents\\RevitCopilot Exports (the user approves first). One combined PDF by default (combine false = one file per sheet); never overwrites (adds _2, _3). " +
            "paper \"sheet\" (default) prints each sheet at its own size; or A3/A2/A1/ARCH_D ... with zoom fit (default) or 100. Returns the file path(s) and any sheets that failed: tell the user where they are. Example: {sheets:[\"A-101\", \"A-102\"], file_name:\"House plans\"}.",
        InputSchema = Schema.Object(
            Schema.Opt("sheets", Schema.Array("Sheet numbers or ids (default: all sheets).", Schema.NameOrId("Sheet."), minItems: 1, maxItems: 200)),
            Schema.Opt("views", Schema.Array("Views to export instead of sheets.", Schema.NameOrId("View."), minItems: 1, maxItems: 200)),
            Schema.Opt("file_name", Schema.String("File name without folder (default: model name + date).", minLength: 1, maxLength: 80)),
            Schema.Opt("combine", Schema.Boolean("One PDF for everything (default true).")),
            Schema.Opt("paper", Schema.String("\"sheet\" or a paper size.", PdfExporter.Papers)),
            Schema.Opt("zoom", Schema.String("With a paper size: fit (default) or 100 (%).", ["fit", "100"])),
            Schema.Opt("color", Schema.String("color (default), grayscale or black_white.", ["color", "grayscale", "black_white"]))),
    };

    private static JsonObject ScaleSchema(string description) => new()
    {
        ["type"] = new JsonArray("string", "number"),
        ["description"] = description + " " + ScaleHelp,
    };

    private static JsonObject ViewItem()
    {
        var sortBy = new JsonObject
        {
            ["type"] = new JsonArray("string", "array"),
            ["items"] = new JsonObject { ["type"] = "string" },
            ["description"] = "schedule: field name(s) to sort by (default Mark for doors / windows, Level then Number for rooms).",
        };
        return Schema.Object(
            Schema.Req("kind", Schema.String("What to make.", ViewFactory.Kinds)),
            Schema.Opt("name", Schema.String("View name (default per kind, e.g. \"GROUND FLOOR PLAN\", \"NORTH ELEVATION\", \"SECTION A-A\").", minLength: 1, maxLength: 200)),
            Schema.Opt("level", Schema.NameOrId("Level (plans, layouts; default the ground level), e.g. \"Level 1\".")),
            Schema.Opt("scale", ScaleSchema("Scale.")),
            Schema.Opt("template", Schema.NameOrId("View template to assign, e.g. \"Architectural Plan\".")),
            Schema.Opt("type", Schema.String("View family type name (e.g. \"Building Elevation\"; callout: \"detail\").", maxLength: 120)),
            Schema.Opt("direction", Schema.String("elevation: which face.", ["north", "south", "east", "west", "all"])),
            Schema.Opt("around", Schema.Point("elevation: centre to place the markers around (default the building's centre).")),
            Schema.Opt("from", Schema.Point("section: start of the section line in plan.")),
            Schema.Opt("to", Schema.Point("section: end of the section line in plan.")),
            Schema.Opt("depth", Schema.Length("section: how far it looks beyond the line.")),
            Schema.Opt("height", Schema.Length("section: top of the view above the ground level.")),
            Schema.Opt("parent", Schema.NameOrId("callout: the view it is drawn in.")),
            Schema.Opt("min", Schema.Point("callout: one corner.")),
            Schema.Opt("max", Schema.Point("callout: the opposite corner.")),
            Schema.Opt("mode", Schema.String("3d: isometric or perspective.", ["isometric", "perspective"])),
            Schema.Opt("category", Schema.String("schedule: doors, windows, rooms, areas, walls, floors, furniture ...", maxLength: 80)),
            Schema.Opt("fields", Schema.Array("schedule: field names in order, e.g. [\"Mark\", \"Type\", \"Width\", \"Height\", \"Count\"].", Schema.String("Field name."), minItems: 1, maxItems: 30)),
            Schema.Opt("sort_by", sortBy),
            Schema.Opt("itemize", Schema.Boolean("schedule: one row per element (default true); false groups equal rows.")),
            Schema.Opt("totals", Schema.Boolean("schedule: total the Area column + grand total (default true for rooms / areas).")),
            Schema.Opt("layout", Schema.String("layout: which layout plan.", ViewFactory.LayoutKinds)),
            Schema.Opt("tag", Schema.Boolean("layout: tag its walls / doors / windows / rooms (default true).")),
            Schema.Opt("scheme", Schema.String("area_plan: area scheme name (default Gross Building).", maxLength: 120)));
    }
}
