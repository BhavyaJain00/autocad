using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Tools;
using StructuralType = Autodesk.Revit.DB.Structure.StructuralType;

namespace RevitCopilot.Plugin.Tools.Model;

/// <summary>
/// create_elements items placed as loadable family instances: "column" (base level to top level), "beam" (structural
/// framing along a line, top at the level) and "component" (any loaded point-placed family: furniture, plumbing
/// fixtures, lights; level-based, wall/floor/ceiling-hosted, face-based or 2D detail components).
/// </summary>
internal static class FamilyBuilder
{
    /// <summary>A column from its base level to its top level (default: the next level up).</summary>
    public static ItemOutcome BuildColumn(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        var at = item.RequirePoint("at");
        var baseLevel = item.Has("base_level") ? session.FindLevel(item.Node("base_level"), $"{item.Label}.base_level") : session.LevelOf(item);
        var top = item.Has("top_level")
            ? session.FindLevel(item.Node("top_level"), $"{item.Label}.top_level")
            : session.LevelAbove(baseLevel) ?? throw item.Error($"there is no level above '{baseLevel.Name}'; give top_level.");
        if (top.Elevation <= baseLevel.Elevation + ModelSession.Tolerance)
        {
            throw item.FieldError("top_level", $"'{top.Name}' is not above the base level '{baseLevel.Name}'.");
        }

        var structuralWanted = item.Bool("structural");
        var kind = SymbolKind.Column(structuralWanted);
        var choice = TypeFinder.Symbol(session, item, kind);
        var symbol = choice.Symbol;
        TypeFinder.Activate(doc, symbol);
        var structural = symbol.Category?.BuiltInCategory == BuiltInCategory.OST_StructuralColumns;
        if (structuralWanted == true && !structural)
        {
            session.Note("no structural column type is loaded, so an architectural column was placed. load_family {\"search\":\"Concrete-Rectangular-Column\"} gives structural ones.");
        }

        var point = new XYZ(at.X, at.Y, ModelSession.Z(baseLevel));
        var column = doc.Create.NewFamilyInstance(point, symbol, baseLevel, structural ? StructuralType.Column : StructuralType.NonStructural)
            ?? throw item.Error("Revit did not place the column.");
        session.Created(column.Id);
        ModelSession.TrySet(column, BuiltInParameter.FAMILY_TOP_LEVEL_PARAM, top.Id);
        ModelSession.TrySet(column, BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM, 0.0);
        ModelSession.TrySet(column, BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM, 0.0);
        TypeFinder.SizeInstance(item, column, kind, choice);
        var rotation = Rotate(session, item, column, point);
        doc.Regenerate();
        var summary = new JsonObject
        {
            ["type"] = TypeFinder.Display(column.Symbol),
            ["structural"] = structural,
            ["at"] = RevitUnits.Point(at),
            ["baseLevel"] = baseLevel.Name,
            ["topLevel"] = top.Name,
            ["height"] = RevitUnits.Length(top.Elevation - baseLevel.Elevation),
        };
        AddSize(summary, column, kind);
        if (Math.Abs(rotation) > 1e-9)
        {
            summary["rotation"] = rotation;
        }

        return new ItemOutcome([column.Id], summary);
    }

    /// <summary>A structural beam along from - to with its top at the level.</summary>
    public static ItemOutcome BuildBeam(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        var level = session.LevelOf(item);
        var from = item.RequirePoint("from");
        var to = item.RequirePoint("to");
        if (ModelSession.Flat(from).DistanceTo(ModelSession.Flat(to)) < 0.01)
        {
            throw item.Error("from and to are the same point.");
        }

        var kind = SymbolKind.Beam;
        var choice = TypeFinder.Symbol(session, item, kind);
        TypeFinder.Activate(doc, choice.Symbol);
        var z = ModelSession.Z(level);
        var line = Line.CreateBound(new XYZ(from.X, from.Y, z), new XYZ(to.X, to.Y, z));
        var beam = doc.Create.NewFamilyInstance(line, choice.Symbol, level, StructuralType.Beam)
            ?? throw item.Error("Revit did not place the beam.");
        session.Created(beam.Id);
        TypeFinder.SizeInstance(item, beam, kind, choice);
        doc.Regenerate();
        var summary = new JsonObject
        {
            ["type"] = TypeFinder.Display(beam.Symbol),
            ["level"] = level.Name,
            ["from"] = RevitUnits.Point(from),
            ["to"] = RevitUnits.Point(to),
            ["length"] = RevitUnits.Length(line.Length),
        };
        AddSize(summary, beam, kind);
        return new ItemOutcome([beam.Id], summary);
    }

