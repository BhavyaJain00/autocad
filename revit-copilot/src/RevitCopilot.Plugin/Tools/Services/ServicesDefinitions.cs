using System.Text.Json.Nodes;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.Plugin.Tools.Services;

/// <summary>
/// What the AI sees of the services and presentation tools: load_family, place_services_legend,
/// set_presentation_style and export_view_png.
/// </summary>
internal static class ServicesDefinitions
{
    /// <summary>Default picture width of export_view_png (pixels).</summary>
    public const int DefaultExportWidth = 2400;

    /// <summary>Smallest picture width.</summary>
    public const int MinExportWidth = 600;

    /// <summary>Largest picture width.</summary>
    public const int MaxExportWidth = 6000;

    /// <summary>Most colour overrides in one call.</summary>
    public const int MaxColors = 30;

    /// <summary>"#RRGGBB".</summary>
    public const string ColorPattern = "^#[0-9A-Fa-f]{6}$";

    /// <summary>load_family.</summary>
    public static ToolDefinition LoadFamilyDefinition() => new()
    {
        Name = RevitToolNames.LoadFamily,
        Title = "Load family",
        Risk = ToolRisk.Write,
        Description =
            "Load a family (.rfa) into the model so its types can be placed with create_elements. search: words of the " +
            "family name or its library folder, e.g. \"Single-Flush\", \"Casement window\", \"Water Closet\", \"Wash Basin\", " +
            "\"Ceiling Fan\", \"Duplex Receptacle\", \"Bed\"; the Revit content library is searched (English-Imperial first, " +
            "then the user's libraries, then English). One clear match is loaded; when several match, nothing is loaded and " +
            "the candidates are returned: call again with the exact name or its path. path: a .rfa file the user gave. A " +
            "family that is already loaded is not loaded again: its types are returned. Returns the family, its category and " +
            "its types (id, name, width x height). Example: {\"search\":\"Single-Flush\"}.",
        InputSchema = Schema.Object(
            Schema.Opt("search", Schema.String("Words of the family name (or folder), e.g. \"Single-Flush\" or \"toilet\".", minLength: 2, maxLength: 120)),
            Schema.Opt("path", Schema.String("Full path of a .rfa file, e.g. \"D:\\\\Office Library\\\\Doors\\\\Flush Door.rfa\".", minLength: 5, maxLength: 400))),
    };

    /// <summary>place_services_legend.</summary>
    public static ToolDefinition PlaceServicesLegendDefinition() => new()
    {
        Name = RevitToolNames.PlaceServicesLegend,
        Title = "Place services legend",
        Risk = ToolRisk.Write,
        Description =
            "Add the legend of an electrical or plumbing layout (one undo step): schedules of the fixtures placed on the " +
            "plan's level, grouped by type with their count (electrical: lighting fixtures, switches, sockets and points, " +
            "distribution boards, data / telephone / communication devices; plumbing: plumbing fixtures and equipment, pipe " +
            "accessories), one schedule per category, plus the note \"DRAFT - TO BE CHECKED BY A QUALIFIED ELECTRICAL " +
            "ENGINEER\" (or PLUMBING ENGINEER). When the plan is on a sheet, the schedules and the note go on that sheet " +
            "(beside the plan, or at the given point); otherwise the note goes in the plan and the schedules stay in the " +
            "project browser for create_sheets. Place the fixtures first. Example: {\"kind\":\"electrical\",\"view\":\"GROUND FLOOR\"}.",
        InputSchema = Schema.Object(
            Schema.Req("kind", Schema.String("electrical or plumbing.", ["electrical", "plumbing"])),
            Schema.Opt("view", Schema.NameOrId("The floor plan (or its sheet) the legend is for (default: the active view).")),
            Schema.Opt("at", Schema.Point("Top-left corner of the first schedule on the sheet, from the sheet's lower-left corner (e.g. \"2'4,1'9\"); without a sheet: where the note goes in the plan (default 5' south of the plot corner)."))),
    };

