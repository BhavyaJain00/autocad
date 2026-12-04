using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.Plugin.Tools.Views;

/// <summary>
/// add_dimensions: dimension strings in plan views measured to wall faces (and grids). A line drawn across the walls
/// picks the walls it crosses; the dimension line is placed outside the building (or at the line). Inside a write only.
/// </summary>
internal static class Dimensioner
{
    /// <summary>The dimension kinds.</summary>
    public static readonly string[] Kinds = ["wall_chain", "overall", "points"];

    /// <summary>The side words.</summary>
    public static readonly string[] Sides = ["auto", "north", "south", "east", "west", "at_line"];

    /// <summary>Default distance from the outermost wall face to a chain dimension line (3'-6").</summary>
    public const double ChainOffset = 3.5;

    /// <summary>Default distance from the outermost wall face to an overall dimension line (3'-6" + 2'-6").</summary>
    public const double OverallOffset = 6.0;

    private const double Tolerance = 1.0 / 192; // 1/16"

    /// <summary>Makes one dimension string; returns its description for the result.</summary>
    /// <exception cref="ToolException">Not a plan view, too few references, or Revit refused.</exception>
    public static JsonObject Add(View view, ToolArguments item, string what, List<ElementId> created)
    {
        if (view is not ViewPlan || view.GenLevel is not { } level)
        {
            throw new ToolException($"add_dimensions works in floor / ceiling plans; '{view.Name}' is a {ViewLookup.TypeLabel(view.ViewType)}. Give view (e.g. \"Level 1\").");
        }

        var doc = view.Document;
        var kind = (item.GetStringOrNull("kind") ?? "wall_chain").Trim().ToLowerInvariant();
        if (!Kinds.Contains(kind))
        {
            throw new ToolException($"{what}.kind must be wall_chain, overall or points.");
        }

        var line = item.GetObject("line");
        var p0 = Flat(RevitUnits.ParsePoint(line.Node("from"), what + ".line.from"));
        var p1 = Flat(RevitUnits.ParsePoint(line.Node("to"), what + ".line.to"));
        if (p0.DistanceTo(p1) < 0.5)
        {
            throw new ToolException($"{what}.line: from and to must be at least 6\" apart (a line drawn across the walls to dimension).");
        }

        var dir = (p1 - p0).Normalize();
        var normal = new XYZ(-dir.Y, dir.X, 0);
        var walls = new FilteredElementCollector(doc, view.Id).OfClass(typeof(Wall)).Cast<Wall>().ToList();
        if (walls.Count == 0)
        {
            throw new ToolException($"No walls are visible in '{view.Name}', so there is nothing to dimension.");
        }

        var faces = new List<(double S, Reference Ref, string What)>();
        if (kind == "points")
        {
            if (!item.Has("points"))
            {
                throw new ToolException($"{what}: kind points needs points: [\"x,y\", ...] at the wall faces or grids to measure between.");
            }

            var candidates = Candidates(doc, walls, dir, normal, p0, insideOnly: false, p0, p1);
            candidates.AddRange(GridCandidates(doc, view, dir, p0));
            var i = 0;
            foreach (var node in item.GetArray("points"))
            {
                var point = Flat(RevitUnits.ParsePoint(node, $"{what}.points[{i++}]"));
                var s = (point - p0).DotProduct(dir);
                var best = candidates
                    .Where(c => c.Covers(point))
                    .Select(c => (Candidate: c, Distance: Math.Abs(c.S - s)))
                    .Where(x => x.Distance <= 2.0)
                    .OrderBy(x => x.Distance)
                    .FirstOrDefault();
                if (best.Candidate is null)
                {
                    throw new ToolException($"{what}: no wall face or grid within 2' of point {RevitUnits.PointInput(point)} (faces must be at right angles to the line). Check the point with list_elements category walls.");
                }

                faces.Add((best.Candidate.S, best.Candidate.Ref, best.Candidate.What));
            }
        }
        else
        {
            faces.AddRange(Candidates(doc, walls, dir, normal, p0, insideOnly: true, p0, p1).Select(c => (c.S, c.Ref, c.What)));
        }

        // One reference per position, in order along the line.
        var ordered = new List<(double S, Reference Ref, string What)>();
        foreach (var face in faces.OrderBy(f => f.S))
        {
            if (ordered.Count == 0 || face.S - ordered[^1].S > Tolerance)
            {
                ordered.Add(face);
            }
        }

        if (kind == "overall" && ordered.Count > 2)
        {
            ordered = [ordered[0], ordered[^1]];
        }

        if (ordered.Count < 2)
        {
            throw new ToolException($"{what}: the line crosses {(ordered.Count == 0 ? "no" : "only one")} wall face at right angles to it. Draw line across the walls (from outside the building to outside the other side), at right angles to them.");
        }

        // Where the dimension line goes: beyond the outermost wall face on the chosen side, or at the given line.
        var side = (item.GetStringOrNull("side") ?? (kind == "points" ? "at_line" : "auto")).Trim().ToLowerInvariant();
        var defaultOffset = kind switch
        {
            "overall" => OverallOffset,
            "points" => 0.0,
            _ => ChainOffset,
        };
        var offset = item.Has("offset") ? RevitUnits.ParseLength(item.Node("offset"), what + ".offset") : defaultOffset;
        var t0 = p0.DotProduct(normal);
        double t;
        if (side == "at_line")
        {
            t = t0 + offset;
        }
        else
        {
            var (tMin, tMax) = Extent(walls, level, normal);
            var positive = side switch
            {
                "north" => normal.Y > 0.1 ? true : normal.Y < -0.1 ? false : throw SideError(what, side),
                "south" => normal.Y < -0.1 ? true : normal.Y > 0.1 ? false : throw SideError(what, side),
                "east" => normal.X > 0.1 ? true : normal.X < -0.1 ? false : throw SideError(what, side),
                "west" => normal.X < -0.1 ? true : normal.X > 0.1 ? false : throw SideError(what, side),
                "auto" => Math.Abs(t0 - tMax) < Math.Abs(t0 - tMin),
                _ => throw new ToolException($"{what}.side must be one of {string.Join(", ", Sides)}."),
            };
            t = positive ? tMax + offset : tMin - offset;
        }

        var z = level.ProjectElevation;
        var sStart = ordered[0].S - 1.0;
        var sEnd = ordered[^1].S + 1.0;
        var a = p0 + (dir * sStart) + (normal * (t - t0));
        var b = p0 + (dir * sEnd) + (normal * (t - t0));
        var dimensionLine = Line.CreateBound(new XYZ(a.X, a.Y, z), new XYZ(b.X, b.Y, z));
        var references = new ReferenceArray();
        foreach (var face in ordered)
        {
            references.Append(face.Ref);
        }

        Dimension? dimension;
        try
        {
            dimension = doc.Create.NewDimension(view, dimensionLine, references);
        }
        catch (Exception ex) when (ViewLookup.IsRevitError(ex))
        {
            throw new ToolException($"{what}: Revit could not make the dimension ({ex.Message.Trim()}). Draw line straight across walls at right angles to them.", ex);
        }

        if (dimension is null)
        {
            throw new ToolException($"{what}: Revit did not make the dimension. Draw line straight across walls at right angles to them.");
        }

        created.Add(dimension.Id);
        view.Document.Regenerate();
        var segments = new JsonArray();
        double total = 0;
        if (dimension.NumberOfSegments > 1)
        {
            foreach (DimensionSegment segment in dimension.Segments)
            {
                var value = segment.Value is double v ? v : 0;
                total += value;
                segments.Add(RevitUnits.FeetInchText(value));
            }
        }
        else
        {
            total = dimension.Value is double v ? v : ordered[^1].S - ordered[0].S;
            segments.Add(RevitUnits.FeetInchText(total));
        }

        return new JsonObject
        {
            ["id"] = RevitIds.Text(dimension.Id),
            ["kind"] = kind,
            ["references"] = ViewText.Strings(ordered.Select(o => o.What)),
            ["segments"] = segments,
            ["total"] = RevitUnits.FeetInchText(total),
            ["dimensionLine"] = new JsonObject
            {
                ["from"] = RevitUnits.PointInput(a),
                ["to"] = RevitUnits.PointInput(b),
            },
        };
    }