    /// <summary>Any loaded point-placed family (furniture, fixtures, lights, detail components).</summary>
    public static ItemOutcome BuildComponent(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        var symbol = TypeFinder.Component(session, item);
        TypeFinder.Activate(doc, symbol);
        var level = session.LevelOf(item);
        var at = item.RequirePoint("at");
        var offset = item.Length("offset");
        var host = item.Has("host") ? RevitIds.Get(doc, item.Node("host"), $"{item.Label}.host") : null;
        var placement = symbol.Family.FamilyPlacementType;
        var point = new XYZ(at.X, at.Y, ModelSession.Z(level));
        var offsetDone = false;
        FamilyInstance? instance;
        string placedOn;
        switch (placement)
        {
            case FamilyPlacementType.ViewBased:
                var view = session.AnnotationView(item);
                instance = doc.Create.NewFamilyInstance(ModelSession.OnView(view, at), symbol, view);
                placedOn = "view " + ModelSession.ViewLabel(view);
                offsetDone = true;
                break;
            case FamilyPlacementType.OneLevelBasedHosted:
                if (host is null)
                {
                    // Only wall-hosted families default to the nearest wall; floor / ceiling / roof-hosted ones need
                    // their host given (a ceiling light near a wall must not go into the wall).
                    if (HostingOf(symbol.Family) is { } hosting && hosting != FamilyHostingBehavior.Wall && hosting != FamilyHostingBehavior.None)
                    {
                        var hostWord = hosting.ToString().ToLowerInvariant();
                        throw item.FieldError("host", $"family '{symbol.FamilyName}' is {hostWord}-hosted; give host (the element id of the {hostWord} to place it on).");
                    }

                    try
                    {
                        host = session.NearestWall(item, at, level, HostedBuilder.SearchDistance);
                    }
                    catch (ToolException)
                    {
                        throw item.Error($"family '{symbol.FamilyName}' must be hosted (by a wall, floor or ceiling) and no wall passes within {RevitUnits.FeetInchText(HostedBuilder.SearchDistance)} of {RevitUnits.PointInput(at)}. Give host (the element id of its wall, floor or ceiling).");
                    }
                }

                instance = doc.Create.NewFamilyInstance(new XYZ(at.X, at.Y, ModelSession.Z(level) + (offset ?? 0)), symbol, host, level, StructuralType.NonStructural);
                placedOn = "host " + RevitIds.Text(host.Id);
                break;
            case FamilyPlacementType.WorkPlaneBased:
                if (host is not null)
                {
                    var face = NearestFace(session, host, new XYZ(at.X, at.Y, ModelSession.Z(level) + (offset ?? 0)))
                        ?? throw item.FieldError("host", $"no face of element {RevitIds.Text(host.Id)} lies under or beside {RevitUnits.PointInput(at)} to place the family on.");
                    var direction = Math.Abs(face.Normal.Z) < 0.9 ? XYZ.BasisZ.CrossProduct(face.Normal).Normalize() : XYZ.BasisX;
                    instance = doc.Create.NewFamilyInstance(face.Reference, face.Point, direction, symbol);
                    placedOn = "a face of " + RevitIds.Text(host.Id);
                    offsetDone = true;
                }
                else
                {
                    instance = OnLevel(doc, symbol, level, point);
                    placedOn = "level " + level.Name;
                }

                break;
            case FamilyPlacementType.OneLevelBased:
            case FamilyPlacementType.TwoLevelsBased:
                instance = host is not null
                    ? doc.Create.NewFamilyInstance(point, symbol, host, level, StructuralType.NonStructural)
                    : doc.Create.NewFamilyInstance(point, symbol, level, StructuralType.NonStructural);
                placedOn = host is not null ? "host " + RevitIds.Text(host.Id) : "level " + level.Name;
                break;
            default:
                throw item.FieldError("family_type", $"'{TypeFinder.Display(symbol)}' is placed by {placement} (along a line or by adaptive points), which component does not support. Use beam for structural framing, or a point-placed family.");
        }

        if (instance is null)
        {
            throw item.Error($"Revit did not place '{TypeFinder.Display(symbol)}'.");
        }

        session.Created(instance.Id);
        if (offset is { } height && !offsetDone && !SetOffset(instance, height))
        {
            session.Note("the offset could not be set on this family (no writable elevation / offset parameter).");
        }

        var rotation = Rotate(session, item, instance, point);
        doc.Regenerate();
        var summary = new JsonObject
        {
            ["type"] = TypeFinder.Display(symbol),
            ["category"] = symbol.Category?.Name,
            ["placedOn"] = placedOn,
            ["level"] = level.Name,
            ["at"] = instance.Location is LocationPoint { Point: { } located } ? RevitUnits.Point(located) : RevitUnits.Point(at),
        };
        if (offset is { } shown && Math.Abs(shown) > 1e-9)
        {
            summary["offset"] = RevitUnits.Length(shown);
        }

        if (Math.Abs(rotation) > 1e-9)
        {
            summary["rotation"] = rotation;
        }

        return new ItemOutcome([instance.Id], summary);
    }

