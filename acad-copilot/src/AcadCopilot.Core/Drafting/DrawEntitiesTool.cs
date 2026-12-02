using System.Text.Json.Nodes;
using AcadCopilot.Core.Tools;

namespace AcadCopilot.Core.Drafting;

/// <summary>
/// Definition (name, strict schema, description written for the LLM) and limits of draw_entities: new lines,
/// polylines, rectangles, circles, arcs, text, mtext, dimensions, hatches and block inserts created directly through the
/// AutoCAD API in one transaction (one undo step), instead of typing commands with run_commands. The arguments are read
/// and checked by <see cref="DrawEntitiesRequest.TryParse"/>; the plug-in only creates what passed.
/// </summary>
public static class DrawEntitiesTool
{
    /// <summary>Tool name.</summary>
    public const string Name = "draw_entities";

    /// <summary>Most items in one call.</summary>
    public const int MaxItems = 500;

    /// <summary>Most points of one polyline or hatch boundary.</summary>
    public const int MaxPoints = 1000;

    /// <summary>Most vertices over all items of one call.</summary>
    public const int MaxTotalPoints = 20000;

    /// <summary>Longest single-line text.</summary>
    public const int MaxTextLength = 500;

    /// <summary>Longest multi-line text.</summary>
    public const int MaxMTextLength = 5000;

    /// <summary>Longest dimension text override.</summary>
    public const int MaxDimensionTextLength = 200;

    /// <summary>Most attribute values of one insert.</summary>
    public const int MaxAttributes = 50;

    /// <summary>Calls with at least this many items get an automatic checkpoint unless autoCheckpoint is false.</summary>
    public const int AutoCheckpointMinItems = 50;

    /// <summary>The item types, as written in the "type" field.</summary>
    public static IReadOnlyList<string> Types { get; } =
        ["line", "polyline", "rectangle", "circle", "arc", "text", "mtext", "dimension", "aligned_dimension", "hatch", "insert"];

    /// <summary>True for the tools that draw in a call that is one undo step the undo tool can take back (run_commands, draw_entities).</summary>
    public static bool IsDrawingCall(string? toolName) => toolName is DraftingTools.RunCommands or Name;

    /// <summary>The draw_entities definition (Risk Write: it only adds objects, no approval).</summary>
    public static ToolDefinition Definition() => new()
    {
        Name = Name,
        Title = "Draw objects",
        Risk = ToolRisk.Write,
        Description = Description,
        InputSchema = Schema.Object(
            Schema.Req("title", Schema.String(
                "Short name of this batch, shown in the panel and the log (\"Outer walls\", \"Room labels\").",
                minLength: 1,
                maxLength: DraftingLimits.MaxTitleLength)),
            Schema.Req("items", Schema.Array(
                $"The objects to create, in order (1-{MaxItems}). Batch a whole stage into one call.",
                ItemSchema(),
                minItems: 1,
                maxItems: MaxItems)),
            Schema.Opt("origin", PointSchema("Optional base point added to every absolute point of every item (not to relative @ points), so a floor drawn from 0,0 can be placed anywhere. Default 0,0.")),
            Schema.Opt("layer", Schema.String("Default layer for items without their own layer (created if missing). Default: the current layer.", maxLength: 255)),
            Schema.Opt("autoCheckpoint", Schema.Boolean(
                $"Create a checkpoint (restore_checkpoint can go back to it) before drawing. Default: true for calls with {AutoCheckpointMinItems} or more items, false otherwise."))),
    };

