using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;

namespace RevitCopilot.Plugin.Tools.Inspect;

/// <summary>
/// The read-only queries behind the Inspect tools (get_model_info, list_elements, get_element, list_types, list_views).
/// API context only; every result is plain JSON with lengths in feet + feet-inch text (see <see cref="ElementSummary"/>).
/// </summary>
public static class InspectQueries
{
    /// <summary>Default page size of list_elements.</summary>
    public const int DefaultLimit = 50;

    /// <summary>Largest page of list_elements / list_views.</summary>
    public const int MaxLimit = 200;

    /// <summary>Most types listed per category.</summary>
    public const int MaxTypes = 300;

    /// <summary>Most hosted elements listed by get_element.</summary>
    public const int MaxHosted = 100;

    private const int MaxWallsForExtents = 5_000;

    // get_model_info's counts: friendly name -> categories.
    private static readonly (string Name, BuiltInCategory[] Categories)[] CountedCategories =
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
        ("beams", [BuiltInCategory.OST_StructuralFraming]),
        ("furniture", [BuiltInCategory.OST_Furniture, BuiltInCategory.OST_FurnitureSystems]),
        ("casework", [BuiltInCategory.OST_Casework]),
        ("plumbing_fixtures", [BuiltInCategory.OST_PlumbingFixtures]),
        ("lighting_fixtures", [BuiltInCategory.OST_LightingFixtures]),
        ("electrical_fixtures", [BuiltInCategory.OST_ElectricalFixtures]),
        ("electrical_equipment", [BuiltInCategory.OST_ElectricalEquipment]),
        ("generic_models", [BuiltInCategory.OST_GenericModel]),
        ("grids", [BuiltInCategory.OST_Grids]),
        ("text_notes", [BuiltInCategory.OST_TextNotes]),
        ("dimensions", [BuiltInCategory.OST_Dimensions]),
    ];

    // -----------------------------------------------------------------------------------------------------------------
    // get_model_info
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>The state of <paramref name="document"/> for get_model_info.</summary>
    public static JsonObject ModelInfo(UIApplication app, Document document)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(document);
        var id = DrawingDirectory.IdOf(document);
        var isActive = app.ActiveUIDocument?.Document is { } activeDocument && activeDocument.Equals(document);
        var json = new JsonObject
        {
            ["product"] = RevitHost.ProductName,
            ["model"] = new JsonObject
            {
                ["id"] = id,
                ["title"] = DrawingDirectory.Title(document),
                ["path"] = string.IsNullOrEmpty(document.PathName) ? null : document.PathName,
                ["saved"] = !string.IsNullOrEmpty(document.PathName),
                ["modified"] = document.IsModified,
                ["readOnly"] = document.IsReadOnly,
                ["workshared"] = document.IsWorkshared,
                ["familyDocument"] = document.IsFamilyDocument,
                ["active"] = isActive,
            },
            ["units"] = Units(document),
        };
        if (ProjectInformation(document) is { } project)
        {
            json["projectInfo"] = project;
        }

        json["levels"] = LevelList(document);
        if (ActiveViewFacts(app, document, isActive) is { } activeView)
        {
            json["activeView"] = activeView;
        }

        json["phases"] = new JsonArray([.. document.Phases.Cast<Phase>().Select(p => (JsonNode)p.Name)]);
        json["counts"] = Counts(document);
        json["extents"] = WallExtents(document);
        var others = new JsonArray();
        foreach (var drawing in DrawingDirectory.All())
        {
            if (!string.Equals(drawing.Id, id, StringComparison.Ordinal))
            {
                others.Add(new JsonObject { ["id"] = drawing.Id, ["title"] = drawing.Title });
            }
        }

        json["otherOpenModels"] = others;
        return json;
    }

    private static JsonObject Units(Document document)
    {
        var json = new JsonObject();
        try
        {
            var units = document.GetUnits();
            var length = units.GetFormatOptions(SpecTypeId.Length);
            var unit = length.GetUnitTypeId();
            var typeId = unit.TypeId ?? string.Empty;
            json["length"] = LabelUtils.GetLabelForUnit(unit);
            json["imperial"] = typeId.Contains("feet", StringComparison.OrdinalIgnoreCase) || typeId.Contains("inches", StringComparison.OrdinalIgnoreCase);
            json["example"] = UnitFormatUtils.Format(units, SpecTypeId.Length, 12.0 + (6.5 / 12.0), false);
            var area = units.GetFormatOptions(SpecTypeId.Area);
            json["area"] = LabelUtils.GetLabelForUnit(area.GetUnitTypeId());
            json["note"] = "Tool results always give lengths as {ft, ftIn, mm} and accept \"12'6\", \"9\" (inches), \"3.5m\", \"3500mm\" whatever the project units are.";
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            json["error"] = ex.Message;
        }

        return json;
    }

    private static JsonObject? ProjectInformation(Document document)
    {
        try
        {
            if (document.ProjectInformation is not { } info)
            {
                return null;
            }

            return new JsonObject
            {
                ["name"] = info.Name,
                ["number"] = info.Number,
                ["address"] = info.Address,
                ["client"] = info.ClientName,
                ["building"] = info.BuildingName,
                ["status"] = info.Status,
                ["author"] = info.Author,
                ["issueDate"] = info.IssueDate,
            };
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }

    private static JsonArray LevelList(Document document)
    {
        var list = new JsonArray();
        var levels = InspectLookup.Levels(document);
        for (var i = 0; i < levels.Count; i++)
        {
            var level = levels[i];
            var json = new JsonObject
            {
                ["id"] = RevitIds.Text(level.Id),
                ["name"] = level.Name,
                ["elevation"] = RevitUnits.Length(level.Elevation),
            };
            try
            {
                var planId = level.FindAssociatedPlanViewId();
                json["hasPlanView"] = planId != ElementId.InvalidElementId;
                if (planId != ElementId.InvalidElementId && document.GetElement(planId) is View plan)
                {
                    json["planView"] = plan.Name;
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // Unknown plan view.
            }

            if (i + 1 < levels.Count)
            {
                json["toNextLevel"] = RevitUnits.Length(levels[i + 1].Elevation - level.Elevation);
            }

            list.Add(json);
        }

        return list;
    }

    private static JsonObject? ActiveViewFacts(UIApplication app, Document document, bool isActive)
    {
        try
        {
            var view = isActive ? app.ActiveUIDocument?.ActiveView : document.ActiveView;
            if (view is null)
            {
                return null;
            }

            var json = new JsonObject
            {
                ["id"] = RevitIds.Text(view.Id),
                ["name"] = view.Name,
                ["kind"] = InspectLookup.KindKey(view.ViewType),
            };
            if (view.GenLevel is { } level)
            {
                json["level"] = level.Name;
            }

            if (view is ViewSheet sheet)
            {
                json["sheetNumber"] = sheet.SheetNumber;
            }
            else if (view.ViewType is not (ViewType.Schedule or ViewType.ColumnSchedule or ViewType.PanelSchedule))
            {
                json["scale"] = "1:" + view.Scale.ToString(CultureInfo.InvariantCulture);
            }

            if (!isActive)
            {
                json["note"] = "This model is not the active one in Revit; this was its last active view.";
            }

            return json;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }

    private static JsonObject Counts(Document document)
    {
        var json = new JsonObject();
        foreach (var (name, categories) in CountedCategories)
        {
            try
            {
                json[name] = new FilteredElementCollector(document).WherePasses(CategoryFilter(categories)).WhereElementIsNotElementType().GetElementCount();
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                json[name] = null;
            }
        }

        try
        {
            var rooms = new FilteredElementCollector(document).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().Cast<SpatialElement>().ToList();
            var open = rooms.Count(r => r.Location is null || r.Area <= 1e-6);
            if (open > 0)
            {
                json["roomsNotPlacedOrNotEnclosed"] = open;
            }

            json["views"] = new FilteredElementCollector(document).OfClass(typeof(View)).Cast<View>()
                .Count(v => !v.IsTemplate && v is not ViewSheet && IsListedView(v));
            json["sheets"] = new FilteredElementCollector(document).OfClass(typeof(ViewSheet)).GetElementCount();
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            CopilotLog.Info("get_model_info: some counts failed: " + ex.Message);
        }

        return json;
    }

    private static JsonObject WallExtents(Document document)
    {
        try
        {
            var walls = new FilteredElementCollector(document).OfCategory(BuiltInCategory.OST_Walls).WhereElementIsNotElementType().ToElements();
            if (walls.Count == 0)
            {
                return new JsonObject { ["empty"] = true, ["note"] = "No walls yet." };
            }

            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (var wall in walls.Take(MaxWallsForExtents))
            {
                if (wall.get_BoundingBox(null) is not { } box)
                {
                    continue;
                }

                var (min, max) = ElementSummary.ModelExtents(box);
                minX = Math.Min(minX, min.X);
                minY = Math.Min(minY, min.Y);
                maxX = Math.Max(maxX, max.X);
                maxY = Math.Max(maxY, max.Y);
            }

            if (minX > maxX)
            {
                return new JsonObject { ["empty"] = true };
            }

            return new JsonObject
            {
                ["of"] = "walls (outer faces)",
                ["min"] = RevitUnits.Point(new XYZ(minX, minY, 0)),
                ["max"] = RevitUnits.Point(new XYZ(maxX, maxY, 0)),
                ["width"] = RevitUnits.Length(maxX - minX),
                ["depth"] = RevitUnits.Length(maxY - minY),
            };
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            return new JsonObject { ["error"] = ex.Message };
        }
    }

    // -----------------------------------------------------------------------------------------------------------------
    // list_elements
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>The elements matching the list_elements arguments, one page of summaries.</summary>
    /// <exception cref="ToolException">Unknown category, level or view, or a bad window.</exception>
    public static JsonObject ListElements(UIApplication app, Document document, ToolArguments args)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(args);
        var categoryText = args.GetStringOrNull("category");
        var categories = categoryText is null ? InspectCategories.Main : InspectCategories.Resolve(document, categoryText);
        var level = args.Has("level") ? InspectLookup.FindLevel(document, args.Node("level")) : null;
        var view = args.Has("view") ? InspectLookup.FindView(app, document, args.Node("view")) : null;
        var typeName = args.GetStringOrNull("type_name")?.Trim();
        var nameContains = args.GetStringOrNull("name_contains")?.Trim();
        var offset = (int)Math.Max(0, args.GetLong("offset", 0));
        var limit = (int)Math.Clamp(args.GetLong("limit", DefaultLimit), 1, MaxLimit);

        FilteredElementCollector collector;
        try
        {
            collector = view is null ? new FilteredElementCollector(document) : new FilteredElementCollector(document, view.Id);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            throw new ToolException($"Elements cannot be listed by view in '{view!.Name}' ({InspectLookup.KindLabel(view)}); use a plan, elevation, section, 3D view or sheet, or leave out view.");
        }

        collector.WhereElementIsNotElementType().WherePasses(CategoryFilter(categories));
        if (args.GetObjectOrNull("within") is { } within)
        {
            var min = RevitUnits.ParsePoint(within.Node("min"), "within.min", -10_000);
            var max = RevitUnits.ParsePoint(within.Node("max"), "within.max", 10_000);
            var low = new XYZ(Math.Min(min.X, max.X), Math.Min(min.Y, max.Y), Math.Min(min.Z, max.Z));
            var high = new XYZ(Math.Max(min.X, max.X), Math.Max(min.Y, max.Y), Math.Max(min.Z, max.Z));
            collector.WherePasses(new BoundingBoxIntersectsFilter(new Outline(low, high)));
        }

        var matches = new List<Element>();
        foreach (var element in collector)
        {
            if (level is not null && ElementSummary.LevelOf(element)?.Id != level.Id)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(typeName) && (ElementSummary.TypeLabel(element) ?? string.Empty).IndexOf(typeName, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(nameContains) && !NameMatches(element, nameContains))
            {
                continue;
            }

            matches.Add(element);
        }

        matches.Sort((a, b) => a.Id.Value.CompareTo(b.Id.Value));
        var byCategory = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in matches)
        {
            var name = InspectCategories.NameOf(element);
            byCategory[name] = byCategory.TryGetValue(name, out var n) ? n + 1 : 1;
        }

        var page = new JsonArray();
        foreach (var element in matches.Skip(offset).Take(limit))
        {
            page.Add(ElementSummary.Summarize(element));
        }

        var json = new JsonObject
        {
            ["total"] = matches.Count,
            ["offset"] = offset,
            ["returned"] = page.Count,
            ["byCategory"] = Counts(byCategory),
            ["elements"] = page,
        };
        if (offset + page.Count < matches.Count)
        {
            json["nextOffset"] = offset + page.Count;
        }

        if (categoryText is null)
        {
            json["note"] = "No category given: building elements, levels, grids, text notes and room separation lines were searched (not views, tags or dimensions).";
        }

        if (view is not null)
        {
            json["view"] = view.Name;
        }

        return json;
    }

    private static bool NameMatches(Element element, string text)
    {
        bool Has(string? value) => !string.IsNullOrEmpty(value) && value.Contains(text, StringComparison.OrdinalIgnoreCase);
        try
        {
            if (Has(element.Name) || Has(ElementSummary.TypeLabel(element)) || Has(ElementSummary.ValueText(element, BuiltInParameter.ALL_MODEL_MARK)))
            {
                return true;
            }

            return element switch
            {
                Room room => Has(ElementSummary.RoomName(room)) || Has(room.Number),
                TextNote note => Has(note.Text),
                ViewSheet sheet => Has(sheet.SheetNumber),
                _ => false,
            };
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return false;
        }
    }

    // -----------------------------------------------------------------------------------------------------------------
    // get_element
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>Everything about one element: summary, parameters (and type parameters), bounding box, hosted elements.</summary>
    /// <exception cref="ToolException">No such element.</exception>
    public static JsonObject GetElement(Document document, JsonNode? idNode, bool includeType)
    {
        ArgumentNullException.ThrowIfNull(document);
        var element = RevitIds.Get(document, idNode);
        var json = ElementSummary.Summarize(element, detailed: true);
        try
        {
            if (element.Pinned)
            {
                json["pinned"] = true;
            }

            if (element.GroupId is { } groupId && groupId != ElementId.InvalidElementId && document.GetElement(groupId) is { } group)
            {
                json["group"] = group.Name;
            }

            if (ElementSummary.ValueText(element, BuiltInParameter.PHASE_CREATED) is { Length: > 0 } created)
            {
                json["phaseCreated"] = created;
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            // Optional facts.
        }

        if (element is HostObject host && Hosted(document, host) is { Count: > 0 } hosted)
        {
            json["hosted"] = hosted;
        }

        var (parameters, total) = ParameterReader.Read(element);
        json["parameters"] = parameters;
        if (total > parameters.Count)
        {
            json["parametersTotal"] = total;
        }

        var typeId = element.GetTypeId();
        if (typeId != ElementId.InvalidElementId && document.GetElement(typeId) is ElementType type)
        {
            json["typeId"] = RevitIds.Text(typeId);
            if (includeType)
            {
                var (typeParameters, typeTotal) = ParameterReader.Read(type);
                json["typeParameters"] = typeParameters;
                if (typeTotal > typeParameters.Count)
                {
                    json["typeParametersTotal"] = typeTotal;
                }

                if (TypeSizes(document, type) is { Count: > 0 } sizes)
                {
                    json["typeSizes"] = sizes;
                }
            }
        }

        return json;
    }

    private static JsonArray Hosted(Document document, HostObject host)
    {
        var list = new JsonArray();
        try
        {
            foreach (var id in host.FindInserts(true, false, false, false).Take(MaxHosted))
            {
                if (document.GetElement(id) is not { } insert)
                {
                    continue;
                }

                var summary = ElementSummary.Summarize(insert);
                list.Add(new JsonObject
                {
                    ["id"] = RevitIds.Text(id),
                    ["category"] = InspectCategories.NameOf(insert),
                    ["text"] = ElementSummary.OneLine(summary),
                    ["alongWall"] = summary["alongWall"]?.DeepClone(),
                });
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            CopilotLog.Info($"get_element: inserts of {host.Id.Value} unreadable: {ex.Message}");
        }

        return list;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // list_types
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>The element types of a category with key sizes and usage, plus the loaded families of the category.</summary>
    /// <exception cref="ToolException">Unknown category.</exception>
    public static JsonObject ListTypes(Document document, string category, string? nameContains)
    {
        ArgumentNullException.ThrowIfNull(document);
        var categories = InspectCategories.Resolve(document, category);
        var filter = CategoryFilter(categories);
        var usage = new Dictionary<long, int>();
        foreach (var instance in new FilteredElementCollector(document).WhereElementIsNotElementType().WherePasses(filter))
        {
            var typeId = instance.GetTypeId();
            if (typeId != ElementId.InvalidElementId)
            {
                usage[typeId.Value] = usage.TryGetValue(typeId.Value, out var n) ? n + 1 : 1;
            }
        }

        var types = new FilteredElementCollector(document).WhereElementIsElementType().WherePasses(filter).Cast<ElementType>()
            .Where(t => string.IsNullOrWhiteSpace(nameContains) || ElementSummary.TypeLabel(t).Contains(nameContains.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.FamilyName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var list = new JsonArray();
        foreach (var type in types.Take(MaxTypes))
        {
            var json = new JsonObject
            {
                ["id"] = RevitIds.Text(type.Id),
                ["name"] = type.Name,
                ["family"] = type.FamilyName,
                ["label"] = ElementSummary.TypeLabel(type),
                ["used"] = usage.TryGetValue(type.Id.Value, out var count) ? count : 0,
            };
            foreach (var (key, value) in TypeSizes(document, type))
            {
                json[key] = value?.DeepClone();
            }

            list.Add(json);
        }

        var result = new JsonObject
        {
            ["category"] = string.Join(", ", categories.Select(InspectCategories.FriendlyName)),
            ["total"] = types.Count,
            ["types"] = list,
        };
        if (types.Count > list.Count)
        {
            result["note"] = $"Only the first {list.Count} types are listed; narrow with name_contains.";
        }

        var families = new JsonArray();
        foreach (var family in new FilteredElementCollector(document).OfClass(typeof(Family)).Cast<Family>())
        {
            try
            {
                if (family.FamilyCategory is { } familyCategory && categories.Contains(familyCategory.BuiltInCategory))
                {
                    families.Add(new JsonObject
                    {
                        ["id"] = RevitIds.Text(family.Id),
                        ["name"] = family.Name,
                        ["types"] = family.GetFamilySymbolIds().Count,
                    });
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // A family without a category.
            }
        }

        if (families.Count > 0)
        {
            result["loadedFamilies"] = families;
        }

        return result;
    }

    /// <summary>The key sizes of a type: wall width and layers, door / window width x height, slab thickness, stair limits.</summary>
    public static JsonObject TypeSizes(Document document, ElementType type)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(type);
        var json = new JsonObject();
        try
        {
            switch (type)
            {
                case WallType wallType:
                    json["kind"] = wallType.Kind.ToString();
                    if (wallType.Kind == WallKind.Basic)
                    {
                        json["width"] = RevitUnits.Length(wallType.Width);
                        json["function"] = wallType.Function.ToString();
                        AddLayers(document, json, wallType);
                    }

                    break;
                case HostObjAttributes hostType:
                    if (ElementSummary.HostThickness(hostType) is { } thickness)
                    {
                        json["thickness"] = RevitUnits.Length(thickness);
                    }

                    AddLayers(document, json, hostType);
                    break;
                case StairsType stairsType:
                    json["maxRiserHeight"] = RevitUnits.Length(stairsType.MaxRiserHeight);
                    json["minTreadDepth"] = RevitUnits.Length(stairsType.MinTreadDepth);
                    json["minRunWidth"] = RevitUnits.Length(stairsType.MinRunWidth);
                    break;
                case FamilySymbol symbol:
                    var isDoor = InspectCategories.Of(symbol) == BuiltInCategory.OST_Doors;
                    var isWindow = InspectCategories.Of(symbol) == BuiltInCategory.OST_Windows;
                    var width = (isDoor ? ElementSummary.DoubleParam(symbol, BuiltInParameter.DOOR_WIDTH) : null)
                        ?? (isWindow ? ElementSummary.DoubleParam(symbol, BuiltInParameter.WINDOW_WIDTH) : null)
                        ?? ElementSummary.DoubleParam(symbol, BuiltInParameter.FAMILY_WIDTH_PARAM)
                        ?? ElementSummary.DoubleParam(symbol, "Width");
                    var height = (isDoor ? ElementSummary.DoubleParam(symbol, BuiltInParameter.DOOR_HEIGHT) : null)
                        ?? (isWindow ? ElementSummary.DoubleParam(symbol, BuiltInParameter.WINDOW_HEIGHT) : null)
                        ?? ElementSummary.DoubleParam(symbol, BuiltInParameter.FAMILY_HEIGHT_PARAM)
                        ?? ElementSummary.DoubleParam(symbol, "Height");
                    if (width is { } w && w > 0)
                    {
                        json["width"] = RevitUnits.Length(w);
                    }

                    if (height is { } h && h > 0)
                    {
                        json["height"] = RevitUnits.Length(h);
                    }

                    if (ElementSummary.DoubleParam(symbol, "Depth") is { } depth && depth > 0)
                    {
                        json["depth"] = RevitUnits.Length(depth);
                    }

                    if (!symbol.IsActive)
                    {
                        json["active"] = false;
                    }

                    break;
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            json["note"] = "Sizes unreadable: " + ex.Message;
        }

        return json;
    }

    private static void AddLayers(Document document, JsonObject json, HostObjAttributes type)
    {
        if (type.GetCompoundStructure() is not { } structure)
        {
            return;
        }

        var layers = new JsonArray();
        foreach (var layer in structure.GetLayers())
        {
            var material = layer.MaterialId != ElementId.InvalidElementId ? document.GetElement(layer.MaterialId)?.Name : null;
            layers.Add(new JsonObject
            {
                ["function"] = layer.Function.ToString(),
                ["width"] = RevitUnits.FeetInchText(layer.Width),
                ["material"] = material ?? "<By Category>",
            });
        }

        if (layers.Count > 0)
        {
            json["layers"] = layers;
        }
    }

    // -----------------------------------------------------------------------------------------------------------------
    // list_views
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>The views (without templates unless asked) and the sheets with their viewports.</summary>
    public static JsonObject ListViews(Document document, string kind, bool includeTemplates, string? nameContains, int offset, int limit)
    {
        ArgumentNullException.ThrowIfNull(document);
        var sheetsWanted = kind is "all" or "sheet";
        var viewsWanted = kind != "sheet";
        var sheetNumbers = new FilteredElementCollector(document).OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
            .ToDictionary(s => s.Id.Value, s => s.SheetNumber);
        var placed = new Dictionary<long, string>();
        var sheetContents = new Dictionary<long, JsonArray>();
        foreach (var viewport in new FilteredElementCollector(document).OfClass(typeof(Viewport)).Cast<Viewport>())
        {
            Place(document, placed, sheetContents, sheetNumbers, viewport.ViewId, viewport.SheetId, "viewport");
        }

        foreach (var schedule in new FilteredElementCollector(document).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>())
        {
            if (!schedule.IsTitleblockRevisionSchedule)
            {
                Place(document, placed, sheetContents, sheetNumbers, schedule.ScheduleId, schedule.OwnerViewId, "schedule");
            }
        }

        var json = new JsonObject();
        if (viewsWanted)
        {
            var views = new FilteredElementCollector(document).OfClass(typeof(View)).Cast<View>()
                .Where(v => v is not ViewSheet && IsListedView(v) && (includeTemplates || !v.IsTemplate))
                .Where(v => kind == "all" || InspectLookup.KindKey(v.ViewType) == kind)
                .Where(v => string.IsNullOrWhiteSpace(nameContains) || v.Name.Contains(nameContains.Trim(), StringComparison.OrdinalIgnoreCase))
                .OrderBy(v => v.IsTemplate)
                .ThenBy(v => KindOrder(v.ViewType))
                .ThenBy(v => v.GenLevel?.Elevation ?? 0)
                .ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var list = new JsonArray();
            foreach (var view in views.Skip(offset).Take(limit))
            {
                var item = new JsonObject
                {
                    ["id"] = RevitIds.Text(view.Id),
                    ["name"] = view.Name,
                    ["kind"] = InspectLookup.KindKey(view.ViewType),
                };
                if (view.GenLevel is { } level)
                {
                    item["level"] = level.Name;
                }

                if (view.IsTemplate)
                {
                    item["template"] = true;
                }
                else
                {
                    if (view.ViewType is not (ViewType.Schedule or ViewType.ColumnSchedule or ViewType.PanelSchedule or ViewType.Legend))
                    {
                        try
                        {
                            item["scale"] = "1:" + view.Scale.ToString(CultureInfo.InvariantCulture);
                        }
                        catch (Autodesk.Revit.Exceptions.ApplicationException)
                        {
                            // No scale.
                        }
                    }

                    if (view.ViewTemplateId is { } templateId && templateId != ElementId.InvalidElementId && document.GetElement(templateId) is View template)
                    {
                        item["viewTemplate"] = template.Name;
                    }

                    item["onSheet"] = placed.TryGetValue(view.Id.Value, out var number) ? number : null;
                }

                list.Add(item);
            }

            json["totalViews"] = views.Count;
            json["views"] = list;
            if (offset + list.Count < views.Count)
            {
                json["nextOffset"] = offset + list.Count;
            }
        }

        if (sheetsWanted)
        {
            var sheets = new JsonArray();
            foreach (var sheet in new FilteredElementCollector(document).OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
                .Where(s => string.IsNullOrWhiteSpace(nameContains) || s.Name.Contains(nameContains.Trim(), StringComparison.OrdinalIgnoreCase) || s.SheetNumber.Contains(nameContains.Trim(), StringComparison.OrdinalIgnoreCase))
                .OrderBy(s => s.SheetNumber, StringComparer.OrdinalIgnoreCase)
                .Take(MaxLimit))
            {
                sheets.Add(new JsonObject
                {
                    ["id"] = RevitIds.Text(sheet.Id),
                    ["number"] = sheet.SheetNumber,
                    ["name"] = sheet.Name,
                    ["placed"] = sheetContents.TryGetValue(sheet.Id.Value, out var contents) ? contents : new JsonArray(),
                });
            }

            json["sheets"] = sheets;
        }

        return json;
    }

    private static void Place(Document document, Dictionary<long, string> placed, Dictionary<long, JsonArray> contents, Dictionary<long, string> sheetNumbers, ElementId viewId, ElementId sheetId, string how)
    {
        if (!sheetNumbers.TryGetValue(sheetId.Value, out var number))
        {
            return;
        }

        placed.TryAdd(viewId.Value, number);
        if (!contents.TryGetValue(sheetId.Value, out var list))
        {
            list = [];
            contents[sheetId.Value] = list;
        }

        var view = document.GetElement(viewId) as View;
        list.Add(new JsonObject
        {
            ["view"] = view?.Name,
            ["id"] = RevitIds.Text(viewId),
            ["kind"] = view is null ? how : InspectLookup.KindKey(view.ViewType),
        });
    }

    private static int KindOrder(ViewType type) => type switch
    {
        ViewType.FloorPlan => 0,
        ViewType.CeilingPlan => 1,
        ViewType.EngineeringPlan => 2,
        ViewType.AreaPlan => 3,
        ViewType.Elevation => 4,
        ViewType.Section => 5,
        ViewType.Detail => 6,
        ViewType.ThreeD => 7,
        ViewType.DraftingView => 8,
        ViewType.Legend => 9,
        ViewType.Schedule or ViewType.ColumnSchedule or ViewType.PanelSchedule => 10,
        _ => 11,
    };

    // -----------------------------------------------------------------------------------------------------------------
    // shared
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>A category filter for one or several built-in categories.</summary>
    public static ElementFilter CategoryFilter(IReadOnlyList<BuiltInCategory> categories)
    {
        ArgumentNullException.ThrowIfNull(categories);
        return categories.Count == 1
            ? new ElementCategoryFilter(categories[0])
            : new ElementMulticategoryFilter(new List<BuiltInCategory>(categories));
    }

    /// <summary>True for views a user works with (not the project browser, system browser or internal views).</summary>
    public static bool IsListedView(View view) =>
        view.ViewType is not (ViewType.ProjectBrowser or ViewType.SystemBrowser or ViewType.Internal or ViewType.Undefined);

    /// <summary>A sorted name -> count dictionary as a JSON object.</summary>
    public static JsonObject Counts(IEnumerable<KeyValuePair<string, int>> counts)
    {
        var json = new JsonObject();
        foreach (var (key, value) in counts)
        {
            json[key] = value;
        }

        return json;
    }
}
