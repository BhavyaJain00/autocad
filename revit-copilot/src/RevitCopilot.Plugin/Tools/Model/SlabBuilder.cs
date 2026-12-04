using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace RevitCopilot.Plugin.Tools.Model;

/// <summary>
/// create_elements items drawn from a closed outline: "floor" (with holes, e.g. the stair opening), "ceiling" and
/// "roof" (a footprint roof: flat, hip or gable, with slope and overhang; the overhang grows the outline outward).
/// </summary>
internal static class SlabBuilder
{
    /// <summary>Default ceiling height above its level (feet).</summary>
    public const double DefaultCeilingHeight = 9.0;

    /// <summary>Default slope of hip and gable roofs (degrees).</summary>
    public const double DefaultSlope = 30.0;

    /// <summary>A floor (slab) on a level.</summary>
    public static ItemOutcome BuildFloor(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        var level = session.LevelOf(item);
        var outline = ModelSession.OpenPolygon(item.Points("outline"));
        var holes = item.Polygons("holes").Select(ModelSession.OpenPolygon).ToList();
        var loops = Loops(item, outline, holes, ModelSession.Z(level));
        var type = TypeFinder.Floor(session, item);
        var floor = Floor.Create(doc, loops, type.Id, level.Id)
            ?? throw item.Error("Revit did not create the floor. Check that the outline does not cross itself.");
        session.Created(floor.Id);
        var offset = item.Length("offset");
        if (offset is { } height && !ModelSession.TrySet(floor, BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM, height))
        {
            session.Note("the offset could not be set on this floor.");
        }

        var summary = new JsonObject
        {
            ["floorType"] = TypeFinder.Display(type),
            ["thickness"] = RevitUnits.Length(TypeFinder.Width(type)),
            ["level"] = level.Name,
        };
        if (offset is { } shown && Math.Abs(shown) > 1e-9)
        {
            summary["offset"] = RevitUnits.Length(shown);
        }

        Describe(summary, outline, holes);
        return new ItemOutcome([floor.Id], summary);
    }

    /// <summary>A ceiling on a level at a height above it.</summary>
    public static ItemOutcome BuildCeiling(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        var level = session.LevelOf(item);
        var outline = ModelSession.OpenPolygon(item.Points("outline"));
        var holes = item.Polygons("holes").Select(ModelSession.OpenPolygon).ToList();
        var loops = Loops(item, outline, holes, ModelSession.Z(level));
        var type = TypeFinder.Ceiling(session, item);
        var ceiling = Ceiling.Create(doc, loops, type.Id, level.Id)
            ?? throw item.Error("Revit did not create the ceiling. Check that the outline does not cross itself.");
        session.Created(ceiling.Id);
        var height = item.Length("height");
        if (height is null)
        {
            height = DefaultCeilingHeight;
            if (session.LevelAbove(level) is { } above && above.Elevation - level.Elevation - 0.5 < height)
            {
                height = Math.Max(0.5, above.Elevation - level.Elevation - 0.5);
            }
        }

        if (!ModelSession.TrySet(ceiling, BuiltInParameter.CEILING_HEIGHTABOVELEVEL_PARAM, height.Value))
        {
            session.Note("the ceiling height could not be set.");
        }

        var summary = new JsonObject
        {
            ["ceilingType"] = TypeFinder.Display(type),
            ["level"] = level.Name,
            ["height"] = RevitUnits.Length(height.Value),
        };
        Describe(summary, outline, holes);
        return new ItemOutcome([ceiling.Id], summary);
    }

    /// <summary>A footprint roof: flat (no sloped edge), hip (every edge sloped) or gable (gable_edges stay vertical).</summary>
    public static ItemOutcome BuildRoof(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        var level = session.LevelOf(item);
        var outline = ModelSession.OpenPolygon(item.Points("outline"));
        if (outline.Count < 3)
        {
            throw item.FieldError("outline", "needs at least 3 different points.");
        }

        var kind = item.Choice("kind", ItemArgs.RoofKinds) ?? "flat";
        var slope = item.Slope("slope");
        if (kind == "flat" && slope is not null)
        {
            session.Note("slope was ignored for a flat roof (give kind hip or gable for a sloped roof).");
        }

        var degrees = slope ?? DefaultSlope;
        var gables = kind == "gable" ? GableEdges(item, outline) : [];
        if (kind != "gable" && item.Has("gable_edges"))
        {
            session.Note("gable_edges was ignored (kind is not gable).");
        }

        var overhang = item.Length("overhang") ?? 0;
        var footprint = overhang > 1e-9 ? Grow(outline, overhang) : outline;
        var curves = new CurveArray();
        foreach (var line in ModelSession.Segments(item, "outline", footprint, closed: true, ModelSession.Z(level)))
        {
            curves.Append(line);
        }

        var type = TypeFinder.Roof(session, item);
        var roof = doc.Create.NewFootPrintRoof(curves, level, type, out var mapping)
            ?? throw item.Error("Revit did not create the roof. Check that the outline does not cross itself.");
        session.Created(roof.Id);
        var index = 0;
        var sloped = 0;
        foreach (ModelCurve edge in mapping)
        {
            var definesSlope = kind == "hip" || (kind == "gable" && !gables.Contains(index));
            roof.set_DefinesSlope(edge, definesSlope);
            if (definesSlope)
            {
                roof.set_SlopeAngle(edge, Math.Tan(degrees * Math.PI / 180.0));
                sloped++;
            }

            index++;
        }

        var offset = item.Length("offset");
        if (offset is { } height && !ModelSession.TrySet(roof, BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM, height))
        {
            session.Note("the offset could not be set on this roof.");
        }

        var summary = new JsonObject
        {
            ["roofType"] = TypeFinder.Display(type),
            ["thickness"] = RevitUnits.Length(TypeFinder.Width(type)),
            ["kind"] = kind,
            ["level"] = level.Name,
        };
        if (kind != "flat")
        {
            summary["slopeDegrees"] = Math.Round(degrees, 2);
            summary["slopeRiseIn12"] = Math.Round(Math.Tan(degrees * Math.PI / 180.0) * 12.0, 2);
            summary["slopedEdges"] = sloped;
        }

        if (gables.Count > 0)
        {
            summary["gableEdges"] = new JsonArray([.. gables.Order().Select(g => (JsonNode)g)]);
        }

        if (overhang > 1e-9)
        {
            summary["overhang"] = RevitUnits.Length(overhang);
        }

        if (offset is { } shown && Math.Abs(shown) > 1e-9)
        {
            summary["offset"] = RevitUnits.Length(shown);
        }

        summary["footprintArea"] = ModelSession.Area(Math.Abs(ModelSession.SignedArea(footprint)));
        summary["bbox"] = ModelSession.Box(footprint);
        return new ItemOutcome([roof.Id], summary);
    }