    /// <summary>The description the LLM reads (exposed for tests and docs).</summary>
    public const string Description =
        "Create NEW drawing objects directly through AutoCAD's API, all in one step: lines, polylines, rectangles, circles, arcs, " +
        "single-line text, multi-line text, linear and aligned dimensions, hatches and block inserts. Far faster than typing commands " +
        "(hundreds of objects in about a second), exact, and nothing can get stuck at a prompt. Use it for all new geometry, text, " +
        "dimensions, hatches and inserts. Use run_commands to change existing objects (OFFSET, TRIM, EXTEND, FILLET, BREAK, MIRROR, " +
        "ARRAY, MOVE, COPY, ROTATE, ERASE, STRETCH) and for settings (SETVAR, -LAYER, -DIMSTYLE, ZOOM).\n" +
        "ALL OR NOTHING: every item is checked first; if any item is wrong nothing is drawn and each error names the item index and the fix. " +
        "The call is ONE undo step (the undo tool takes it back). Objects go into model space, in World coordinates.\n" +
        "COORDINATES: a point is \"x,y\" text like run_commands inputs: numbers in drawing units, or feet-inches when the drawing has a scale " +
        "(\"12'6,30'\", \"7'1.5,0\", \"150,360\"); relative \"@dx,dy\" or \"@dist<angle\" from the previous point of the same item; or [x, y]. " +
        "Lengths (radius, height, width) are numbers in drawing units or feet-inch text (\"9\", \"4'6\\\"\", \"4-1/2\"). Angles are degrees, " +
        "counter-clockwise from +X. origin shifts every absolute point. layer is the default layer of items without one.\n" +
        "ITEMS (type and its fields; any item may also have layer, color (ACI 1-255, \"bylayer\" or \"r,g,b\") and linetype (a loaded one)):\n" +
        "- line: from, to\n" +
        "- polyline: points (2 or more), closed, width (constant line width)\n" +
        "- rectangle: corner1, corner2 (opposite corners), width\n" +
        "- circle: center, radius\n" +
        "- arc: center, radius, startAngle, endAngle (counter-clockwise from start to end); or start, mid, end (three points on the arc)\n" +
        "- text: at, text, height, justify (left, center, right, middle, tl, tc, tr, ml, mc, mr, bl, bc, br; default left = baseline left), rotation, style\n" +
        "- mtext: at, text (\\P or a line break starts a new line), height, width (wrap width; 0 = none), justify (default tl), rotation, style\n" +
        "- dimension (linear): from, to, dimLine (a point on the dimension line; @ is relative to to), rotation (0 = horizontal, 90 = vertical; " +
        "default: the longer direction of from-to), text (override; \"<>\" = the measured value)\n" +
        "- aligned_dimension: from, to, dimLine, text\n" +
        "- hatch: points (closed boundary, 3 or more), pattern (default SOLID; ANSI31, AR-CONC, EARTH, AR-SAND...), scale, angle; hatches go behind other objects\n" +
        "- insert: name (a block defined in the drawing; insert_symbol_library loads the services symbols), at, scale, rotation, attributes [{tag, value}]\n" +
        "Missing layers are created (the standard A-* and services layers with their colours, linetypes and lineweights). Text height " +
        "defaults to the style's fixed height or TEXTSIZE; dimensions use the current dimension style.\n" +
        "RETURNS the handle of every item (handles[i] = items[i]), counts by type, layers used and created, the extents, and warnings.\n" +
        "EXAMPLE (architectural units, 1 unit = 1 inch): {\"title\":\"Bedroom\",\"layer\":\"A-WALL\",\"items\":[" +
        "{\"type\":\"polyline\",\"points\":[\"0,0\",\"@12',0\",\"@0,10'\",\"@-12',0\"],\"closed\":true}," +
        "{\"type\":\"text\",\"at\":\"6',5'\",\"text\":\"BED ROOM\",\"height\":9,\"justify\":\"mc\",\"layer\":\"A-ANNO-TEXT\"}," +
        "{\"type\":\"dimension\",\"from\":\"0,0\",\"to\":\"12',0\",\"dimLine\":\"0,-3'6\",\"layer\":\"A-ANNO-DIMS\"}]}";

