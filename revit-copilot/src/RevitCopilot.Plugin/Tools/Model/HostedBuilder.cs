using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using StructuralType = Autodesk.Revit.DB.Structure.StructuralType;

namespace RevitCopilot.Plugin.Tools.Model;

/// <summary>
/// create_elements items hosted by walls: "door", "window" (family types found or created by size, placed at the
/// point of the wall's location line nearest to <c>at</c>, swing / exterior side and hinge side set by points) and
/// "opening" (a rectangular hole between two points of the wall, from sill to head).
/// <para>
/// The door's swing and hinge are read from its swing arc in a floor plan view of the level (the family's plan
/// symbol), so they do not depend on how a family defines "facing". Without such a view the swing side is assumed to be
/// the facing side and the hinge is left as placed (both reported).
/// </para>
/// </summary>
internal static class HostedBuilder
{
    /// <summary>How far <c>at</c> may be from a wall's location line when no wall id is given (feet).</summary>
    public const double SearchDistance = 2.0;

    /// <summary>Default window sill height (feet).</summary>
    public const double DefaultSill = 3.0;

    /// <summary>A door.</summary>
    public static ItemOutcome BuildDoor(ModelSession session, ItemArgs item) => BuildInsert(session, item, isDoor: true);

    /// <summary>A window.</summary>
    public static ItemOutcome BuildWindow(ModelSession session, ItemArgs item) => BuildInsert(session, item, isDoor: false);

    /// <summary>A rectangular wall opening between two points on the wall, from sill to head above the level.</summary>
    public static ItemOutcome BuildOpening(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        var from = item.RequirePoint("from");
        var to = item.RequirePoint("to");
        var (wall, level) = HostWall(session, item, (from + to) / 2.0);
        var curve = LocationOf(item, wall);
        var p1 = OnCurve(item, curve, from);
        var p2 = OnCurve(item, curve, to);
        var width = ModelSession.Flat(p1).DistanceTo(ModelSession.Flat(p2));
        if (width < 0.01)
        {
            throw item.Error("from and to land on the same point of the wall. Give two points along the wall, the opening width apart.");
        }

        var sill = item.Length("sill") ?? 0;
        var head = item.RequireLength("head");
        if (head <= sill + ModelSession.Tolerance)
        {
            throw item.FieldError("head", $"the head ({RevitUnits.FeetInchText(head)}) must be above the sill ({RevitUnits.FeetInchText(sill)}).");
        }

        var z = ModelSession.Z(level);
        var opening = doc.Create.NewOpening(wall, new XYZ(p1.X, p1.Y, z + sill), new XYZ(p2.X, p2.Y, z + head))
            ?? throw item.Error("Revit did not cut the opening. Check that both points lie within the wall and sill/head within its height.");
        session.Created(opening.Id);
        var summary = new JsonObject
        {
            ["host"] = RevitIds.Text(wall.Id),
            ["from"] = RevitUnits.Point(ModelSession.Flat(p1)),
            ["to"] = RevitUnits.Point(ModelSession.Flat(p2)),
            ["width"] = RevitUnits.Length(width),
            ["sill"] = RevitUnits.Length(sill),
            ["head"] = RevitUnits.Length(head),
            ["level"] = level.Name,
        };
        return new ItemOutcome([opening.Id], summary);
    }