    private static ToolException SideError(string what, string side) =>
        new($"{what}.side '{side}' does not fit this line: a line running east-west places its dimension north or south of the building; a line running north-south places it east or west.");

    private static XYZ Flat(XYZ p) => new(p.X, p.Y, 0);

    /// <summary>The span of the walls of <paramref name="level"/> (or all visible walls) along <paramref name="normal"/>.</summary>
    private static (double Min, double Max) Extent(List<Wall> walls, Level level, XYZ normal)
    {
        double min = double.MaxValue, max = double.MinValue;
        var own = walls.Where(w => w.LevelId == level.Id).ToList();
        foreach (var wall in own.Count > 0 ? own : walls)
        {
            if (wall.get_BoundingBox(null) is not { } box)
            {
                continue;
            }

            foreach (var x in new[] { box.Min.X, box.Max.X })
            {
                foreach (var y in new[] { box.Min.Y, box.Max.Y })
                {
                    var t = new XYZ(x, y, 0).DotProduct(normal);
                    min = Math.Min(min, t);
                    max = Math.Max(max, t);
                }
            }
        }

        return min > max ? (0, 0) : (min, max);
    }

    /// <summary>
    /// Wall side faces at right angles to the line: with <paramref name="insideOnly"/> only those of walls the segment
    /// <paramref name="a"/>-<paramref name="b"/> crosses; otherwise all, each with the wall's extent for point matching.
    /// </summary>
    private static List<Candidate> Candidates(Document doc, List<Wall> walls, XYZ dir, XYZ normal, XYZ origin, bool insideOnly, XYZ a, XYZ b)
    {
        var result = new List<Candidate>();
        foreach (var wall in walls)
        {
            if (wall.Location is not LocationCurve { Curve: Line centre })
            {
                continue;
            }

            var wallDir = Flat(centre.Direction).Normalize();
            if (Math.Abs(wallDir.DotProduct(dir)) > 0.02)
            {
                continue; // Not at right angles to the dimension line.
            }

            var half = wall.Width / 2;
            var s0 = Flat(centre.GetEndPoint(0)) - (wallDir * half);
            var s1 = Flat(centre.GetEndPoint(1)) + (wallDir * half);
            if (insideOnly && !Crosses(a, b, s0, s1))
            {
                continue;
            }

            foreach (var shell in new[] { ShellLayerType.Exterior, ShellLayerType.Interior })
            {
                IList<Reference> references;
                try
                {
                    references = HostObjectUtils.GetSideFaces(wall, shell);
                }
                catch (Exception ex) when (ViewLookup.IsRevitError(ex))
                {
                    continue;
                }

                foreach (var reference in references)
                {
                    if (wall.GetGeometryObjectFromReference(reference) is not PlanarFace face || Math.Abs(face.FaceNormal.DotProduct(dir)) < 0.999)
                    {
                        continue;
                    }

                    var s = (Flat(face.Origin) - origin).DotProduct(dir);
                    var label = $"{(shell == ShellLayerType.Exterior ? "exterior" : "interior")} face of wall {RevitIds.Text(wall.Id)}";
                    result.Add(new Candidate(s, reference, label, s0, s1, half));
                }
            }
        }

        return result;
    }