    /// <summary>set_presentation_style.</summary>
    public static ToolDefinition SetPresentationStyleDefinition() => new()
    {
        Name = RevitToolNames.SetPresentationStyle,
        Title = "Presentation style",
        Risk = ToolRisk.Write,
        Description =
            "Make a view presentation-ready in one undo step: visual_style (realistic, shaded or consistent_colors), edges, " +
            "shadows, the sun direction (\"morning\" = from the east, \"afternoon\" = from the west, or {\"azimuth\": degrees " +
            "clockwise from project north, \"altitude\": degrees above the horizon}), background (white, sky or gradient; 3D " +
            "views, elevations and sections only) and surface colours by category or element ids (solid fill colour " +
            "\"#RRGGBB\" with transparency 0-100, e.g. walls \"#F2E6D0\", roofs \"#A0522D\", glass 60 transparent). What the " +
            "Revit API cannot set (ambient shadows, exposure, rendering) is reported, not faked. Then export_view_png to show " +
            "the user. Example: {\"view\":\"{3D}\",\"visual_style\":\"realistic\",\"shadows\":true,\"sun\":\"afternoon\"," +
            "\"background\":\"sky\",\"colors\":[{\"category\":\"Walls\",\"color\":\"#F2E6D0\"}]}.",
        InputSchema = Schema.Object(
            Schema.Opt("view", Schema.NameOrId("View to style (default: the active view), e.g. \"{3D}\" or \"Elevation: South\".")),
            Schema.Opt("visual_style", Schema.String("Visual style.", ["realistic", "shaded", "consistent_colors"])),
            Schema.Opt("edges", Schema.Boolean("Show edges (realistic and shaded).")),
            Schema.Opt("shadows", Schema.Boolean("Cast shadows.")),
            Schema.Opt("sun", SunSchema()),
            Schema.Opt("background", Schema.String("Background (3D views, elevations, sections).", ["white", "sky", "gradient"])),
            Schema.Opt("colors", Schema.Array(
                "Surface colours.",
                Schema.Object(
                    "One colour: give category or ids.",
                    Schema.Opt("category", Schema.String("Category name, e.g. \"Walls\", \"Floors\", \"Roofs\", \"Windows\", \"Doors\", \"Railings\", \"Planting\", \"Furniture\".", minLength: 2, maxLength: 60)),
                    Schema.Opt("ids", Schema.ElementIds("Elements to colour.", 1, 500)),
                    Schema.Req("color", Schema.String("Colour \"#RRGGBB\".", pattern: ColorPattern)),
                    Schema.Opt("transparency", Schema.Integer("Surface transparency 0 (opaque) to 100.", 0, 100))),
                1,
                MaxColors))),
    };

    /// <summary>export_view_png.</summary>
    public static ToolDefinition ExportViewPngDefinition() => new()
    {
        Name = RevitToolNames.ExportViewPng,
        Title = "Export view as PNG",
        Risk = ToolRisk.Write,
        Description =
            "Save a view (plan, elevation, section, 3D view or sheet) as a PNG picture in Documents\\RevitCopilot Exports\\" +
            "<name>_<date-time>.png (never overwrites) and show it here as a preview. width_px is the picture width (default " +
            "2400). Use it after set_presentation_style for the user's presentation. Returns the file and folder. Example: " +
            "{\"view\":\"{3D}\",\"file_name\":\"Sharma residence 3D\"}.",
        InputSchema = Schema.Object(
            Schema.Opt("view", Schema.NameOrId("View or sheet to export (default: the active view).")),
            Schema.Opt("width_px", Schema.Integer("Picture width in pixels (default 2400).", MinExportWidth, MaxExportWidth)),
            Schema.Opt("file_name", Schema.String("File name without folder or extension (default: the view name).", minLength: 1, maxLength: 60))),
    };

    private static JsonObject SunSchema() => new()
    {
        ["type"] = new JsonArray("string", "object"),
        ["description"] =
            "\"morning\" (sun from the east-south-east, 30 degrees up), \"afternoon\" (from the west-south-west, 35 degrees up), " +
            "or {\"azimuth\": 0-360 degrees clockwise from project north, \"altitude\": 0-90 degrees}.",
        ["properties"] = new JsonObject
        {
            ["azimuth"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 360 },
            ["altitude"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 90 },
        },
    };
}