    private static ItemOutcome BuildInsert(ModelSession session, ItemArgs item, bool isDoor)
    {
        var doc = session.Doc;
        var at = item.RequirePoint("at");
        var (wall, level) = HostWall(session, item, at);
        if (wall.WallType.Kind == WallKind.Curtain)
        {
            throw item.FieldError("wall", $"wall {RevitIds.Text(wall.Id)} is a curtain wall; doors and windows go into basic walls here.");
        }

        var curve = LocationOf(item, wall);
        var onWall = OnCurve(item, curve, at, out var parameter);
        var along = ModelSession.FlatUnit(curve.ComputeDerivatives(parameter, false).BasisX);
        var normal = new XYZ(-along.Y, along.X, 0);
        if (normal.DotProduct(ModelSession.FlatUnit(wall.Orientation)) < 0)
        {
            normal = normal.Negate();
        }

        var offWall = ModelSession.Flat(at).DistanceTo(ModelSession.Flat(onWall));
        if (offWall > (wall.Width / 2.0) + (1.0 / 12.0))
        {
            session.Note($"'at' was {RevitUnits.FeetInchText(offWall)} off the wall's location line; it was placed on the line at {RevitUnits.PointInput(onWall)}.");
        }

        var kind = isDoor ? SymbolKind.Door : SymbolKind.Window;
        var choice = TypeFinder.Symbol(session, item, kind);
        CheckFits(item, curve, parameter, choice.InstanceWidth ?? TypeFinder.Size(choice.Symbol, kind.Width) ?? 0);
        TypeFinder.Activate(doc, choice.Symbol);
        var instance = doc.Create.NewFamilyInstance(new XYZ(onWall.X, onWall.Y, ModelSession.Z(level)), choice.Symbol, wall, level, StructuralType.NonStructural)
            ?? throw item.Error($"Revit did not place the {item.Type} in wall {RevitIds.Text(wall.Id)}.");
        session.Created(instance.Id);
        TypeFinder.SizeInstance(item, instance, kind, choice);
        var sill = item.Length("sill") ?? (isDoor ? null : DefaultSill);
        if (sill is { } sillHeight && !ModelSession.TrySet(instance, BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM, sillHeight))
        {
            session.Note($"the sill height could not be set (family '{choice.Symbol.FamilyName}' has no writable Sill Height).");
        }

        if (item.Text("mark") is { } mark)
        {
            ModelSession.TrySet(instance, BuiltInParameter.ALL_MODEL_MARK, mark);
        }

        doc.Regenerate();
        var summary = new JsonObject
        {
            ["host"] = RevitIds.Text(wall.Id),
            ["level"] = level.Name,
            ["type"] = TypeFinder.Display(instance.Symbol),
            ["at"] = RevitUnits.Point(ModelSession.Flat(onWall)),
            ["fromWallStart"] = RevitUnits.Length(curve.ComputeNormalizedParameter(parameter) * curve.Length),
        };
        if ((TypeFinder.Size(instance, kind.Width) ?? TypeFinder.Size(instance.Symbol, kind.Width)) is { } width)
        {
            summary["width"] = RevitUnits.Length(width);
        }

        if ((TypeFinder.Size(instance, kind.Height) ?? TypeFinder.Size(instance.Symbol, kind.Height)) is { } height)
        {
            summary["height"] = RevitUnits.Length(height);
        }

        if (ModelSession.Read(instance, BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM) is { } readSill)
        {
            summary["sill"] = RevitUnits.Length(readSill);
        }

        if (ModelSession.Read(instance, BuiltInParameter.INSTANCE_HEAD_HEIGHT_PARAM) is { } head)
        {
            summary["head"] = RevitUnits.Length(head);
        }

        if (item.Text("mark") is { } markText)
        {
            summary["mark"] = markText;
        }

        if (isDoor)
        {
            OrientDoor(session, item, instance, level, onWall, along, normal, summary);
        }
        else
        {
            OrientWindow(session, item, instance, onWall, normal, summary);
        }

        summary["facingFlipped"] = instance.FacingFlipped;
        summary["handFlipped"] = instance.HandFlipped;
        return new ItemOutcome([instance.Id], summary);
    }

