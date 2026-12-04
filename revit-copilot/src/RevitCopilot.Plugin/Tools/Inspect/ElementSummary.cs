using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using RevitCopilot.Core.Diagnostics;

namespace RevitCopilot.Plugin.Tools.Inspect;

/// <summary>
/// Compact JSON summaries of Revit elements for the AI (list_elements, get_element, get_selection, the selection chip and
/// "Learn from me"): what the element is (id, category, "Family: Type", level) and its key geometry in the copilot's units
/// (lengths <see cref="RevitUnits.Length"/> = {ft, ftIn, mm}, points <see cref="RevitUnits.Point"/>, areas {sqft, sqm}).
/// <list type="bullet">
/// <item>Walls: start, end, length, thickness, height, base / top level and offsets, location line, kind, flipped.</item>
/// <item>Doors / windows: host wall, point, position along the wall, width, height, sill, head, flips, from / to room.</item>
/// <item>Rooms: name, number, level, area, perimeter, point, bounding box, enclosed / placed, height.</item>
/// <item>Floors, roofs, ceilings: type, level, thickness, offset, area, bounding box.</item>
/// <item>Stairs: risers, riser height, tread depth, run width, base / top level, height.</item>
/// <item>Other family instances: family, type, point or line, rotation, level, host, offset.</item>
/// <item>Text notes, grids, levels, views, sheets, dimensions, lines; anything else: location and bounding box.</item>
/// </list>
/// API context only (reads the element). Never throws for a strange element: a field that cannot be read is left out.
/// </summary>
public static class ElementSummary
{
    private const double SquareMetresPerSquareFoot = 0.09290304;

    /// <summary>The summary of <paramref name="element"/> (more fields when <paramref name="detailed"/>: room boundary, bbox for all).</summary>
    public static JsonObject Summarize(Element element, bool detailed = false)
    {
        ArgumentNullException.ThrowIfNull(element);
        var json = new JsonObject
        {
            ["id"] = RevitIds.Text(element.Id),
            ["category"] = InspectCategories.NameOf(element),
        };

        try
        {
            switch (element)
            {
                case Wall wall:
                    Wall(json, wall);
                    break;
                case FamilyInstance instance when InspectCategories.IsDoorOrWindow(instance):
                    Opening(json, instance);
                    break;
                case Room room:
                    RoomSummary(json, room, detailed);
                    break;
                case Floor or RoofBase or Ceiling:
                    Slab(json, element);
                    break;
                case Stairs stairs:
                    StairsSummary(json, stairs);
                    break;
                case FamilyInstance instance:
                    Instance(json, instance);
                    break;
                case TextNote note:
                    Text(json, note);
                    break;
                case Grid grid:
                    json["name"] = grid.Name;
                    AddCurve(json, grid.Curve);
                    break;
                case Level level:
                    json["name"] = level.Name;
                    json["elevation"] = RevitUnits.Length(level.Elevation);
                    break;
                case ViewSheet sheet:
                    json["number"] = sheet.SheetNumber;
                    json["name"] = sheet.Name;
                    break;
                case View view:
                    ViewSummary(json, view);
                    break;
                case Dimension dimension:
                    DimensionSummary(json, dimension);
                    break;
                case CurveElement curve:
                    CurveSummary(json, curve);
                    break;
                case ElementType type:
                    json["name"] = type.Name;
                    json["family"] = type.FamilyName;
                    break;
                default:
                    Generic(json, element);
                    break;
            }
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException or ArgumentException or NullReferenceException)
        {
            json["note"] = "Some details could not be read: " + ex.Message;
            CopilotLog.Warn($"Summary of element {element.Id.Value} incomplete", ex);
        }

        if (detailed && json["bbox"] is null && Box(element) is { } box)
        {
            json["bbox"] = box;
        }

        return json;
    }

