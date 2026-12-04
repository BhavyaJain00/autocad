using Autodesk.Revit.DB;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.Plugin.Tools.Inspect;

/// <summary>
/// Category names between the AI and Revit: friendly snake_case names ("walls", "doors", "plumbing_fixtures"), singular
/// forms ("wall"), Revit's BuiltInCategory names ("OST_Walls") and the category names Revit shows ("Plumbing Fixtures").
/// Some friendly names cover several categories ("columns" = architectural + structural columns).
/// </summary>
public static class InspectCategories
{
    private static readonly (string Name, BuiltInCategory[] Categories)[] Friendly =
    [
        ("walls", [BuiltInCategory.OST_Walls]),
        ("doors", [BuiltInCategory.OST_Doors]),
        ("windows", [BuiltInCategory.OST_Windows]),
        ("floors", [BuiltInCategory.OST_Floors]),
        ("roofs", [BuiltInCategory.OST_Roofs]),
        ("ceilings", [BuiltInCategory.OST_Ceilings]),
        ("rooms", [BuiltInCategory.OST_Rooms]),
        ("stairs", [BuiltInCategory.OST_Stairs]),
        ("railings", [BuiltInCategory.OST_StairsRailing]),
        ("columns", [BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns]),
        ("structural_columns", [BuiltInCategory.OST_StructuralColumns]),
        ("beams", [BuiltInCategory.OST_StructuralFraming]),
        ("structural_framing", [BuiltInCategory.OST_StructuralFraming]),
        ("foundations", [BuiltInCategory.OST_StructuralFoundation]),
        ("furniture", [BuiltInCategory.OST_Furniture, BuiltInCategory.OST_FurnitureSystems]),
        ("casework", [BuiltInCategory.OST_Casework]),
        ("plumbing_fixtures", [BuiltInCategory.OST_PlumbingFixtures]),
        ("plumbing", [BuiltInCategory.OST_PlumbingFixtures, BuiltInCategory.OST_PlumbingEquipment, BuiltInCategory.OST_PipeCurves]),
        ("lighting_fixtures", [BuiltInCategory.OST_LightingFixtures]),
        ("lighting", [BuiltInCategory.OST_LightingFixtures, BuiltInCategory.OST_LightingDevices]),
        ("electrical_fixtures", [BuiltInCategory.OST_ElectricalFixtures]),
        ("electrical_equipment", [BuiltInCategory.OST_ElectricalEquipment]),
        ("electrical", [BuiltInCategory.OST_ElectricalFixtures, BuiltInCategory.OST_ElectricalEquipment, BuiltInCategory.OST_LightingDevices, BuiltInCategory.OST_LightingFixtures]),
        ("mechanical_equipment", [BuiltInCategory.OST_MechanicalEquipment]),
        ("specialty_equipment", [BuiltInCategory.OST_SpecialityEquipment]),
        ("generic_models", [BuiltInCategory.OST_GenericModel]),
        ("curtain_panels", [BuiltInCategory.OST_CurtainWallPanels]),
        ("mullions", [BuiltInCategory.OST_CurtainWallMullions]),
        ("ramps", [BuiltInCategory.OST_Ramps]),
        ("openings", [BuiltInCategory.OST_ShaftOpening, BuiltInCategory.OST_FloorOpening]),
        ("planting", [BuiltInCategory.OST_Planting]),
        ("parking", [BuiltInCategory.OST_Parking]),
        ("site", [BuiltInCategory.OST_Site]),
        ("toposolid", [BuiltInCategory.OST_Toposolid]),
        ("topography", [BuiltInCategory.OST_Topography]),
        ("entourage", [BuiltInCategory.OST_Entourage]),
        ("levels", [BuiltInCategory.OST_Levels]),
        ("grids", [BuiltInCategory.OST_Grids]),
        ("text_notes", [BuiltInCategory.OST_TextNotes]),
        ("text", [BuiltInCategory.OST_TextNotes]),
        ("dimensions", [BuiltInCategory.OST_Dimensions]),
        ("lines", [BuiltInCategory.OST_Lines]),
        ("room_separation_lines", [BuiltInCategory.OST_RoomSeparationLines]),
        ("areas", [BuiltInCategory.OST_Areas]),
        ("room_tags", [BuiltInCategory.OST_RoomTags]),
        ("door_tags", [BuiltInCategory.OST_DoorTags]),
        ("window_tags", [BuiltInCategory.OST_WindowTags]),
        ("detail_items", [BuiltInCategory.OST_DetailComponents]),
        ("views", [BuiltInCategory.OST_Views]),
        ("sheets", [BuiltInCategory.OST_Sheets]),
        ("viewports", [BuiltInCategory.OST_Viewports]),
        ("title_blocks", [BuiltInCategory.OST_TitleBlocks]),
        ("model_groups", [BuiltInCategory.OST_IOSModelGroups]),
    ];