    private static void OrientDoor(ModelSession session, ItemArgs item, FamilyInstance door, Level level, XYZ center, XYZ along, XYZ normal, JsonObject summary)
    {
        var doc = session.Doc;
        var plan = session.PlanViewOf(level);
        var swing = ReadSwing(door, plan, center, along, normal);
        if (item.Point("facing_toward") is { } facing)
        {
            var wanted = Math.Sign(ModelSession.Flat(facing - center).DotProduct(normal));
            var current = swing?.Side ?? Math.Sign(ModelSession.FlatUnit(door.FacingOrientation).DotProduct(normal));
            if (wanted == 0)
            {
                session.Note("facing_toward lies on the wall line, so it says nothing about the swing side; ignored.");
            }
            else if (current != wanted)
            {
                if (door.CanFlipFacing && door.flipFacing())
                {
                    doc.Regenerate();
                    swing = ReadSwing(door, plan, center, along, normal);
                }
                else
                {
                    session.Note("this door cannot be flipped to swing the other way.");
                }
            }
        }

        if (item.Point("hinge_near") is { } hinge)
        {
            var wanted = Math.Sign(ModelSession.Flat(hinge - center).DotProduct(along));
            if (swing is null)
            {
                session.Note($"the hinge side could not be read (no floor plan view of '{level.Name}' shows the door's swing), so hinge_near was not applied. Check it with capture_view; modify_elements flip_hand swaps the hinge.");
            }
            else if (wanted == 0)
            {
                session.Note("hinge_near is level with the door's centre, so it says nothing about the hinge side; ignored.");
            }
            else if (swing.Value.Hinge != wanted)
            {
                if (door.CanFlipHand && door.flipHand())
                {
                    doc.Regenerate();
                    swing = ReadSwing(door, plan, center, along, normal);
                }
                else
                {
                    session.Note("this door cannot be flipped to hinge on the other side.");
                }
            }
        }

        if (swing is { } final)
        {
            summary["swingsToward"] = ModelSession.Compass(normal * final.Side) + (final.Side > 0 ? " (the wall's exterior side)" : " (the wall's interior side)");
            if (final.Hinge != 0)
            {
                summary["hingeSide"] = ModelSession.Compass(along * final.Hinge) + " jamb";
            }
        }
        else
        {
            var side = Math.Sign(ModelSession.FlatUnit(door.FacingOrientation).DotProduct(normal));
            summary["swingsToward"] = ModelSession.Compass(normal * (side == 0 ? 1 : side)) + " (assumed = the door's facing; no floor plan view of the level to read the swing)";
        }
    }

    private static void OrientWindow(ModelSession session, ItemArgs item, FamilyInstance window, XYZ center, XYZ normal, JsonObject summary)
    {
        if (item.Point("facing_toward") is { } facing)
        {
            var wanted = Math.Sign(ModelSession.Flat(facing - center).DotProduct(normal));
            var current = Math.Sign(ModelSession.FlatUnit(window.FacingOrientation).DotProduct(normal));
            if (wanted != 0 && current != 0 && wanted != current)
            {
                if (window.CanFlipFacing && window.flipFacing())
                {
                    session.Doc.Regenerate();
                }
                else
                {
                    session.Note("this window cannot be flipped.");
                }
            }
        }

        if (item.Has("hinge_near"))
        {
            session.Note("hinge_near is for doors; ignored for a window.");
        }

        summary["exteriorSide"] = ModelSession.Compass(window.FacingOrientation);
    }