    /// <summary>The polygon grown outward by <paramref name="distance"/> (edges moved out, corners mitred).</summary>
    public static List<XYZ> Grow(IReadOnlyList<XYZ> polygon, double distance)
    {
        var count = polygon.Count;
        var counterClockwise = ModelSession.SignedArea(polygon) > 0;
        var starts = new XYZ[count];
        var directions = new XYZ[count];
        for (var i = 0; i < count; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % count];
            var direction = ModelSession.FlatUnit(b - a);
            var outward = counterClockwise ? new XYZ(direction.Y, -direction.X, 0) : new XYZ(-direction.Y, direction.X, 0);
            starts[i] = ModelSession.Flat(a) + (outward * distance);
            directions[i] = direction;
        }

        var result = new List<XYZ>(count);
        for (var i = 0; i < count; i++)
        {
            var previous = (i + count - 1) % count;
            var cross = Cross(directions[previous], directions[i]);
            if (Math.Abs(cross) < 1e-9)
            {
                result.Add(starts[i]);
                continue;
            }

            var t = Cross(starts[i] - starts[previous], directions[i]) / cross;
            result.Add(starts[previous] + (directions[previous] * t));
        }

        return result;
    }

    private static double Cross(XYZ a, XYZ b) => (a.X * b.Y) - (a.Y * b.X);

    private static List<CurveLoop> Loops(ItemArgs item, List<XYZ> outline, List<List<XYZ>> holes, double z)
    {
        var loops = new List<CurveLoop> { ModelSession.Loop(item, "outline", outline, z) };
        for (var i = 0; i < holes.Count; i++)
        {
            foreach (var point in holes[i])
            {
                if (!WallBuilder.Inside(outline, point))
                {
                    throw item.FieldError(
                        string.Create(CultureInfo.InvariantCulture, $"holes[{i}]"),
                        $"the point {RevitUnits.PointInput(point)} is outside the outline; a hole must lie inside it.");
                }
            }

            loops.Add(ModelSession.Loop(item, string.Create(CultureInfo.InvariantCulture, $"holes[{i}]"), holes[i], z));
        }

        return loops;
    }

    private static void Describe(JsonObject summary, List<XYZ> outline, List<List<XYZ>> holes)
    {
        var area = Math.Abs(ModelSession.SignedArea(outline)) - holes.Sum(h => Math.Abs(ModelSession.SignedArea(h)));
        summary["area"] = ModelSession.Area(area);
        summary["bbox"] = ModelSession.Box(outline);
        summary["corners"] = outline.Count;
        if (holes.Count > 0)
        {
            summary["holes"] = holes.Count;
        }
    }

    private static HashSet<int> GableEdges(ItemArgs item, List<XYZ> outline)
    {
        var count = outline.Count;
        var given = item.Integers("gable_edges");
        if (given.Count > 0)
        {
            foreach (var edge in given)
            {
                if (edge < 0 || edge >= count)
                {
                    throw item.FieldError("gable_edges", string.Create(CultureInfo.InvariantCulture, $"edge {edge} does not exist: the outline has edges 0-{count - 1} (edge i runs from point i to point i+1)."));
                }
            }

            return [.. given];
        }

        if (count != 4)
        {
            throw item.FieldError("gable_edges", "required for a gable roof whose outline is not 4-sided: list the edges that end in a vertical gable (edge i runs from point i to point i+1).");
        }

        double Length(int i) => ModelSession.Flat(outline[i]).DistanceTo(ModelSession.Flat(outline[(i + 1) % count]));
        return Length(0) + Length(2) <= Length(1) + Length(3) ? [0, 2] : [1, 3];
    }
}
