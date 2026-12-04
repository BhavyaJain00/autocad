using System.Text.Json.Nodes;
using Autodesk.Revit.DB;

namespace RevitCopilot.Plugin.Tools.Model;

/// <summary>
/// create_elements items "wall" (one wall from - to) and "walls" (a chain through points, optionally closed; each wall
/// appears on its own in Watch mode). The given line is the wall's location line: its centre line by default, or the
/// exterior / interior face (location_line) - the wall body then lies beside the line. Height: unconnected height,
/// or up to top_level, else up to the next level above, else 10'.
/// </summary>
internal static class WallBuilder
{
    /// <summary>Default unconnected height when there is no level above (feet).</summary>
    public const double DefaultHeight = 10.0;

    /// <summary>One wall.</summary>
    public static ItemOutcome BuildWall(ModelSession session, ItemArgs item)
    {
        var options = Read(session, item);
        var from = item.RequirePoint("from");
        var to = item.RequirePoint("to");
        if (ModelSession.Flat(from).DistanceTo(ModelSession.Flat(to)) < 0.0026)
        {
            throw item.Error("from and to are the same point.");
        }

        var wall = Create(session, item, options, from, to);
        session.Doc.Regenerate();
        var summary = Common(wall, options);
        foreach (var (key, value) in Describe(wall))
        {
            summary[key] = value?.DeepClone();
        }

        return new ItemOutcome([wall.Id], summary);
    }

    /// <summary>A chain of walls through points (closed: back to the first point).</summary>
    public static ItemOutcome BuildWalls(ModelSession session, ItemArgs item)
    {
        var options = Read(session, item);
        var closed = item.Bool("closed") ?? false;
        var points = closed ? ModelSession.OpenPolygon(item.Points("points")) : [.. item.Points("points")];
        var segments = ModelSession.Segments(item, "points", points, closed, 0);
        var walls = new List<Wall>();
        for (var i = 0; i < segments.Count; i++)
        {
            var a = segments[i].GetEndPoint(0);
            var b = segments[i].GetEndPoint(1);
            walls.Add(Create(session, item, options, a, b));
            if (i < segments.Count - 1)
            {
                session.Step();
            }
        }

        session.Doc.Regenerate();
        var summary = Common(walls[0], options);
        summary["count"] = walls.Count;
        summary["closed"] = closed;
        summary["totalLength"] = RevitUnits.Length(walls.Sum(w => (w.Location as LocationCurve)?.Curve.Length ?? 0));
        summary["walls"] = new JsonArray([.. walls.Select(w => (JsonNode)Describe(w))]);
        if (closed)
        {
            summary["direction"] = ModelSession.SignedArea(points) < 0 ? "clockwise" : "counter-clockwise";
            var mid = (segments[0].GetEndPoint(0) + segments[0].GetEndPoint(1)) / 2.0;
            var probe = ModelSession.Flat(mid) + (ModelSession.FlatUnit(walls[0].Orientation) * 0.5);
            var outward = !Inside(points, probe);
            summary["exteriorFacesOut"] = outward;
            if (!outward)
            {
                session.Note("the walls' exterior sides face INTO the outline. For outer walls list the points the other way round (clockwise seen from above) or set flip: true.");
            }
        }

        return new ItemOutcome([.. walls.Select(w => w.Id)], summary);
    }

    /// <summary>True when <paramref name="point"/> lies inside the plan polygon (ray casting).</summary>
    public static bool Inside(IReadOnlyList<XYZ> polygon, XYZ point)
    {
        var inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            var a = polygon[i];
            var b = polygon[j];
            if ((a.Y > point.Y) != (b.Y > point.Y) &&
                point.X < ((b.X - a.X) * (point.Y - a.Y) / (b.Y - a.Y)) + a.X)
            {
                inside = !inside;
            }
        }

