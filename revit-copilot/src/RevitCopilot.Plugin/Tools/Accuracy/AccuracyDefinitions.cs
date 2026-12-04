using System.Text.Json.Nodes;
using RevitCopilot.Core.Accuracy;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.Plugin.Tools.Accuracy;

/// <summary>
/// What the AI sees of the Revit accuracy tools: validate_plan (Core's schema and pure checks, Revit wording),
/// check_model (the model on one level against the saved plan) and setup_project (units, levels, types, project
/// information in one undo step).
/// </summary>
internal static class AccuracyDefinitions
{
    /// <summary>check_model.</summary>
    public const string CheckModel = "check_model";

    /// <summary>setup_project.</summary>
    public const string SetupProject = "setup_project";

    /// <summary>Default most findings check_model returns.</summary>
    public const int DefaultMaxFindings = 40;

    /// <summary>The stages check_model knows.</summary>
    public static IReadOnlyList<string> Stages { get; } = ["all", "walls", "rooms", "openings", "stair"];

    /// <summary>validate_plan: Core's definition (schema and checks) with Revit wording.</summary>
    public static ToolDefinition ValidatePlan()
    {
        var core = AccuracyToolDefinitions.ValidatePlanDefinition();
        var schema = (JsonObject)core.InputSchema.DeepClone();
        var properties = Child(schema, "properties");
        if (Child(Child(Child(Child(Child(properties, "plan"), "properties"), "floors"), "items"), "properties") is { } floor &&
            Child(floor, "origin") is { } origin)
        {
            origin["description"] =
                "Leave it out in Revit: every level uses the plot coordinates (plot corner 0,0 = project 0,0). Only for a floor " +
                "built elsewhere in the model: the project point of its plot corner 0,0.";
        }

        if (Child(properties, "save") is { } save)
        {
            save["description"] = "Save the plan for check_model when it has no errors (default true).";
        }

        return core with
        {
            Description =
                "Check a house plan IN NUMBERS before building anything in Revit, like an architect's dimensioned sketch. " +
                "Give the plot, setbacks, building outline and per floor every room (clear size), every wall (centreline + " +
                "thickness), the doors and windows (wall id, offset along the centreline, width) and the stair. Lengths are " +
                "feet-inch strings (\"11'4\", \"30'\", \"9\" = 9 inches; bare numbers are inches); points are \"x,y\" strings with " +
                "the plot's south-west corner at 0,0, +Y north: the same coordinates you then use in Revit (project 0,0 = " +
                "plot corner, on every level). Checks: rooms fill the floor with no gap or overlap (rooms + walls = outline), " +
                "minimum clear sizes and proportions (typical Indian residential sizes changed by the user's rules; never a " +
                "bylaw check), every room reachable through doors, doors not clashing with walls, each other or the stair and " +
                "swinging into rooms with the hinge near a corner, outside windows for habitable rooms (1/10-1/8 of the floor " +
                "area) and ventilation for toilets and kitchens, stair riser/tread/width/fit and risers x riser = floor height, " +
                "upper floors stacked (stair, wet areas, outer walls), whole-inch sizes, setbacks and areas; Vastu hints only " +
                "when asked. Returns errors, warnings, hints, a dimension schedule (sizes, areas, opening jambs, hinge points, " +
                "dimension chains along the south and west walls) and a Markdown summary for the user. Fix every error and " +
                "call it again until there are none, then show the summary and ask \"Shall I build this?\". The last plan " +
                "without errors is saved for this model: build exactly these numbers (walls by these centrelines and " +
                "thicknesses, doors and windows in their walls at the planned jambs, a named room in every space) and run " +
                "check_model after each stage.",
            InputSchema = schema,
        };
    }