    // The family's Host setting (wall, floor, ceiling, roof ...), or null when Revit does not report it.
    private static FamilyHostingBehavior? HostingOf(Family family)
    {
        var parameter = family.get_Parameter(BuiltInParameter.FAMILY_HOSTING_BEHAVIOR);
        if (parameter is not { HasValue: true, StorageType: StorageType.Integer })
        {
            return null;
        }

        var value = (FamilyHostingBehavior)parameter.AsInteger();
        return Enum.IsDefined(value) ? value : null;
    }

    private static FamilyInstance? OnLevel(Document doc, FamilySymbol symbol, Level level, XYZ point)
    {
        try
        {
            return doc.Create.NewFamilyInstance(level.GetPlaneReference(), point, XYZ.BasisX, symbol);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return doc.Create.NewFamilyInstance(point, symbol, level, StructuralType.NonStructural);
        }
    }

    private static double Rotate(ModelSession session, ItemArgs item, FamilyInstance instance, XYZ point)
    {
        if (item.Angle("rotation") is not { } degrees || Math.Abs(degrees % 360) < 1e-9)
        {
            return 0;
        }

        try
        {
            // Turn about the instance's own insertion point (hosted / face-based ones may sit off the given point).
            var origin = instance.Location is LocationPoint { Point: { } located } ? located : point;
            var axis = Line.CreateBound(origin, origin + XYZ.BasisZ);
            ElementTransformUtils.RotateElement(session.Doc, instance.Id, axis, degrees * Math.PI / 180.0);
            return degrees;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            session.Note($"rotation was not applied ({ex.Message}); hosted families turn with their host.");
            return 0;
        }
    }

    private static bool SetOffset(FamilyInstance instance, double offset)
    {
        if (ModelSession.TrySet(instance, BuiltInParameter.INSTANCE_ELEVATION_PARAM, offset) ||
            ModelSession.TrySet(instance, BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM, offset))
        {
            return true;
        }

        foreach (var name in new[] { "Elevation from Level", "Offset from Host", "Offset", "Elevation" })
        {
            if (instance.LookupParameter(name) is { IsReadOnly: false, StorageType: StorageType.Double } parameter && parameter.Set(offset))
            {
                return true;
            }
        }

        return false;
    }