    /// <summary>
    /// The building categories list_elements covers when no category is given, and get_model_info counts: walls, doors,
    /// windows, floors, roofs, ceilings, rooms, stairs, railings, columns, beams, furniture, casework, fixtures, equipment,
    /// generic models, grids, levels, text notes.
    /// </summary>
    public static IReadOnlyList<BuiltInCategory> Main { get; } =
    [
        BuiltInCategory.OST_Walls, BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows, BuiltInCategory.OST_Floors,
        BuiltInCategory.OST_Roofs, BuiltInCategory.OST_Ceilings, BuiltInCategory.OST_Rooms, BuiltInCategory.OST_Stairs,
        BuiltInCategory.OST_StairsRailing, BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns,
        BuiltInCategory.OST_StructuralFraming, BuiltInCategory.OST_StructuralFoundation, BuiltInCategory.OST_Furniture,
        BuiltInCategory.OST_FurnitureSystems, BuiltInCategory.OST_Casework, BuiltInCategory.OST_PlumbingFixtures,
        BuiltInCategory.OST_LightingFixtures, BuiltInCategory.OST_LightingDevices, BuiltInCategory.OST_ElectricalFixtures,
        BuiltInCategory.OST_ElectricalEquipment, BuiltInCategory.OST_MechanicalEquipment, BuiltInCategory.OST_SpecialityEquipment,
        BuiltInCategory.OST_GenericModel, BuiltInCategory.OST_Ramps, BuiltInCategory.OST_ShaftOpening,
        BuiltInCategory.OST_CurtainWallPanels, BuiltInCategory.OST_Planting, BuiltInCategory.OST_Site,
        BuiltInCategory.OST_Grids, BuiltInCategory.OST_Levels, BuiltInCategory.OST_TextNotes, BuiltInCategory.OST_RoomSeparationLines,
    ];

    /// <summary>The friendly names (for tool descriptions and error messages).</summary>
    public static IReadOnlyList<string> FriendlyNames { get; } = [.. Friendly.Select(f => f.Name)];

    /// <summary>A short list of the common friendly names for error messages.</summary>
    public const string CommonNames =
        "walls, doors, windows, floors, roofs, ceilings, rooms, stairs, railings, columns, beams, furniture, casework, " +
        "plumbing_fixtures, lighting_fixtures, electrical_fixtures, generic_models, levels, grids, text_notes, dimensions, " +
        "lines, room_separation_lines, views, sheets";

    /// <summary>
    /// The categories named by <paramref name="text"/>: a friendly name ("walls", "wall", "plumbing fixtures"), a
    /// BuiltInCategory name ("OST_Walls") or a category name Revit shows ("Plumbing Fixtures").
    /// </summary>
    /// <exception cref="ToolException">Unknown category.</exception>
    public static IReadOnlyList<BuiltInCategory> Resolve(Document document, string text)
    {
        if (TryResolve(document, text, out var categories))
        {
            return categories;
        }

        throw new ToolException($"Unknown category '{text}'. Use one of: {CommonNames} (or a Revit name such as \"OST_Walls\" / \"Plumbing Fixtures\").");
    }

    /// <summary>Tries <see cref="Resolve"/>.</summary>
    public static bool TryResolve(Document? document, string? text, out IReadOnlyList<BuiltInCategory> categories)
    {
        categories = [];
        var raw = (text ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            return false;
        }

        var key = raw.ToLowerInvariant().Replace(' ', '_').Replace('-', '_');
        foreach (var candidate in new[] { key, key + "s", key + "es", key.EndsWith('s') ? key[..^1] : key, key.EndsWith("ies", StringComparison.Ordinal) ? key[..^3] + "y" : key, key.EndsWith('y') ? key[..^1] + "ies" : key })
        {
            foreach (var (name, list) in Friendly)
            {
                if (string.Equals(name, candidate, StringComparison.Ordinal))
                {
                    categories = list;
                    return true;
                }
            }
        }

        if (Enum.TryParse<BuiltInCategory>(raw, ignoreCase: true, out var builtIn) && builtIn != BuiltInCategory.INVALID && Enum.IsDefined(builtIn))
        {
            categories = [builtIn];
            return true;
        }

        if (!raw.StartsWith("OST_", StringComparison.OrdinalIgnoreCase) &&
            Enum.TryParse<BuiltInCategory>("OST_" + raw.Replace(" ", string.Empty, StringComparison.Ordinal), ignoreCase: true, out builtIn) &&
            builtIn != BuiltInCategory.INVALID && Enum.IsDefined(builtIn))
        {
            categories = [builtIn];
            return true;
        }

        if (document is not null)
        {
            try
            {
                foreach (Category category in document.Settings.Categories)
                {
                    if (string.Equals(category.Name, raw, StringComparison.OrdinalIgnoreCase) && category.BuiltInCategory != BuiltInCategory.INVALID)
                    {
                        categories = [category.BuiltInCategory];
                        return true;
                    }
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // No category list: the name is unknown.
            }
        }

        return false;
    }

    /// <summary>The built-in category of <paramref name="element"/>, or null (no category, or a user category).</summary>
    public static BuiltInCategory? Of(Element element)
    {
        try
        {
            var category = element?.Category;
            return category is null || category.BuiltInCategory == BuiltInCategory.INVALID ? null : category.BuiltInCategory;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }

    /// <summary>The category name Revit shows ("Walls"), or the element's class name when it has no category.</summary>
    public static string NameOf(Element element)
    {
        try
        {
            return element.Category?.Name is { Length: > 0 } name ? name : element.GetType().Name;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return element.GetType().Name;
        }
    }

    /// <summary>The friendly name of <paramref name="category"/> ("walls"), or its Revit label.</summary>
    public static string FriendlyName(BuiltInCategory category)
    {
        foreach (var (name, list) in Friendly)
        {
            if (list.Length == 1 && list[0] == category)
            {
                return name;
            }
        }

        try
        {
            return LabelUtils.GetLabelFor(category);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return category.ToString();
        }
    }

    /// <summary>True for doors and windows (hosted openings with width, height and sill).</summary>
    public static bool IsDoorOrWindow(Element element) =>
        Of(element) is BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows;
}