    /// <summary>
    /// One short line for a summary (selection chip, "Learn from me"): the type and the key sizes, e.g.
    /// "Basic Wall: Brick 9\", 20'-0\" long, 9\" thick, 10'-0\" high" or "Bedroom 1 (101), 156.25 sq ft".
    /// With <paramref name="withLocation"/> the position follows ("from (0'-0\", 0'-0\") to (20'-0\", 0'-0\")").
    /// </summary>
    public static string OneLine(JsonObject summary, bool withLocation = false)
    {
        ArgumentNullException.ThrowIfNull(summary);
        var parts = new List<string>();
        void Add(string? text)
        {
            if (!string.IsNullOrWhiteSpace(text))
            {
                parts.Add(text);
            }
        }

        var name = Str(summary["name"]);
        var number = Str(summary["number"]);
        if (Str(summary["text"]) is { Length: > 0 } text)
        {
            Add("\"" + Shorten(text, 40) + "\"");
        }
        else if (name is not null && number is not null)
        {
            Add($"{name} ({number})");
        }
        else
        {
            Add(Str(summary["type"]) ?? name);
        }

        if (FtIn(summary["width"]) is { } width && FtIn(summary["height"]) is { } height && summary["host"] is not null)
        {
            Add($"{width} x {height}");
        }
        else
        {
            if (FtIn(summary["length"]) is { } length)
            {
                Add(length + " long");
            }

            if (FtIn(summary["thickness"]) is { } thickness)
            {
                Add(thickness + " thick");
            }

            if (FtIn(summary["height"]) is { } h)
            {
                Add(h + " high");
            }
        }

        if (summary["area"] is JsonObject area && area["sqft"] is JsonValue sqft && sqft.TryGetValue<double>(out var feet))
        {
            Add(feet.ToString("0.##", CultureInfo.InvariantCulture) + " sq ft");
        }

        if (FtIn(summary["sill"]) is { } sill)
        {
            Add("sill " + sill);
        }

        if (summary["risers"] is JsonValue risers && FtIn(summary["riserHeight"]) is { } riser)
        {
            Add($"{risers.ToJsonString()} risers of {riser}");
        }

        if (Str(summary["value"]) is { } value)
        {
            Add("measures " + value);
        }

        if (withLocation)
        {
            if (summary["start"] is JsonObject start && summary["end"] is JsonObject end)
            {
                Add($"from {Str(start["ftIn"])} to {Str(end["ftIn"])}");
            }
            else if (summary["point"] is JsonObject point)
            {
                Add("at " + Str(point["ftIn"]));
            }
            else if (summary["position"] is JsonObject position)
            {
                Add("at " + Str(position["ftIn"]));
            }

            if (Str(summary["host"]) is { } host)
            {
                Add("in wall " + host);
            }
        }

        return string.Join(", ", parts);
    }