    private static void AddSize(JsonObject summary, FamilyInstance instance, SymbolKind kind)
    {
        if ((TypeFinder.Size(instance, kind.Width) ?? TypeFinder.Size(instance.Symbol, kind.Width)) is { } width)
        {
            summary["width"] = RevitUnits.Length(width);
        }

        if ((TypeFinder.Size(instance, kind.Height) ?? TypeFinder.Size(instance.Symbol, kind.Height)) is { } depth)
        {
            summary[kind.HeightField] = RevitUnits.Length(depth);
        }
    }

    // The planar face of the host nearest to the point, preferring the faces things are placed on: a wall's sides (not
    // its end faces), a floor's top, a ceiling's underside (else any face). A point equally near both sides of a wall
    // (e.g. on its centre line) goes on the exterior side, with a note.
    private static (Reference Reference, XYZ Point, XYZ Normal)? NearestFace(ModelSession session, Element host, XYZ point)
    {
        var exterior = host is Wall wall ? ModelSession.FlatUnit(wall.Orientation) : null;
        var along = host is Wall { Location: LocationCurve { Curve: { } curve } } && curve.Project(new XYZ(point.X, point.Y, curve.GetEndPoint(0).Z)) is { } onCurve
            ? ModelSession.FlatUnit(curve.ComputeDerivatives(onCurve.Parameter, false).BasisX)
            : null;
        Func<XYZ, bool> preferred = host switch
        {
            Wall => normal => Math.Abs(normal.Z) < 0.1 && (along is null || Math.Abs(normal.DotProduct(along)) < 0.1),
            Floor => normal => normal.Z > 0.9,
            Ceiling => normal => normal.Z < -0.9,
            _ => _ => true,
        };
        (Reference Reference, XYZ Point, XYZ Normal)? best = null;
        (Reference Reference, XYZ Point, XYZ Normal)? bestAny = null;
        var bestDistance = double.MaxValue;
        var bestAnyDistance = double.MaxValue;
        var tieAcrossWall = false;
        foreach (var solid in Solids(host.get_Geometry(new Options { ComputeReferences = true })))
        {
            foreach (Face face in solid.Faces)
            {
                if (face is not PlanarFace planar || planar.Reference is null || planar.Project(point) is not { } projection)
                {
                    continue;
                }

                var candidate = (planar.Reference, projection.XYZPoint, planar.FaceNormal);
                if (projection.Distance < bestAnyDistance)
                {
                    bestAnyDistance = projection.Distance;
                    bestAny = candidate;
                }

                if (!preferred(planar.FaceNormal))
                {
                    continue;
                }

                if (best is { } current && exterior is not null && Math.Abs(projection.Distance - bestDistance) <= ModelSession.Tolerance)
                {
                    // As near as the best so far: on a wall, keep the exterior-side face.
                    if (planar.FaceNormal.DotProduct(current.Normal) < 0)
                    {
                        tieAcrossWall = true;
                    }

                    if (planar.FaceNormal.DotProduct(exterior) > current.Normal.DotProduct(exterior))
                    {
                        bestDistance = Math.Min(bestDistance, projection.Distance);
                        best = candidate;
                    }
                }
                else if (projection.Distance < bestDistance)
                {
                    tieAcrossWall = false;
                    bestDistance = projection.Distance;
                    best = candidate;
                }
            }
        }

        if (tieAcrossWall && best is { } chosen)
        {
            session.Note($"'at' is equally near both faces of wall {RevitIds.Text(host.Id)}, so the family was placed on the face toward {ModelSession.Compass(chosen.Normal)} (the wall's exterior side). Move 'at' toward the other face to place it there.");
        }

        return best ?? bestAny;
    }

    private static IEnumerable<Solid> Solids(GeometryElement? geometry)
    {
        if (geometry is null)
        {
            yield break;
        }

        foreach (var item in geometry)
        {
            if (item is Solid { Volume: > 0 } solid)
            {
                yield return solid;
            }
            else if (item is GeometryInstance instance)
            {
                foreach (var nested in Solids(instance.GetInstanceGeometry()))
                {
                    yield return nested;
                }
            }
        }
    }
}