        return inside;
    }

    private static WallOptions Read(ModelSession session, ItemArgs item)
    {
        var level = session.LevelOf(item);
        var type = TypeFinder.Wall(session, item);
        var baseOffset = item.Length("base_offset") ?? 0;
        var topOffset = item.Length("top_offset") ?? 0;
        var height = item.Length("height");
        Level? top = null;
        if (item.Has("top_level"))
        {
            top = session.FindLevel(item.Node("top_level"), $"{item.Label}.top_level");
            if (height is not null)
            {
                session.Note("height was ignored because top_level is given.");
                height = null;
            }
        }
        else if (height is null)
        {
            top = session.LevelAbove(level);
            height = top is null ? DefaultHeight : null;
        }

        if (top is not null && top.Elevation + topOffset <= level.Elevation + baseOffset + ModelSession.Tolerance)
        {
            throw item.Error($"top_level '{top.Name}' ({RevitUnits.FeetInchText(top.Elevation)}) plus top_offset is not above the wall base on '{level.Name}' ({RevitUnits.FeetInchText(level.Elevation)}) plus base_offset. Give a higher top_level, or height.");
        }

        var locationName = item.Choice("location_line", ItemArgs.LocationLines) ?? "center";
        var locationLine = locationName switch
        {
            "core_center" => WallLocationLine.CoreCenterline,
            "exterior" => WallLocationLine.FinishFaceExterior,
            "interior" => WallLocationLine.FinishFaceInterior,
            "core_exterior" => WallLocationLine.CoreExterior,
            "core_interior" => WallLocationLine.CoreInterior,
            _ => WallLocationLine.WallCenterline,
        };
        return new WallOptions(level, type, height, top, topOffset, baseOffset, locationLine, locationName, item.Bool("structural") ?? false, item.Bool("flip") ?? false);
    }

    private static Wall Create(ModelSession session, ItemArgs item, WallOptions options, XYZ from, XYZ to)
    {
        var doc = session.Doc;
        var z = ModelSession.Z(options.Level);
        var line = Line.CreateBound(new XYZ(from.X, from.Y, z), new XYZ(to.X, to.Y, z));
        var height = options.Height ?? (options.TopLevel!.Elevation + options.TopOffset - (options.Level.Elevation + options.BaseOffset));
        var wall = Wall.Create(doc, line, options.Type.Id, options.Level.Id, height, options.BaseOffset, options.Flip, options.Structural)
            ?? throw item.Error("Revit did not create the wall. Check the points and the level.");
        session.Created(wall.Id);
        if (options.TopLevel is not null)
        {
            ModelSession.TrySet(wall, BuiltInParameter.WALL_HEIGHT_TYPE, options.TopLevel.Id);
            ModelSession.TrySet(wall, BuiltInParameter.WALL_TOP_OFFSET, options.TopOffset);
        }

        if (options.LocationLine != WallLocationLine.WallCenterline)
        {
            // Revit keeps the wall where it is and moves its location line to the chosen face or core line; then put
            // that line on the given points (moving the wall body beside them). The wall's ends must not join while it
            // moves (a joined neighbour, e.g. the previous wall of a chain, would be dragged off its points); they are
            // allowed to join again once the wall is in place.
            WallUtils.DisallowWallJoinAtEnd(wall, 0);
            WallUtils.DisallowWallJoinAtEnd(wall, 1);
            try
            {
                var parameter = wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM);
                if (parameter is null || parameter.IsReadOnly || !parameter.Set((int)options.LocationLine))
                {
                    session.Note("location_line could not be set on this wall type; the wall is centred on the line.");
                    return wall;
                }

                doc.Regenerate();
                if (wall.Location is LocationCurve { Curve: Line current } location)
                {
                    var cz = current.GetEndPoint(0).Z;
                    var wanted = Line.CreateBound(new XYZ(from.X, from.Y, cz), new XYZ(to.X, to.Y, cz));
                    if (!current.GetEndPoint(0).IsAlmostEqualTo(wanted.GetEndPoint(0)) || !current.GetEndPoint(1).IsAlmostEqualTo(wanted.GetEndPoint(1)))
                    {
                        location.Curve = wanted;
                    }
                }
            }
            finally
            {
                WallUtils.AllowWallJoinAtEnd(wall, 0);
                WallUtils.AllowWallJoinAtEnd(wall, 1);
            }
        }

        return wall;
    }

    private static JsonObject Common(Wall wall, WallOptions options)
    {
        var summary = new JsonObject
        {
            ["wallType"] = TypeFinder.Display(options.Type),
            ["thickness"] = RevitUnits.Length(wall.Width),
            ["baseLevel"] = options.Level.Name,
        };
        if (Math.Abs(options.BaseOffset) > 1e-9)
        {
            summary["baseOffset"] = RevitUnits.Length(options.BaseOffset);
        }

        summary["top"] = options.TopLevel is { } top
            ? top.Name + (Math.Abs(options.TopOffset) > 1e-9 ? " + " + RevitUnits.FeetInchText(options.TopOffset) : string.Empty)
            : "unconnected";
        if (ModelSession.Read(wall, BuiltInParameter.WALL_USER_HEIGHT_PARAM) is { } height)
        {
            summary["height"] = RevitUnits.Length(height);
        }

        summary["locationLine"] = options.LocationName;
        if (options.Structural)
        {
            summary["structural"] = true;
        }

        return summary;
    }

    private static JsonObject Describe(Wall wall)
    {
        var node = new JsonObject { ["id"] = RevitIds.Text(wall.Id) };
        if (wall.Location is LocationCurve { Curve: { } curve })
        {
            node["from"] = RevitUnits.Point(ModelSession.Flat(curve.GetEndPoint(0)));
            node["to"] = RevitUnits.Point(ModelSession.Flat(curve.GetEndPoint(1)));
            node["length"] = RevitUnits.Length(curve.Length);
        }

        node["exteriorSide"] = ModelSession.Compass(wall.Orientation);
        return node;
    }

    private sealed record WallOptions(
        Level Level,
        WallType Type,
        double? Height,
        Level? TopLevel,
        double TopOffset,
        double BaseOffset,
        WallLocationLine LocationLine,
        string LocationName,
        bool Structural,
        bool Flip);
}