    // One item: a flat object whose "type" says which of the other fields are used (see the description).
    private static JsonObject ItemSchema() => Schema.Object(
        "One object. type decides which fields are used; fields another type uses are ignored with a warning.",
        Schema.Req("type", Schema.String("What to create.", Types)),
        Schema.Opt("from", PointSchema("line, dimension, aligned_dimension: first point.")),
        Schema.Opt("to", PointSchema("line, dimension, aligned_dimension: second point (@ = relative to from).")),
        Schema.Opt("points", Schema.Array(
            "polyline: vertices in order; hatch: the closed boundary (do not repeat the first point).",
            PointSchema("A vertex (@ = relative to the previous vertex)."),
            minItems: 2,
            maxItems: MaxPoints)),
        Schema.Opt("closed", Schema.Boolean("polyline: close it back to the first point (default false).")),
        Schema.Opt("corner1", PointSchema("rectangle: a corner.")),
        Schema.Opt("corner2", PointSchema("rectangle: the opposite corner (@ = relative to corner1).")),
        Schema.Opt("center", PointSchema("circle, arc: centre point.")),
        Schema.Opt("radius", LengthSchema("circle, arc: radius.")),
        Schema.Opt("startAngle", AngleSchema("arc: start angle in degrees (counter-clockwise from +X).")),
        Schema.Opt("endAngle", AngleSchema("arc: end angle in degrees; the arc runs counter-clockwise from startAngle to endAngle.")),
        Schema.Opt("start", PointSchema("arc (3-point form): start point.")),
        Schema.Opt("mid", PointSchema("arc (3-point form): any point on the arc between start and end.")),
        Schema.Opt("end", PointSchema("arc (3-point form): end point.")),
        Schema.Opt("at", PointSchema("text, mtext: insertion point (where justify applies); insert: the block's base point.")),
        Schema.Opt("text", Schema.String("text, mtext: the words; dimension: text override (\"<>\" = measured value).", maxLength: MaxMTextLength)),
        Schema.Opt("height", LengthSchema("text, mtext: text height.")),
        Schema.Opt("width", LengthSchema("polyline, rectangle: constant line width; mtext: wrapping width (0 = no wrapping).")),
        Schema.Opt("rotation", AngleSchema("text, mtext, insert: rotation in degrees; dimension: 0 = horizontal, 90 = vertical.")),
        Schema.Opt("justify", Schema.String("text, mtext: left, center, right, middle, tl, tc, tr, ml, mc, mr, bl, bc, br.", maxLength: 16)),
        Schema.Opt("style", Schema.String("text, mtext: text style name (default: the current style).", maxLength: 255)),
        Schema.Opt("dimLine", PointSchema("dimension, aligned_dimension: a point the dimension line passes through (@ = relative to to).")),
        Schema.Opt("pattern", Schema.String("hatch: pattern name (default SOLID).", maxLength: 64)),
        Schema.Opt("scale", NumberSchema("hatch: pattern scale; insert: uniform scale (default 1).")),
        Schema.Opt("angle", AngleSchema("hatch: pattern angle in degrees (default 0).")),
        Schema.Opt("name", Schema.String("insert: block name (must be defined in the drawing).", maxLength: 255)),
        Schema.Opt("attributes", Schema.Array(
            "insert: attribute values by tag; tags left out keep their default.",
            Schema.Object(
                Schema.Req("tag", Schema.String("Attribute tag.", minLength: 1, maxLength: 255)),
                Schema.Req("value", Schema.String("Value.", maxLength: MaxTextLength))),
            maxItems: MaxAttributes)),
        Schema.Opt("layer", Schema.String("Layer (created if missing). Default: the call's layer, else the current layer.", maxLength: 255)),
        Schema.Opt("color", new JsonObject
        {
            ["type"] = new JsonArray("integer", "string"),
            ["description"] = "AutoCAD Color Index 1-255, \"bylayer\" (default), \"byblock\", or a true colour \"r,g,b\".",
        }),
        Schema.Opt("linetype", Schema.String("Linetype name (must be loaded), \"bylayer\" (default) or \"byblock\".", maxLength: 255)));

    // A point: "x,y" text (feet-inches allowed, @ relative, polar) or [x, y].
    private static JsonObject PointSchema(string description) => new()
    {
        ["type"] = new JsonArray("string", "array"),
        ["description"] = description + " \"x,y\" text (\"12'6,30'\", \"150,360\", \"@dx,dy\", \"@dist<angle\") or [x, y].",
        ["items"] = new JsonObject { ["type"] = new JsonArray("number", "string") },
        ["minItems"] = 2,
        ["maxItems"] = 2,
    };

    // A length: a number in drawing units or feet-inch text.
    private static JsonObject LengthSchema(string description) => new()
    {
        ["type"] = new JsonArray("string", "number"),
        ["description"] = description + " A number in drawing units or feet-inch text (\"9\", \"4'6\", \"4-1/2\").",
    };

    private static JsonObject AngleSchema(string description) => new()
    {
        ["type"] = new JsonArray("number", "string"),
        ["description"] = description,
    };

    private static JsonObject NumberSchema(string description) => new()
    {
        ["type"] = new JsonArray("number", "string"),
        ["description"] = description,
    };
}