    /// <summary>check_model: compares one level of the model with the saved plan.</summary>
    public static ToolDefinition CheckModelDefinition() => new()
    {
        Name = CheckModel,
        Title = "Check model",
        Risk = ToolRisk.Read,
        Description =
            "Compare what is built on one level with the last plan validate_plan saved for this model (plan 0,0 = project " +
            "0,0 unless origin is given). Reports errors / warnings / hints, each with its location in feet-inches and a " +
            "concrete fix: walls (missing, extra, off the planned centreline, wrong thickness, gaps at junctions); rooms " +
            "(missing, unnamed, not enclosed, clear size against the plan within 1/2\"); doors and windows (missing or extra, " +
            "widths, positions within 1\", the door swing side and hinge when the family draws a swing arc in the level's " +
            "floor plan); the stair (present, risers x riser = floor-to-floor height, position). Run it after each stage " +
            "(stage \"walls\" after the walls, \"rooms\" after the rooms, \"openings\" after doors and windows, \"stair\" after " +
            "the stair, \"all\" at the end) and fix every error before going on. Read-only. Example: {\"floor\":\"First floor\"," +
            "\"stage\":\"walls\"}.",
        InputSchema = Schema.Object(
            Schema.Opt("floor", Schema.String("Plan floor name, or its number (1 = ground floor; default: the level's floor, else 1).", minLength: 1, maxLength: 40)),
            Schema.Opt("level", Schema.NameOrId("Revit level to check (default: the level named like the floor, else the floor's storey in elevation order).")),
            Schema.Opt("stage", Schema.String("Which checks (default all).", Stages)),
            Schema.Opt("origin", Schema.String("Project point of the plan's plot corner 0,0 (default \"0,0\"), e.g. \"60',0\".", minLength: 3, maxLength: 40)),
            Schema.Opt("max_findings", Schema.Integer("Most findings returned (default 40).", 5, 200))),
    };

    /// <summary>setup_project: units, levels, types and project information in one undo step.</summary>
    public static ToolDefinition SetupProjectDefinition() => new()
    {
        Name = SetupProject,
        Title = "Set up project",
        Risk = ToolRisk.Write,
        Description =
            "Set up a new Indian residential project in ONE undo step, before building: project units (feet and fractional " +
            "inches to 1/2\", areas in sq ft; or millimetres), levels at the right elevations (GROUND FLOOR at the plinth, " +
            "one level per storey at floor_height, TERRACE on top, plus GROUND LEVEL at 0 and PARAPET above the terrace; the " +
            "template's Level 1 / Level 2 are renamed and reused, never duplicated) with their floor plans (and ceiling plans " +
            "for the floors), the wall types Brick - 9\" (exterior) and Brick - 4 1/2\" (interior) with a brick material, the " +
            "floor type RCC Slab - 5\", door types MD 3'6\" x 7' (main), D 3' x 7' (rooms), D1 2'6\" x 7' (toilets) and window " +
            "types W1 4' x 4', W2 5' x 4', KW 3' x 3' (kitchen), V 2' x 1'6\" (ventilator, sill 5'6\") duplicated from the " +
            "loaded door and window families (loaded from the Revit library when none is loaded), and the project " +
            "information. Existing levels, types and views with these names are reused, not duplicated. Example for a G+1 " +
            "house: {\"floors\":2,\"project_info\":{\"name\":\"Residence for Mr. R. Sharma\",\"client\":\"Mr. R. Sharma\"}}. " +
            "Returns everything created, reused or skipped (with the reason).",
        InputSchema = Schema.Object(
            Schema.Opt("units", Schema.String("Project units (default feet_inches: feet and fractional inches to 1/2\", areas in sq ft; millimetres: mm and square metres).", ["feet_inches", "millimetres"])),
            Schema.Opt("floors", Schema.Integer("Storeys including the ground floor: 1 = G, 2 = G+1 (default), 3 = G+2.", 1, 5)),
            Schema.Opt("floor_height", Schema.Length("Floor-to-floor height (default 10'6\").")),
            Schema.Opt("plinth", Schema.Length("Ground floor level above natural ground (default 1'6\"; a GROUND LEVEL level is made at 0 when it is more than 0).")),
            Schema.Opt("parapet", Schema.Length("Terrace parapet height (default 3'; a PARAPET level is made above the terrace; 0 = none).")),
            Schema.Opt("level_names", Schema.Array("Level names, ground floor first, the terrace last (default GROUND FLOOR, FIRST FLOOR, SECOND FLOOR ..., TERRACE).", Schema.String("Level name.", minLength: 1, maxLength: 60), 1, 7)),
            Schema.Opt("wall_types", Schema.Boolean("Create the wall types Brick - 9\" and Brick - 4 1/2\" and the floor type RCC Slab - 5\" (default true).")),
            Schema.Opt("door_window_types", Schema.Boolean("Create the door types MD, D, D1 and window types W1, W2, KW, V (default true).")),
            Schema.Opt("project_info", Schema.Object(
                "Project information shown in the title blocks.",
                Schema.Opt("name", Schema.String("Project name.", minLength: 1, maxLength: 200)),
                Schema.Opt("number", Schema.String("Project number.", minLength: 1, maxLength: 60)),
                Schema.Opt("client", Schema.String("Client (owner) name.", minLength: 1, maxLength: 200)),
                Schema.Opt("address", Schema.String("Site address.", minLength: 1, maxLength: 400))))),
    };

    private static JsonObject? Child(JsonObject? parent, string name) => parent?[name] as JsonObject;
}