    /// <summary>
    /// The door's swing side (+1 = the wall's exterior side, -1 = interior) and hinge side (+1 = along the wall's
    /// direction, -1 = against it) read from the largest swing arc of its plan symbol in <paramref name="plan"/>; null
    /// when there is no plan view or no arc.
    /// </summary>
    private static (int Side, int Hinge)? ReadSwing(FamilyInstance door, View? plan, XYZ center, XYZ along, XYZ normal)
    {
        if (plan is null)
        {
            return null;
        }

        try
        {
            var options = new Options { View = plan };
            Arc? best = null;
            foreach (var arc in Arcs(door.get_Geometry(options)))
            {
                if (arc.Radius > 0.75 && (best is null || arc.Radius > best.Radius))
                {
                    best = arc;
                }
            }

            if (best is null)
            {
                return null;
            }

            var middle = best.Evaluate(0.5, true);
            var side = Math.Sign(Math.Round(ModelSession.Flat(middle - center).DotProduct(normal), 6));
            var hinge = Math.Sign(Math.Round(ModelSession.Flat(best.Center - center).DotProduct(along), 6));
            return side == 0 ? null : (side, hinge);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }

    private static IEnumerable<Arc> Arcs(GeometryElement? geometry)
    {
        if (geometry is null)
        {
            yield break;
        }

        foreach (var item in geometry)
        {
            switch (item)
            {
                case Arc { IsBound: true } arc:
                    yield return arc;
                    break;
                case GeometryInstance instance:
                    foreach (var nested in Arcs(instance.GetInstanceGeometry()))
                    {
                        yield return nested;
                    }

                    break;
            }
        }
    }

    private static (Wall Wall, Level Level) HostWall(ModelSession session, ItemArgs item, XYZ near)
    {
        if (item.Has("wall"))
        {
            var element = RevitIds.Get(session.Doc, item.Node("wall"), $"{item.Label}.wall");
            if (element is not Wall wall)
            {
                throw item.FieldError("wall", $"element {RevitIds.Text(element.Id)} is a {element.Category?.Name ?? element.GetType().Name}, not a wall.");
            }

            var level = session.Doc.GetElement(wall.LevelId) as Level ?? session.LevelOf(item);
            return (wall, level);
        }

        var onLevel = session.LevelOf(item);
        return (session.NearestWall(item, near, onLevel, SearchDistance), onLevel);
    }

    private static Curve LocationOf(ItemArgs item, Wall wall) =>
        wall.Location is LocationCurve { Curve: { } curve }
            ? curve
            : throw item.FieldError("wall", $"wall {RevitIds.Text(wall.Id)} has no location line.");

    /// <summary>
    /// The insert centred at <paramref name="parameter"/> must lie within the wall: projecting <c>at</c> clamps to the
    /// wall's ends, so a point past an end (or nearer to it than half the width) would leave the opening hanging off.
    /// </summary>
    private static void CheckFits(ItemArgs item, Curve curve, double parameter, double width)
    {
        var length = curve.Length;
        var s = curve.ComputeNormalizedParameter(parameter) * length;
        var half = width / 2.0;
        if (s >= half - ModelSession.Tolerance && s <= length - half + ModelSession.Tolerance &&
            (half > 0 || (s > ModelSession.Tolerance && s < length - ModelSession.Tolerance)))
        {
            return;
        }

        var start = RevitUnits.PointInput(ModelSession.Flat(curve.GetEndPoint(0)));
        var end = RevitUnits.PointInput(ModelSession.Flat(curve.GetEndPoint(1)));
        var range = length >= width
            ? $"its centre must be {RevitUnits.FeetInchText(half)} to {RevitUnits.FeetInchText(length - half)} from the wall's start"
            : $"it is wider ({RevitUnits.FeetInchText(width)}) than the wall";
        throw item.FieldError(
            "at",
            $"the {item.Type} does not fit inside the wall there: 'at' lands {RevitUnits.FeetInchText(s)} from the start of the wall (from {start} to {end}, {RevitUnits.FeetInchText(length)} long); {range}. Move 'at' along the wall, or give wall (id) of the right wall.");
    }

    private static XYZ OnCurve(ItemArgs item, Curve curve, XYZ point) => OnCurve(item, curve, point, out _);

    private static XYZ OnCurve(ItemArgs item, Curve curve, XYZ point, out double parameter)
    {
        var z = curve.GetEndPoint(0).Z;
        var result = curve.Project(new XYZ(point.X, point.Y, z))
            ?? throw item.Error($"the point {RevitUnits.PointInput(point)} cannot be projected onto the wall.");
        parameter = result.Parameter;
        return result.XYZPoint;
    }
}
