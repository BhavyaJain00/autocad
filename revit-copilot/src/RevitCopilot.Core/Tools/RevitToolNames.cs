namespace RevitCopilot.Core.Tools;

/// <summary>
/// Names of the add-in's Revit tools that Core, the MCP bridge and the panel need to know (see docs\DEV-SPEC.md for the
/// full list), and which of them build the model in stages.
/// </summary>
public static class RevitToolNames
{
    /// <summary>Model facts: units, levels, active view, counts, open models.</summary>
    public const string GetModelInfo = "get_model_info";

    /// <summary>Compact element summaries, paged.</summary>
    public const string ListElements = "list_elements";

    /// <summary>One element with its parameters.</summary>
    public const string GetElement = "get_element";

    /// <summary>Family types of a category with their key sizes.</summary>
    public const string ListTypes = "list_types";

    /// <summary>Views and sheets.</summary>
    public const string ListViews = "list_views";

    /// <summary>A picture of a view.</summary>
    public const string CaptureView = "capture_view";

    /// <summary>The user's current selection.</summary>
    public const string GetSelection = "get_selection";

    /// <summary>New elements (levels, walls, doors, windows, floors, rooms, stairs ...).</summary>
    public const string CreateElements = "create_elements";

    /// <summary>Move, copy, rotate, mirror, change type, flip, join ...</summary>
    public const string ModifyElements = "modify_elements";

    /// <summary>Parameter values.</summary>
    public const string SetParameters = "set_parameters";

    /// <summary>New family / system types with sizes.</summary>
    public const string CreateTypes = "create_types";

    /// <summary>Deletes elements (the user approves).</summary>
    public const string DeleteElements = "delete_elements";

    /// <summary>Undoes the copilot's last calls.</summary>
    public const string Undo = "undo";

    /// <summary>Units, levels and types in one step.</summary>
    public const string SetupProject = "setup_project";

    /// <summary>New views.</summary>
    public const string CreateViews = "create_views";

    /// <summary>View name, scale, crop, range, template, visibility.</summary>
    public const string SetViewProperties = "set_view_properties";

    /// <summary>Dimension strings.</summary>
    public const string AddDimensions = "add_dimensions";

    /// <summary>Tags for rooms, doors, windows ...</summary>
    public const string TagElements = "tag_elements";

    /// <summary>Sheets with views.</summary>
    public const string CreateSheets = "create_sheets";

    /// <summary>The missing views and sheets of the drawing set.</summary>
    public const string CreateDrawingSet = "create_drawing_set";

    /// <summary>Loads a family file.</summary>
    public const string LoadFamily = "load_family";

    /// <summary>The services legend with the draft note.</summary>
    public const string PlaceServicesLegend = "place_services_legend";

    /// <summary>Colour presentation settings of a view.</summary>
    public const string SetPresentationStyle = "set_presentation_style";

    /// <summary>A PNG of a view in the exports folder.</summary>
    public const string ExportViewPng = "export_view_png";

    /// <summary>Sheets / views to one PDF (the user approves).</summary>
    public const string ExportPdf = "export_pdf";

    /// <summary>
    /// The tools that build one stage of the model or its drawings (one undo step each, usually with a title): when one
    /// of them fails, the bridge skips the build calls the AI queued behind it, and the panel counts them as the job's
    /// building work.
    /// </summary>
    public static IReadOnlySet<string> BuildTools { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        CreateElements, ModifyElements, SetParameters, CreateTypes, SetupProject, CreateViews, SetViewProperties,
        AddDimensions, TagElements, CreateSheets, CreateDrawingSet, LoadFamily, PlaceServicesLegend, SetPresentationStyle,
    };

    /// <summary>The read tools whose results depend only on the model and their arguments (the bridge caches them per revision).</summary>
    public static IReadOnlySet<string> ModelReadTools { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        GetModelInfo, ListElements, GetElement, ListTypes, ListViews,
    };

    /// <summary>True for a call that builds a stage (<see cref="BuildTools"/>).</summary>
    public static bool IsBuildCall(string? toolName) => toolName is not null && BuildTools.Contains(toolName);
}
