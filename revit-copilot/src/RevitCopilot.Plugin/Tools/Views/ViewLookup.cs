using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitCopilot.Core.Json;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.Plugin.Tools.Views;

/// <summary>
/// Finds what the views and sheets tools work with: views (by id, name, "Floor Plan: Level 1" or sheet number), levels,
/// view family types, view templates, title blocks, categories ("doors", "Furniture", "OST_Doors"), the building's
/// extents, and describes views for results. API context only.
/// </summary>
internal static class ViewLookup
{
    /// <summary>Category aliases the AI may use (plural snake_case), mapped to BuiltInCategory names.</summary>
    private static readonly Dictionary<string, string[]> CategoryAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["walls"] = ["OST_Walls"],
        ["doors"] = ["OST_Doors"],
        ["windows"] = ["OST_Windows"],
        ["rooms"] = ["OST_Rooms"],
        ["areas"] = ["OST_Areas"],
        ["floors"] = ["OST_Floors"],
        ["ceilings"] = ["OST_Ceilings"],
        ["roofs"] = ["OST_Roofs"],
        ["stairs"] = ["OST_Stairs"],
        ["railings"] = ["OST_StairsRailing"],
        ["columns"] = ["OST_Columns"],
        ["structural_columns"] = ["OST_StructuralColumns"],
        ["beams"] = ["OST_StructuralFraming"],
        ["structural_framing"] = ["OST_StructuralFraming"],
        ["furniture"] = ["OST_Furniture"],
        ["furniture_systems"] = ["OST_FurnitureSystems"],
        ["casework"] = ["OST_Casework"],
        ["plumbing_fixtures"] = ["OST_PlumbingFixtures"],
        ["plumbing"] = ["OST_PlumbingFixtures"],
        ["lighting_fixtures"] = ["OST_LightingFixtures"],
        ["lights"] = ["OST_LightingFixtures"],
        ["electrical_fixtures"] = ["OST_ElectricalFixtures"],
        ["electrical_equipment"] = ["OST_ElectricalEquipment"],
        ["generic_models"] = ["OST_GenericModel"],
        ["specialty_equipment"] = ["OST_SpecialityEquipment"],
        ["planting"] = ["OST_Planting"],
        ["entourage"] = ["OST_Entourage"],
        ["parking"] = ["OST_Parking"],
        ["topography"] = ["OST_Toposolid", "OST_Topography"],
        ["toposolid"] = ["OST_Toposolid"],
        ["site"] = ["OST_Site"],
        ["property_lines"] = ["OST_SiteProperty"],
        ["hardscape"] = ["OST_Hardscape"],
        ["roads"] = ["OST_Roads"],
        ["grids"] = ["OST_Grids"],
        ["levels"] = ["OST_Levels"],
        ["dimensions"] = ["OST_Dimensions"],
        ["text"] = ["OST_TextNotes"],
        ["text_notes"] = ["OST_TextNotes"],
        ["lines"] = ["OST_Lines"],
        ["room_separation_lines"] = ["OST_RoomSeparationLines"],
        ["detail_items"] = ["OST_DetailComponents"],
        ["mass"] = ["OST_Mass"],
        ["shaft_openings"] = ["OST_ShaftOpening"],
        ["curtain_panels"] = ["OST_CurtainWallPanels"],
        ["mullions"] = ["OST_CurtainWallMullions"],
        ["sections"] = ["OST_Sections"],
        ["elevations"] = ["OST_Elev"],
        ["elevation_marks"] = ["OST_ElevationMarks"],
        ["callouts"] = ["OST_Callouts"],
        ["door_tags"] = ["OST_DoorTags"],
        ["window_tags"] = ["OST_WindowTags"],
        ["room_tags"] = ["OST_RoomTags"],
        ["wall_tags"] = ["OST_WallTags"],
        ["furniture_tags"] = ["OST_FurnitureTags"],
        ["area_tags"] = ["OST_AreaTags"],
        ["spot_elevations"] = ["OST_SpotElevations"],
        ["generic_annotations"] = ["OST_GenericAnnotation"],
    };

    /// <summary>The words the AI may use for categories (for descriptions).</summary>
    public static string CategoryWords => "walls, doors, windows, rooms, floors, ceilings, roofs, stairs, railings, columns, furniture, casework, plumbing_fixtures, lighting_fixtures, electrical_fixtures, generic_models, planting, topography, property_lines, grids, dimensions, text, door_tags, window_tags, room_tags (or any Revit category name such as \"Plumbing Fixtures\")";

    /// <summary>True for the exceptions the Revit API throws for bad input or a state that forbids the call.</summary>
    public static bool IsRevitError(Exception ex) =>
        ex is Autodesk.Revit.Exceptions.ApplicationException or System.ArgumentException or System.InvalidOperationException;

    /// <summary>All views that are not templates (sheets included).</summary>
    public static IEnumerable<View> AllViews(Document doc) =>
        new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate && v.ViewType != ViewType.Internal && v.ViewType != ViewType.ProjectBrowser && v.ViewType != ViewType.SystemBrowser && v.ViewType != ViewType.Undefined);

    /// <summary>All sheets (not placeholders), by number.</summary>
    public static List<ViewSheet> Sheets(Document doc) =>
        [.. new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Where(s => !s.IsTemplate && !s.IsPlaceholder).OrderBy(s => s.SheetNumber, StringComparer.OrdinalIgnoreCase)];

    /// <summary>Names already used by views of <paramref name="type"/> (case-insensitive set).</summary>
    public static HashSet<string> TakenNames(Document doc, ViewType type) =>
        new(AllViews(doc).Where(v => v.ViewType == type).Select(v => v.Name), StringComparer.OrdinalIgnoreCase);

    /// <summary>Gives <paramref name="view"/> a unique, valid name (" (2)" ... added when taken).</summary>
    public static string Rename(View view, string? wanted)
    {
        if (string.IsNullOrWhiteSpace(wanted))
        {
            return view.Name;
        }

        var clean = ViewText.CleanName(wanted);
        if (string.Equals(view.Name, clean, StringComparison.Ordinal))
        {
            return clean;
        }

        var taken = TakenNames(view.Document, view.ViewType);
        taken.Remove(view.Name);
        var name = ViewText.Unique(clean, taken);
        try
        {
            view.Name = name;
        }
        catch (Exception ex) when (IsRevitError(ex))
        {
            throw new ToolException($"Revit refused the view name '{name}': {ex.Message}");
        }

        return name;
    }

    /// <summary>The friendly type of a view: floor_plan, ceiling_plan, elevation, section, 3d, drafting, schedule, sheet, legend, detail, area_plan.</summary>
    public static string Kind(View view) => view.ViewType switch
    {
        ViewType.FloorPlan => "floor_plan",
        ViewType.CeilingPlan => "ceiling_plan",
        ViewType.EngineeringPlan => "structural_plan",
        ViewType.AreaPlan => "area_plan",
        ViewType.Elevation => "elevation",
        ViewType.Section => "section",
        ViewType.Detail => "detail",
        ViewType.ThreeD => "3d",
        ViewType.DraftingView => "drafting",
        ViewType.Schedule or ViewType.ColumnSchedule or ViewType.PanelSchedule => "schedule",
        ViewType.DrawingSheet => "sheet",
        ViewType.Legend => "legend",
        _ => view.ViewType.ToString().ToLowerInvariant(),
    };

    /// <summary>The prefix of "Floor Plan: Level 1".</summary>
    public static string TypeLabel(ViewType type) => type switch
    {
        ViewType.FloorPlan => "Floor Plan",
        ViewType.CeilingPlan => "Ceiling Plan",
        ViewType.EngineeringPlan => "Structural Plan",
        ViewType.AreaPlan => "Area Plan",
        ViewType.Elevation => "Elevation",
        ViewType.Section => "Section",
        ViewType.Detail => "Detail View",
        ViewType.ThreeD => "3D View",
        ViewType.DraftingView => "Drafting View",
        ViewType.Schedule => "Schedule",
        ViewType.DrawingSheet => "Sheet",
        ViewType.Legend => "Legend",
        _ => type.ToString(),
    };

    /// <summary>
    /// The view given by id, name (case-insensitive; a floor plan wins over a ceiling plan of the same name),
    /// "Floor Plan: Level 1", or a sheet number ("A-101").
    /// </summary>
    /// <exception cref="ToolException">No such view (the message lists similar names).</exception>
    public static View FindView(Document doc, JsonNode? node, string what = "view")
    {
        var isId = RevitIds.TryParse(node, out var id);
        if (isId && doc.GetElement(id) is View { IsTemplate: false } byId)
        {
            return byId;
        }

        var text = CopilotJson.TryGetString(node)?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            throw isId
                ? new ToolException($"{what}: element {id.Value} is not a view. Use list_views for view names and ids.")
                : new ToolException($"{what}: give a view name (e.g. \"Level 1\", \"Floor Plan: Level 1\", \"South\") or id.");
        }

        return TryFindView(doc, text) ?? throw NotFound(doc, text, what);
    }

    /// <summary>The view for <paramref name="text"/> (see <see cref="FindView"/>) or null.</summary>
    public static View? TryFindView(Document doc, string text)
    {
        var views = AllViews(doc).ToList();
        var exact = views.Where(v => string.Equals(v.Name, text, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 0)
        {
            return exact.OrderBy(v => Preference(v.ViewType)).First();
        }

        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon > 0)
        {
            var label = text[..colon].Trim();
            var name = text[(colon + 1)..].Trim();
            var typed = views.FirstOrDefault(v =>
                string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(TypeLabel(v.ViewType), label, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(Kind(v).Replace('_', ' '), label, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(v.ViewType.ToString(), label.Replace(" ", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase)));
            if (typed is not null)
            {
                return typed;
            }
        }

        var sheets = views.OfType<ViewSheet>().ToList();
        var sheet = sheets.FirstOrDefault(s => string.Equals(s.SheetNumber, text, StringComparison.OrdinalIgnoreCase))
            ?? sheets.FirstOrDefault(s => string.Equals(s.SheetNumber + " - " + s.Name, text, StringComparison.OrdinalIgnoreCase))
            ?? sheets.FirstOrDefault(s => string.Equals(s.SheetNumber + " " + s.Name, text, StringComparison.OrdinalIgnoreCase));
        return sheet;
    }

    /// <summary>The view argument, or the active view of the chat's model when it is absent.</summary>
    /// <exception cref="ToolException">No view given and the chat's model is not the active one.</exception>
    public static View ViewOrActive(UIApplication app, Document doc, JsonNode? node, string what = "view")
    {
        if (node is not null)
        {
            return FindView(doc, node, what);
        }

        if (app.ActiveUIDocument is { } active && active.Document.Equals(doc) && active.ActiveView is { } view)
        {
            return view;
        }

        throw new ToolException($"No {what} given and this chat's model is not the active one in Revit: give the view name or id (list_views).");
    }

    /// <summary>The sheet given by number ("A-101"), name or id.</summary>
    public static ViewSheet FindSheet(Document doc, JsonNode? node, string what = "sheet")
    {
        if (RevitIds.TryParse(node, out var id) && doc.GetElement(id) is ViewSheet byId)
        {
            return byId;
        }

        var text = CopilotJson.TryGetString(node)?.Trim() ?? node?.ToJsonString() ?? string.Empty;
        var sheets = Sheets(doc);
        return sheets.FirstOrDefault(s => string.Equals(s.SheetNumber, text, StringComparison.OrdinalIgnoreCase))
            ?? sheets.FirstOrDefault(s => string.Equals(s.Name, text, StringComparison.OrdinalIgnoreCase))
            ?? sheets.FirstOrDefault(s => string.Equals(s.SheetNumber + " - " + s.Name, text, StringComparison.OrdinalIgnoreCase))
            ?? throw new ToolException($"{what}: no sheet '{text}'. Sheets: " +
                (sheets.Count == 0 ? "none yet (create_sheets)." : string.Join(", ", sheets.Take(30).Select(s => s.SheetNumber + " " + s.Name)) + "."));
    }

    /// <summary>Levels by elevation.</summary>
    public static List<Level> Levels(Document doc) =>
        [.. new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation)];

    /// <summary>The level by name (case-insensitive) or id.</summary>
    public static Level FindLevel(Document doc, JsonNode? node, string what = "level")
    {
        var levels = Levels(doc);
        if (RevitIds.TryParse(node, out var id) && doc.GetElement(id) is Level byId)
        {
            return byId;
        }

        var text = CopilotJson.TryGetString(node)?.Trim() ?? string.Empty;
        return levels.FirstOrDefault(l => string.Equals(l.Name, text, StringComparison.OrdinalIgnoreCase))
            ?? throw new ToolException($"{what}: no level '{text}'. Levels: {(levels.Count == 0 ? "none (create one with create_elements)" : string.Join(", ", levels.Select(l => $"{l.Name} ({RevitUnits.FeetInchText(l.Elevation)})")))}.");
    }

    /// <summary>
    /// The ground level: the level nearest to elevation 0 among those at or above -2'; else the lowest. Null when the
    /// model has no levels.
    /// </summary>
    public static Level? GroundLevel(Document doc)
    {
        var levels = Levels(doc);
        return levels.Where(l => l.Elevation >= -2.0).OrderBy(l => Math.Abs(l.Elevation)).FirstOrDefault() ?? levels.FirstOrDefault();
    }

    /// <summary>The floor name of a level for titles ("GROUND FLOOR", "FIRST FLOOR" ...).</summary>
    public static string FloorName(Document doc, Level level)
    {
        var levels = Levels(doc);
        var ground = GroundLevel(doc);
        var groundIndex = ground is null ? 0 : levels.FindIndex(l => l.Id == ground.Id);
        var index = levels.FindIndex(l => l.Id == level.Id) - groundIndex;
        return ViewText.FloorName(level.Name, index);
    }

    /// <summary>
    /// The view family type of <paramref name="family"/>: by name when given (case-insensitive), else the model's default
    /// for that family, else the first one.
    /// </summary>
    /// <exception cref="ToolException">The model has no such type.</exception>
    public static ViewFamilyType ViewFamilyType(Document doc, ViewFamily family, string? name = null)
    {
        var types = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().Where(t => t.ViewFamily == family).ToList();
        if (types.Count == 0)
        {
            throw new ToolException($"This model has no {family} view type; Revit cannot create that kind of view here.");
        }

        if (!string.IsNullOrWhiteSpace(name))
        {
            return types.FirstOrDefault(t => string.Equals(t.Name, name.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new ToolException($"No {family} view type '{name}'. Types: {string.Join(", ", types.Select(t => t.Name))}.");
        }

        ElementTypeGroup? group = family switch
        {
            ViewFamily.FloorPlan => ElementTypeGroup.ViewTypeFloorPlan,
            ViewFamily.CeilingPlan => ElementTypeGroup.ViewTypeCeilingPlan,
            ViewFamily.Elevation => ElementTypeGroup.ViewTypeElevation,
            ViewFamily.Section => ElementTypeGroup.ViewTypeSection,
            ViewFamily.ThreeDimensional => ElementTypeGroup.ViewType3D,
            ViewFamily.Drafting => ElementTypeGroup.ViewTypeDrafting,
            ViewFamily.Detail => ElementTypeGroup.ViewTypeDetailView,
            _ => null,
        };
        if (group is { } g)
        {
            try
            {
                var id = doc.GetDefaultElementTypeId(g);
                if (id != ElementId.InvalidElementId && types.FirstOrDefault(t => t.Id == id) is { } preferred)
                {
                    return preferred;
                }
            }
            catch (Exception ex) when (IsRevitError(ex))
            {
                // No default: use the first type below.
            }
        }

        // Elevations: "Building Elevation" rather than "Interior Elevation".
        return types.OrderBy(t => t.Name.Contains("interior", StringComparison.OrdinalIgnoreCase) ? 1 : 0).First();
    }

    /// <summary>The view template by name or id; null for "none" / "" (= remove the template).</summary>
    /// <exception cref="ToolException">No such template.</exception>
    public static View? FindTemplate(Document doc, JsonNode? node)
    {
        var templates = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => v.IsTemplate).ToList();
        if (RevitIds.TryParse(node, out var id) && doc.GetElement(id) is View { IsTemplate: true } byId)
        {
            return byId;
        }

        var text = CopilotJson.TryGetString(node)?.Trim() ?? string.Empty;
        if (text.Length == 0 || text.Equals("none", StringComparison.OrdinalIgnoreCase) || text.Equals("<none>", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return templates.FirstOrDefault(t => string.Equals(t.Name, text, StringComparison.OrdinalIgnoreCase))
            ?? throw new ToolException($"No view template '{text}'. Templates: {(templates.Count == 0 ? "none in this model" : string.Join(", ", templates.Select(t => t.Name).Order(StringComparer.OrdinalIgnoreCase)))}.");
    }

    /// <summary>A template whose name equals one of <paramref name="names"/> (case-insensitive), or null.</summary>
    public static View? TemplateNamed(Document doc, params string[] names) =>
        new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
            .Where(v => v.IsTemplate)
            .FirstOrDefault(t => names.Any(n => string.Equals(t.Name, n, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Title block types (family symbols) loaded in the model.</summary>
    public static List<FamilySymbol> TitleBlocks(Document doc) =>
        [.. new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsElementType().OfType<FamilySymbol>()];

    /// <summary>"Family: Type" of a family symbol.</summary>
    public static string SymbolName(FamilySymbol symbol) =>
        string.Equals(symbol.FamilyName, symbol.Name, StringComparison.OrdinalIgnoreCase) ? symbol.Name : symbol.FamilyName + ": " + symbol.Name;

    /// <summary>
    /// The title block: by name ("E1 30 x 42 Horizontal", "Family: Type") or id; else the one matching
    /// <paramref name="paper"/> (A3, A2, A1, A0, ARCH_D ...); else the first loaded. Null when none is loaded and none was asked.
    /// </summary>
    /// <exception cref="ToolException">The named title block is not loaded.</exception>
    public static FamilySymbol? TitleBlock(Document doc, JsonNode? node, string? paper)
    {
        var blocks = TitleBlocks(doc);
        if (node is not null)
        {
            if (RevitIds.TryParse(node, out var id) && doc.GetElement(id) is FamilySymbol byId && blocks.Any(b => b.Id == id))
            {
                return byId;
            }

            var text = CopilotJson.TryGetString(node)?.Trim() ?? string.Empty;
            if (text.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return blocks.FirstOrDefault(b => string.Equals(b.Name, text, StringComparison.OrdinalIgnoreCase))
                ?? blocks.FirstOrDefault(b => string.Equals(SymbolName(b), text, StringComparison.OrdinalIgnoreCase))
                ?? blocks.FirstOrDefault(b => string.Equals(b.FamilyName + ": " + b.Name, text, StringComparison.OrdinalIgnoreCase))
                ?? blocks.FirstOrDefault(b => b.Name.Contains(text, StringComparison.OrdinalIgnoreCase))
                ?? throw new ToolException($"No title block '{text}' is loaded. Loaded: {(blocks.Count == 0 ? "none (load one with load_family, e.g. search \"Titleblocks\")" : string.Join(", ", blocks.Select(SymbolName)))}.");
        }

        if (blocks.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(paper))
        {
            var tokens = PaperTokens(paper);
            var match = blocks.FirstOrDefault(b => tokens.Any(t => SymbolName(b).Contains(t, StringComparison.OrdinalIgnoreCase)));
            if (match is not null)
            {
                return match;
            }
        }

        return blocks.OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase).First();
    }

    /// <summary>Paper size in inches (landscape) for A4..A0 and ARCH / ANSI names; null when unknown.</summary>
    public static (double Width, double Height)? PaperInches(string? paper) => Normalize(paper) switch
    {
        "A4" => (11.69, 8.27),
        "A3" => (16.54, 11.69),
        "A2" => (23.39, 16.54),
        "A1" => (33.11, 23.39),
        "A0" => (46.81, 33.11),
        "ARCHB" => (18, 12),
        "ARCHC" => (24, 18),
        "ARCHD" => (36, 24),
        "ARCHE" => (48, 36),
        "ARCHE1" => (42, 30),
        "ANSIB" => (17, 11),
        "ANSIC" => (22, 17),
        "ANSID" => (34, 22),
        _ => null,
    };

    private static string Normalize(string? paper) =>
        (paper ?? string.Empty).ToUpperInvariant().Replace("_", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal).Replace("ISO", string.Empty, StringComparison.Ordinal);

    private static string[] PaperTokens(string paper) => Normalize(paper) switch
    {
        "A4" => ["A4"],
        "A3" => ["A3", "11 x 17", "B 11"],
        "A2" => ["A2", "17 x 22", "18 x 24", "C 17"],
        "A1" => ["A1", "24 x 36", "22 x 34", "D 22"],
        "A0" => ["A0", "36 x 48", "34 x 44", "30 x 42", "E1 30"],
        "ARCHB" => ["12 x 18", "B 12", "11 x 17"],
        "ARCHC" => ["18 x 24", "C 18", "17 x 22"],
        "ARCHD" => ["24 x 36", "D 24", "22 x 34", "D 22"],
        "ARCHE" => ["36 x 48", "E 36"],
        "ARCHE1" => ["30 x 42", "E1 30"],
        "ANSIB" => ["11 x 17", "B 11"],
        "ANSIC" => ["17 x 22", "C 17"],
        "ANSID" => ["22 x 34", "D 22"],
        _ => [paper],
    };

    /// <summary>
    /// The category for a word ("doors", "Furniture", "plumbing_fixtures", "OST_Doors", "Plumbing Fixtures"), or null
    /// when the model has no such category.
    /// </summary>
    public static Category? FindCategory(Document doc, string word)
    {
        var text = (word ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return null;
        }

        var names = CategoryAliases.TryGetValue(text.Replace(' ', '_').Replace('-', '_'), out var aliases)
            ? aliases
            : text.StartsWith("OST_", StringComparison.OrdinalIgnoreCase) ? [text] : [];
        foreach (var name in names)
        {
            if (Enum.TryParse<BuiltInCategory>(name, ignoreCase: true, out var bic))
            {
                try
                {
                    if (Category.GetCategory(doc, bic) is { } category)
                    {
                        return category;
                    }
                }
                catch (Exception ex) when (IsRevitError(ex))
                {
                    // Not a category of this model.
                }
            }
        }

        foreach (Category category in doc.Settings.Categories)
        {
            if (string.Equals(category.Name, text, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(category.Name.Replace(' ', '_'), text, StringComparison.OrdinalIgnoreCase))
            {
                return category;
            }
        }

        return null;
    }

    /// <summary>The categories for words; unknown words go to <paramref name="unknown"/>.</summary>
    public static List<Category> FindCategories(Document doc, IEnumerable<string> words, List<string> unknown)
    {
        var result = new List<Category>();
        foreach (var word in words)
        {
            if (FindCategory(doc, word) is { } category)
            {
                if (!result.Any(c => c.Id == category.Id))
                {
                    result.Add(category);
                }
            }
            else
            {
                unknown.Add(word);
            }
        }

        return result;
    }

    /// <summary>True when <paramref name="element"/> is of built-in category <paramref name="bic"/>.</summary>
    public static bool IsCategory(Element element, BuiltInCategory bic) =>
        element.Category is { } c && c.BuiltInCategory == bic;

    /// <summary>
    /// The building's extents in plan (walls, floors, roofs, stairs, columns, doors, windows; all levels or one level),
    /// or null when the model has none of them.
    /// </summary>
    public static BoundingBoxXYZ? BuildingBox(Document doc, Level? level = null)
    {
        var categories = new List<BuiltInCategory>
        {
            BuiltInCategory.OST_Walls, BuiltInCategory.OST_Floors, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_Stairs,
            BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns,
        };
        var filter = new ElementMulticategoryFilter(categories);
        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
        var any = false;
        foreach (var element in new FilteredElementCollector(doc).WherePasses(filter).WhereElementIsNotElementType())
        {
            if (level is not null && element.LevelId != level.Id)
            {
                continue;
            }

            BoundingBoxXYZ? box;
            try
            {
                box = element.get_BoundingBox(null);
            }
            catch (Exception ex) when (IsRevitError(ex))
            {
                continue;
            }

            if (box is null)
            {
                continue;
            }

            any = true;
            minX = Math.Min(minX, box.Min.X);
            minY = Math.Min(minY, box.Min.Y);
            minZ = Math.Min(minZ, box.Min.Z);
            maxX = Math.Max(maxX, box.Max.X);
            maxY = Math.Max(maxY, box.Max.Y);
            maxZ = Math.Max(maxZ, box.Max.Z);
        }

        return any ? new BoundingBoxXYZ { Min = new XYZ(minX, minY, minZ), Max = new XYZ(maxX, maxY, maxZ) } : null;
    }

    /// <summary>For each view id, the sheets it is placed on (viewports and schedule instances).</summary>
    public static Dictionary<ElementId, List<ViewSheet>> SheetsByView(Document doc)
    {
        var result = new Dictionary<ElementId, List<ViewSheet>>();
        void Add(ElementId viewId, ElementId sheetId)
        {
            if (doc.GetElement(sheetId) is not ViewSheet sheet)
            {
                return;
            }

            if (!result.TryGetValue(viewId, out var list))
            {
                result[viewId] = list = [];
            }

            if (!list.Any(s => s.Id == sheet.Id))
            {
                list.Add(sheet);
            }
        }

        foreach (var viewport in new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>())
        {
            Add(viewport.ViewId, viewport.SheetId);
        }

        foreach (var instance in new FilteredElementCollector(doc).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>())
        {
            if (!instance.IsTitleblockRevisionSchedule)
            {
                Add(instance.ScheduleId, instance.OwnerViewId);
            }
        }

        return result;
    }

    /// <summary>A compact description of a view for results.</summary>
    public static JsonObject Describe(View view, Dictionary<ElementId, List<ViewSheet>>? sheets = null)
    {
        var result = new JsonObject
        {
            ["id"] = RevitIds.Text(view.Id),
            ["name"] = view.Name,
            ["kind"] = Kind(view),
        };
        if (view is ViewSheet sheet)
        {
            result["number"] = sheet.SheetNumber;
            return result;
        }

        if (view.GenLevel is { } level)
        {
            result["level"] = level.Name;
        }

        if (view.ViewType is not (ViewType.Schedule or ViewType.DrawingSheet) && !(view is View3D { IsPerspective: true }))
        {
            try
            {
                result["scale"] = ViewText.ScaleText(view.Scale);
            }
            catch (Exception ex) when (IsRevitError(ex))
            {
                // Some views have no scale.
            }
        }

        if (view.ViewTemplateId != ElementId.InvalidElementId && view.Document.GetElement(view.ViewTemplateId) is View template)
        {
            result["template"] = template.Name;
        }

        if (sheets is not null && sheets.TryGetValue(view.Id, out var on) && on.Count > 0)
        {
            result["onSheet"] = string.Join(", ", on.Select(s => s.SheetNumber));
        }

        return result;
    }

    private static int Preference(ViewType type) => type switch
    {
        ViewType.FloorPlan => 0,
        ViewType.CeilingPlan => 1,
        ViewType.AreaPlan => 2,
        ViewType.DrawingSheet => 9,
        _ => 5,
    };

    private static ToolException NotFound(Document doc, string text, string what)
    {
        var words = text.Split([' ', '-', '_', ':'], StringSplitOptions.RemoveEmptyEntries);
        var similar = AllViews(doc)
            .Where(v => v.ViewType != ViewType.DrawingSheet)
            .Select(v => (View: v, Score: words.Count(w => v.Name.Contains(w, StringComparison.OrdinalIgnoreCase))))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .Take(12)
            .Select(x => TypeLabel(x.View.ViewType) + ": " + x.View.Name)
            .ToList();
        return new ToolException(string.Create(
            CultureInfo.InvariantCulture,
            $"{what}: no view '{text}'.{(similar.Count > 0 ? " Similar: " + string.Join(", ", similar) + "." : string.Empty)} Use list_views for all views and their ids."));
    }
}