    private static IEnumerable<Candidate> GridCandidates(Document doc, View view, XYZ dir, XYZ origin)
    {
        foreach (var grid in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Grid)).Cast<Grid>())
        {
            if (grid.Curve is not Line gridLine)
            {
                continue;
            }

            var gridDir = Flat(gridLine.Direction).Normalize();
            if (Math.Abs(gridDir.DotProduct(dir)) > 0.02)
            {
                continue;
            }

            var start = Flat(gridLine.GetEndPoint(0));
            var s = (start - origin).DotProduct(dir);
            yield return new Candidate(s, new Reference(grid), "grid " + grid.Name, start, Flat(gridLine.GetEndPoint(1)), 1.0);
        }
    }

    // True when segments a-b and c-d cross (2D).
    private static bool Crosses(XYZ a, XYZ b, XYZ c, XYZ d)
    {
        static double Cross(XYZ o, XYZ p, XYZ q) => ((p.X - o.X) * (q.Y - o.Y)) - ((p.Y - o.Y) * (q.X - o.X));
        var d1 = Cross(c, d, a);
        var d2 = Cross(c, d, b);
        var d3 = Cross(a, b, c);
        var d4 = Cross(a, b, d);
        return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
    }

    /// <summary>A face (or grid) the dimension can measure to.</summary>
    private sealed record Candidate(double S, Reference Ref, string What, XYZ Start, XYZ End, double Half)
    {
        /// <summary>True when <paramref name="point"/> lies beside this wall / grid (within its length, 2' around it).</summary>
        public bool Covers(XYZ point)
        {
            var axis = End - Start;
            var length = axis.GetLength();
            if (length < 1e-9)
            {
                return false;
            }

            var u = (point - Start).DotProduct(axis / length);
            return u >= -2.0 && u <= length + 2.0;
        }
    }
}