    /// <summary>The level of <paramref name="element"/> (its LevelId, a level parameter or its view's level), or null.</summary>
    public static Level? LevelOf(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var document = element.Document;
        try
        {
            if (element.LevelId is { } levelId && levelId != ElementId.InvalidElementId && document.GetElement(levelId) is Level direct)
            {
                return direct;
            }

            foreach (var parameter in new[]
            {
                BuiltInParameter.FAMILY_LEVEL_PARAM, BuiltInParameter.SCHEDULE_LEVEL_PARAM, BuiltInParameter.WALL_BASE_CONSTRAINT,
                BuiltInParameter.STAIRS_BASE_LEVEL_PARAM, BuiltInParameter.ROOF_BASE_LEVEL_PARAM, BuiltInParameter.FAMILY_BASE_LEVEL_PARAM,
                BuiltInParameter.LEVEL_PARAM,
            })
            {
                if (IdParam(element, parameter) is { } id && document.GetElement(id) is Level level)
                {
                    return level;
                }
            }

            if (element.OwnerViewId is { } viewId && viewId != ElementId.InvalidElementId && document.GetElement(viewId) is View { GenLevel: { } viewLevel })
            {
                return viewLevel;
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            // No level.
        }

        return null;
    }

    /// <summary>"Family: Type" of the element's type ("Basic Wall: Brick 9\""), the type name alone, or null.</summary>
    public static string? TypeLabel(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        try
        {
            var typeId = element.GetTypeId();
            if (typeId == ElementId.InvalidElementId || element.Document.GetElement(typeId) is not ElementType type)
            {
                return null;
            }

            return TypeLabel(type);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }

    /// <summary>"Family: Type" of <paramref name="type"/>, or its name when it has no family name.</summary>
    public static string TypeLabel(ElementType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var family = type.FamilyName;
        return string.IsNullOrWhiteSpace(family) ? type.Name : family + ": " + type.Name;
    }

    /// <summary>The model bounding box {min, max, size} of <paramref name="element"/>, or null.</summary>
    public static JsonObject? Box(Element element)
    {
        try
        {
            return BoxJson(element.get_BoundingBox(null));
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }

    /// <summary>{min, max, size "W x D x H"} of a box in model coordinates, or null.</summary>
    public static JsonObject? BoxJson(BoundingBoxXYZ? box)
    {
        if (box is null)
        {
            return null;
        }

        var (min, max) = ModelExtents(box);
        return new JsonObject
        {
            ["min"] = RevitUnits.Point(min),
            ["max"] = RevitUnits.Point(max),
            ["size"] = $"{RevitUnits.FeetInchText(max.X - min.X)} x {RevitUnits.FeetInchText(max.Y - min.Y)} x {RevitUnits.FeetInchText(max.Z - min.Z)}",
        };
    }

    /// <summary>The axis-aligned model-coordinate extents of a (possibly transformed) box: all eight corners transformed.</summary>
    public static (XYZ Min, XYZ Max) ModelExtents(BoundingBoxXYZ box)
    {
        ArgumentNullException.ThrowIfNull(box);
        var transform = box.Transform;
        if (transform is null || transform.IsIdentity)
        {
            return (box.Min, box.Max);
        }

        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
        foreach (var x in new[] { box.Min.X, box.Max.X })
        {
            foreach (var y in new[] { box.Min.Y, box.Max.Y })
            {
                foreach (var z in new[] { box.Min.Z, box.Max.Z })
                {
                    var p = transform.OfPoint(new XYZ(x, y, z));
                    minX = Math.Min(minX, p.X);
                    minY = Math.Min(minY, p.Y);
                    minZ = Math.Min(minZ, p.Z);
                    maxX = Math.Max(maxX, p.X);
                    maxY = Math.Max(maxY, p.Y);
                    maxZ = Math.Max(maxZ, p.Z);
                }
            }
        }

        return (new XYZ(minX, minY, minZ), new XYZ(maxX, maxY, maxZ));
    }

    /// <summary>An area in square feet as {sqft, sqm}.</summary>
    public static JsonObject Area(double squareFeet) => new()
    {
        ["sqft"] = Math.Round(squareFeet, 2),
        ["sqm"] = Math.Round(squareFeet * SquareMetresPerSquareFoot, 2),
    };

    /// <summary>A double parameter (internal units), or null when missing, empty or not a number.</summary>
    public static double? DoubleParam(Element element, BuiltInParameter parameter)
    {
        try
        {
            var value = element.get_Parameter(parameter);
            return value is { HasValue: true, StorageType: StorageType.Double } ? value.AsDouble() : null;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }

    /// <summary>A double parameter looked up by name (instance parameters first), or null.</summary>
    public static double? DoubleParam(Element element, string name)
    {
        try
        {
            var value = element.LookupParameter(name);
            return value is { HasValue: true, StorageType: StorageType.Double } ? value.AsDouble() : null;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }

    /// <summary>An element-id parameter, or null when missing or empty.</summary>
    public static ElementId? IdParam(Element element, BuiltInParameter parameter)
    {
        try
        {
            var value = element.get_Parameter(parameter);
            if (value is { HasValue: true, StorageType: StorageType.ElementId } && value.AsElementId() is { } id && id != ElementId.InvalidElementId)
            {
                return id;
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            // Missing.
        }

        return null;
    }

    /// <summary>A parameter as Revit formats it ("Wall Centerline", "12' - 6\""), or null.</summary>
    public static string? ValueText(Element element, BuiltInParameter parameter)
    {
        try
        {
            var value = element.get_Parameter(parameter);
            if (value is null || !value.HasValue)
            {
                return null;
            }

            return value.StorageType == StorageType.String ? value.AsString() : value.AsValueString();
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }

    /// <summary>The name of the level with id <paramref name="id"/>, or null.</summary>
    public static string? LevelName(Document document, ElementId? id) =>
        id is not null && id != ElementId.InvalidElementId && document.GetElement(id) is Level level ? level.Name : null;

    /// <summary>"Bedroom 1 (101)" for a room, or null.</summary>
    public static string? RoomLabel(Room? room)
    {
        if (room is null)
        {
            return null;
        }

        var name = RoomName(room);
        var number = room.Number;
        return string.IsNullOrWhiteSpace(number) ? name : $"{name} ({number})";
    }

    /// <summary>The room's name without its number.</summary>
    public static string RoomName(Room room)
    {
        ArgumentNullException.ThrowIfNull(room);
        return ValueText(room, BuiltInParameter.ROOM_NAME) is { Length: > 0 } name ? name : room.Name;
    }

    /// <summary>Width and height of a door or window: instance parameters first, then its type's ("Width", "Height").</summary>
    public static (double? Width, double? Height) OpeningSize(FamilyInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var isDoor = InspectCategories.Of(instance) == BuiltInCategory.OST_Doors;
        var widthParam = isDoor ? BuiltInParameter.DOOR_WIDTH : BuiltInParameter.WINDOW_WIDTH;
        var heightParam = isDoor ? BuiltInParameter.DOOR_HEIGHT : BuiltInParameter.WINDOW_HEIGHT;
        Element? symbol = null;
        try
        {
            symbol = instance.Symbol;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            // No type.
        }

        double? Read(BuiltInParameter specific, string name)
        {
            foreach (var element in symbol is null ? new[] { (Element)instance } : [instance, symbol])
            {
                if ((DoubleParam(element, specific) ?? DoubleParam(element, specific == widthParam ? BuiltInParameter.FAMILY_WIDTH_PARAM : BuiltInParameter.FAMILY_HEIGHT_PARAM) ?? DoubleParam(element, name)) is { } value && value > 0)
                {
                    return value;
                }
            }

            return null;
        }

        return (Read(widthParam, "Width"), Read(heightParam, "Height"));
    }

    /// <summary>The total thickness of a host type (compound structure width), or null.</summary>
    public static double? HostThickness(Element? type)
    {
        if (type is not HostObjAttributes host)
        {
            return null;
        }

        try
        {
            return host.GetCompoundStructure()?.GetWidth();
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }

    private static void Common(JsonObject json, Element element, bool withLevel = true)
    {
        if (TypeLabel(element) is { } type)
        {
            json["type"] = type;
        }

        if (withLevel && LevelOf(element) is { } level)
        {
            json["level"] = level.Name;
        }
    }

    private static void Wall(JsonObject json, Wall wall)
    {
        Common(json, wall, withLevel: false);
        var document = wall.Document;
        json["kind"] = wall.WallType?.Kind.ToString();
        if (wall.Location is LocationCurve { Curve: { } curve })
        {
            AddCurve(json, curve);
        }

        json["thickness"] = RevitUnits.Length(wall.Width);
        if (DoubleParam(wall, BuiltInParameter.WALL_USER_HEIGHT_PARAM) is { } height)
        {
            json["height"] = RevitUnits.Length(height);
        }

        json["baseLevel"] = LevelName(document, IdParam(wall, BuiltInParameter.WALL_BASE_CONSTRAINT) ?? wall.LevelId);
        if (DoubleParam(wall, BuiltInParameter.WALL_BASE_OFFSET) is { } baseOffset && Math.Abs(baseOffset) > 1e-9)
        {
            json["baseOffset"] = RevitUnits.Length(baseOffset);
        }

        json["topLevel"] = LevelName(document, IdParam(wall, BuiltInParameter.WALL_HEIGHT_TYPE)) ?? "unconnected";
        if (IdParam(wall, BuiltInParameter.WALL_HEIGHT_TYPE) is not null && DoubleParam(wall, BuiltInParameter.WALL_TOP_OFFSET) is { } topOffset && Math.Abs(topOffset) > 1e-9)
        {
            json["topOffset"] = RevitUnits.Length(topOffset);
        }

        if (ValueText(wall, BuiltInParameter.WALL_KEY_REF_PARAM) is { Length: > 0 } locationLine)
        {
            json["locationLine"] = locationLine;
        }

        if (wall.Flipped)
        {
            json["flipped"] = true;
        }
    }

    private static void Opening(JsonObject json, FamilyInstance instance)
    {
        Common(json, instance);
        if (instance.Host is { } host)
        {
            json["host"] = RevitIds.Text(host.Id);
        }

        if (instance.Location is LocationPoint { Point: { } point })
        {
            json["point"] = RevitUnits.Point(point);
            if (instance.Host is Wall { Location: LocationCurve { Curve: Line line } })
            {
                var start = line.GetEndPoint(0);
                var direction = line.Direction;
                var along = (point - start).DotProduct(direction);
                json["alongWall"] = RevitUnits.Length(along);
            }
        }

        var (width, height) = OpeningSize(instance);
        if (width is { } w)
        {
            json["width"] = RevitUnits.Length(w);
        }

        if (height is { } h)
        {
            json["height"] = RevitUnits.Length(h);
        }

        if (DoubleParam(instance, BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM) is { } sill)
        {
            json["sill"] = RevitUnits.Length(sill);
        }

        if (DoubleParam(instance, BuiltInParameter.INSTANCE_HEAD_HEIGHT_PARAM) is { } head)
        {
            json["head"] = RevitUnits.Length(head);
        }

        json["handFlipped"] = instance.HandFlipped;
        json["facingFlipped"] = instance.FacingFlipped;
        try
        {
            if (RoomLabel(instance.FromRoom) is { } from)
            {
                json["fromRoom"] = from;
            }

            if (RoomLabel(instance.ToRoom) is { } to)
            {
                json["toRoom"] = to;
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            // Rooms are not computed for this instance.
        }
    }

    private static void RoomSummary(JsonObject json, Room room, bool detailed)
    {
        json["name"] = RoomName(room);
        json["number"] = room.Number;
        json["level"] = room.Level?.Name;
        var placed = room.Location is LocationPoint;
        var area = room.Area;
        json["area"] = Area(area);
        json["perimeter"] = RevitUnits.Length(room.Perimeter);
        if (room.Location is LocationPoint { Point: { } point })
        {
            json["point"] = RevitUnits.Point(point);
        }

        json["placed"] = placed;
        json["enclosed"] = placed && area > 1e-6;
        if (room.UnboundedHeight > 1e-9)
        {
            json["height"] = RevitUnits.Length(room.UnboundedHeight);
        }

        if (Box(room) is { } box)
        {
            json["bbox"] = box;
        }

        if (detailed && placed && area > 1e-6)
        {
            json["boundary"] = RoomBoundary(room, out var truncated);
            if (truncated)
            {
                json["boundaryTruncated"] = true;
            }
        }
    }

    // The room's boundary loops (start point of each segment), at most 200 points in all.
    private static JsonArray RoomBoundary(Room room, out bool truncated)
    {
        const int maxPoints = 200;
        var loops = new JsonArray();
        truncated = false;
        try
        {
            var segments = room.GetBoundarySegments(new SpatialElementBoundaryOptions());
            if (segments is null)
            {
                return loops;
            }

            var points = 0;
            foreach (var loop in segments)
            {
                if (points >= maxPoints)
                {
                    truncated = true;
                    break;
                }

                var corners = new JsonArray();
                foreach (var segment in loop)
                {
                    if (points >= maxPoints)
                    {
                        truncated = true;
                        break;
                    }

                    points++;
                    var start = segment.GetCurve().GetEndPoint(0);
                    corners.Add(RevitUnits.PointInput(start));
                }

                if (corners.Count > 0)
                {
                    loops.Add(corners);
                }
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            CopilotLog.Info($"Room {room.Id.Value} boundary unreadable: {ex.Message}");
        }

        return loops;
    }

    private static void Slab(JsonObject json, Element element)
    {
        Common(json, element);
        var document = element.Document;
        var type = document.GetElement(element.GetTypeId());
        var thicknessParam = element switch
        {
            Floor => BuiltInParameter.FLOOR_ATTR_THICKNESS_PARAM,
            RoofBase => BuiltInParameter.ROOF_ATTR_THICKNESS_PARAM,
            _ => BuiltInParameter.CEILING_THICKNESS,
        };
        if ((DoubleParam(element, thicknessParam) ?? (type is null ? null : DoubleParam(type, thicknessParam)) ?? HostThickness(type)) is { } thickness && thickness > 0)
        {
            json["thickness"] = RevitUnits.Length(thickness);
        }

        var offsetParam = element switch
        {
            Floor => BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM,
            RoofBase => BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM,
            _ => BuiltInParameter.CEILING_HEIGHTABOVELEVEL_PARAM,
        };
        if (DoubleParam(element, offsetParam) is { } offset)
        {
            json["offset"] = RevitUnits.Length(offset);
        }

        if (DoubleParam(element, BuiltInParameter.HOST_AREA_COMPUTED) is { } area && area > 0)
        {
            json["area"] = Area(area);
        }

        if (element is RoofBase && ValueText(element, BuiltInParameter.ROOF_SLOPE) is { Length: > 0 } slope)
        {
            json["slope"] = slope;
        }

        if (Box(element) is { } box)
        {
            json["bbox"] = box;
        }
    }

    private static void StairsSummary(JsonObject json, Stairs stairs)
    {
        Common(json, stairs, withLevel: false);
        var document = stairs.Document;
        json["risers"] = stairs.ActualRisersNumber;
        json["treads"] = stairs.ActualTreadsNumber;
        json["riserHeight"] = RevitUnits.Length(stairs.ActualRiserHeight);
        json["treadDepth"] = RevitUnits.Length(stairs.ActualTreadDepth);
        json["height"] = RevitUnits.Length(stairs.Height);
        json["baseLevel"] = LevelName(document, IdParam(stairs, BuiltInParameter.STAIRS_BASE_LEVEL_PARAM));
        json["topLevel"] = LevelName(document, IdParam(stairs, BuiltInParameter.STAIRS_TOP_LEVEL_PARAM));
        try
        {
            var widths = stairs.GetStairsRuns()
                .Select(id => document.GetElement(id) as StairsRun)
                .Where(run => run is not null)
                .Select(run => run!.ActualRunWidth)
                .ToList();
            if (widths.Count > 0)
            {
                json["runs"] = widths.Count;
                json["runWidth"] = RevitUnits.Length(widths.Max());
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            // Runs unreadable (a stair still being edited).
        }

        if (Box(stairs) is { } box)
        {
            json["bbox"] = box;
        }
    }

    private static void Instance(JsonObject json, FamilyInstance instance)
    {
        Common(json, instance);
        switch (instance.Location)
        {
            case LocationPoint { Point: { } point } location:
                json["point"] = RevitUnits.Point(point);
                try
                {
                    var degrees = Math.Round(location.Rotation * 180.0 / Math.PI, 2) % 360;
                    if (Math.Abs(degrees) > 1e-6)
                    {
                        json["rotation"] = degrees;
                    }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException)
                {
                    // No rotation for this location.
                }

                break;
            case LocationCurve { Curve: { } curve }:
                AddCurve(json, curve);
                break;
        }

        if (instance.Host is { } host and not Level)
        {
            json["host"] = RevitIds.Text(host.Id);
        }

        if ((DoubleParam(instance, BuiltInParameter.INSTANCE_ELEVATION_PARAM) ?? DoubleParam(instance, BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM)) is { } offset && Math.Abs(offset) > 1e-9)
        {
            json["offset"] = RevitUnits.Length(offset);
        }

        var document = instance.Document;
        if (LevelName(document, IdParam(instance, BuiltInParameter.FAMILY_TOP_LEVEL_PARAM)) is { } top)
        {
            json["baseLevel"] = LevelName(document, IdParam(instance, BuiltInParameter.FAMILY_BASE_LEVEL_PARAM));
            json["topLevel"] = top;
        }

        if (instance.HandFlipped)
        {
            json["handFlipped"] = true;
        }

        if (instance.FacingFlipped)
        {
            json["facingFlipped"] = true;
        }

        if (Box(instance) is { } box)
        {
            json["size"] = box["size"]?.GetValue<string>();
        }
    }

    private static void Text(JsonObject json, TextNote note)
    {
        json["text"] = Shorten(note.Text?.Trim() ?? string.Empty, 200);
        json["position"] = RevitUnits.Point(note.Coord);
        if (TypeLabel(note) is { } type)
        {
            json["type"] = type;
        }

        if (note.Document.GetElement(note.OwnerViewId) is View view)
        {
            json["view"] = view.Name;
        }
    }

    private static void ViewSummary(JsonObject json, View view)
    {
        json["name"] = view.Name;
        json["viewType"] = view.ViewType.ToString();
        if (view.GenLevel is { } level)
        {
            json["level"] = level.Name;
        }

        if (view.IsTemplate)
        {
            json["template"] = true;
        }
        else
        {
            try
            {
                json["scale"] = view.Scale;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // Views without a scale (schedules).
            }
        }
    }

    private static void DimensionSummary(JsonObject json, Dimension dimension)
    {
        try
        {
            // ValueString is null for spot dimensions and for strings of more than one segment: list the segments then.
            if (dimension.ValueString is { } value)
            {
                json["value"] = value;
            }
            else if (dimension.NumberOfSegments > 1)
            {
                json["segments"] = dimension.NumberOfSegments;
                json["values"] = new JsonArray([.. dimension.Segments.Cast<DimensionSegment>().Select(s => (JsonNode?)s.ValueString)]);
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            json["segments"] = dimension.NumberOfSegments;
        }

        if (TypeLabel(dimension) is { } type)
        {
            json["type"] = type;
        }

        if (dimension.Document.GetElement(dimension.OwnerViewId) is View view)
        {
            json["view"] = view.Name;
        }
    }

    private static void CurveSummary(JsonObject json, CurveElement curve)
    {
        if (curve.GeometryCurve is { } geometry)
        {
            AddCurve(json, geometry);
        }

        if (curve.LineStyle is { } style)
        {
            json["lineStyle"] = style.Name;
        }

        if (curve.Document.GetElement(curve.OwnerViewId) is View view)
        {
            json["view"] = view.Name;
        }
        else if (LevelOf(curve) is { } level)
        {
            json["level"] = level.Name;
        }
    }

    private static void Generic(JsonObject json, Element element)
    {
        if (!string.IsNullOrWhiteSpace(element.Name))
        {
            json["name"] = element.Name;
        }

        Common(json, element);
        switch (element.Location)
        {
            case LocationPoint { Point: { } point }:
                json["point"] = RevitUnits.Point(point);
                break;
            case LocationCurve { Curve: { } curve }:
                AddCurve(json, curve);
                break;
        }

        if (Box(element) is { } box)
        {
            json["bbox"] = box;
        }
    }

    private static void AddCurve(JsonObject json, Curve curve)
    {
        if (!curve.IsBound)
        {
            return;
        }

        json["start"] = RevitUnits.Point(curve.GetEndPoint(0));
        json["end"] = RevitUnits.Point(curve.GetEndPoint(1));
        json["length"] = RevitUnits.Length(curve.Length);
        if (curve is Arc arc)
        {
            json["arc"] = new JsonObject { ["center"] = RevitUnits.Point(arc.Center), ["radius"] = RevitUnits.Length(arc.Radius) };
        }
    }

    private static string? Str(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

    private static string? FtIn(JsonNode? node) => node is JsonObject length ? Str(length["ftIn"]) : null;

    private static string Shorten(string text, int max)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= max ? line : line[..(max - 1)].TrimEnd() + "…";
    }
}
