using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Tools;
using Stairs = Autodesk.Revit.DB.Architecture.Stairs;
using StairsLanding = Autodesk.Revit.DB.Architecture.StairsLanding;
using StairsRun = Autodesk.Revit.DB.Architecture.StairsRun;
using StairsRunJustification = Autodesk.Revit.DB.Architecture.StairsRunJustification;

namespace RevitCopilot.Plugin.Tools.Model;

/// <summary>
/// create_elements item "stair": a straight, dog-legged (two flights side by side, 180-degree turn on a landing) or
/// L-shaped (90-degree turn) stair from base_level to top_level, built in a Revit stairs edit scope (which runs with no
/// transaction open: <see cref="WriteScope.Suspend"/>, still inside the call's single undo step).
/// <para>
/// Geometry: <c>start</c> is the bottom of the first flight on its centre line, <c>direction</c> the way the first
/// flight climbs. A flight of n risers has n-1 treads (the landing or the floor is the last step). Dog-legged: the
/// landing spans both flights beyond the end of the first one; the second flight starts beside the first (turn side,
/// <c>gap</c> apart) and climbs back. L-shaped: the landing is a square at the end of the first flight; the second
/// flight leaves it towards the turn side.
/// </para>
/// </summary>
internal static class StairBuilder
{
    /// <summary>Default flight width (3'-6").</summary>
    public const double DefaultWidth = 3.5;

    /// <summary>Default tread (going) depth (10").</summary>
    public const double DefaultTread = 10.0 / 12.0;

    /// <summary>Largest riser used to count risers by default (7").</summary>
    public const double MaxRiser = 7.0 / 12.0;

    /// <summary>A stair.</summary>
    public static ItemOutcome BuildStair(ModelSession session, ItemArgs item)
    {
        var doc = session.Doc;
        var baseLevel = item.Has("base_level") ? session.FindLevel(item.Node("base_level"), $"{item.Label}.base_level") : session.LevelOf(item);
        var topLevel = item.Has("top_level")
            ? session.FindLevel(item.Node("top_level"), $"{item.Label}.top_level")
            : session.LevelAbove(baseLevel) ?? throw item.Error($"there is no level above '{baseLevel.Name}' for the stair to reach; give top_level.");
        var height = topLevel.Elevation - baseLevel.Elevation;
        if (height <= ModelSession.Tolerance)
        {
            throw item.FieldError("top_level", $"'{topLevel.Name}' is not above the base level '{baseLevel.Name}'.");
        }

        var kind = item.Choice("kind", ItemArgs.StairKinds) ?? "straight";
        var start = item.RequirePoint("start");
        var direction = ModelSession.DirectionOf(item.Direction("direction") ?? throw item.FieldError("direction", "required: the direction the first flight climbs (degrees or north / south / east / west)."));
        var width = item.Length("width") ?? DefaultWidth;
        var tread = item.Length("tread") ?? DefaultTread;
        var risers = item.Integer("risers") ?? (int)Math.Ceiling((height / MaxRiser) - 1e-6);
        var riser = height / risers;
        var turnLeft = (item.Choice("turn", ["left", "right"]) ?? "left") == "left";
        var landingDepth = item.Length("landing_depth") ?? width;
        var gap = item.Length("gap") ?? 0;
        var twoFlights = kind != "straight";
        var first = twoFlights ? item.Integer("first_risers") ?? (int)Math.Ceiling(risers / 2.0) : risers;
        var second = risers - first;
        if (risers < 3)
        {
            throw item.FieldError("risers", "a stair needs at least 3 risers.");
        }

        if (twoFlights && (first < 2 || second < 2))
        {
            throw item.FieldError("first_risers", string.Create(CultureInfo.InvariantCulture, $"each flight needs at least 2 risers (total {risers}, first flight {first})."));
        }

        if (!twoFlights)
        {
            foreach (var unused in new[] { "first_risers", "landing_depth", "gap", "turn" }.Where(item.Has))
            {
                session.Note($"{unused} is for dog_legged / l_shaped stairs; ignored for a straight stair.");
            }
        }

        if (kind == "l_shaped" && landingDepth < width - ModelSession.Tolerance)
        {
            throw item.FieldError("landing_depth", $"an L-shaped landing must be at least the flight width ({RevitUnits.FeetInchText(width)}) deep.");
        }

        var stairType = TypeFinder.Stairs(session, item);
        var side = turnLeft ? 1.0 : -1.0;
        var lateral = new XYZ(-direction.Y, direction.X, 0) * side;
        var z0 = ModelSession.Z(baseLevel);
        var recorder = new FailureRecorder(session.Scope.FailuresPreprocessor);
        var built = new BuiltStair();
        try
        {
            session.Scope.Suspend(() => Edit(session, item, baseLevel, topLevel, stairType, risers, tread, width, recorder, built, transaction =>
            {
                // Flight 1 from start along the direction; its location line sits at the stair's base elevation.
                var p0 = new XYZ(start.X, start.Y, z0);
                var run1 = StairsRun.CreateStraightRun(doc, built.StairsId, Line.CreateBound(p0, p0 + (direction * ((first - 1) * tread))), StairsRunJustification.Center);
                Fit(doc, run1, width, first, 0, riser);
                built.Runs.Add(run1.Id);
                if (!twoFlights)
                {
                    return;
                }

                // The end of flight 1 (where the landing starts): from Revit's tread count, checked against its path.
                var computed = ModelSession.Flat(p0 + (direction * (Math.Max(1, run1.ActualTreadsNumber) * tread)));
                var end1 = PathEnd(run1) is { } pathEnd && pathEnd.DistanceTo(computed) < 1.0 ? pathEnd : computed;
                var landingZ = first * riser;
                XYZ q0;
                XYZ q1;
                XYZ[] corners;
                if (kind == "dog_legged")
                {
                    q0 = end1 + (lateral * (width + gap));
                    q1 = q0 - (direction * ((second - 1) * tread));
                    var outer1 = end1 - (lateral * (width / 2.0));
                    var outer2 = end1 + (lateral * ((width * 1.5) + gap));
                    corners = [outer1, outer2, outer2 + (direction * landingDepth), outer1 + (direction * landingDepth)];
                }
                else
                {
                    q0 = end1 + (direction * (landingDepth - (width / 2.0))) + (lateral * (width / 2.0));
                    q1 = q0 + (lateral * ((second - 1) * tread));
                    var right = end1 - (lateral * (width / 2.0));
                    var left = end1 + (lateral * (width / 2.0));
                    corners = [right, left, left + (direction * landingDepth), right + (direction * landingDepth)];
                }

                var zRun2 = z0 + landingZ;
                var run2 = StairsRun.CreateStraightRun(
                    doc,
                    built.StairsId,
                    Line.CreateBound(new XYZ(q0.X, q0.Y, zRun2), new XYZ(q1.X, q1.Y, zRun2)),
                    StairsRunJustification.Center);
                Fit(doc, run2, width, second, landingZ, riser);
                built.Runs.Add(run2.Id);
                Landing(session, item, built, run1, run2, corners, z0, landingZ, automaticFirst: !item.Has("landing_depth"));
            }));
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            throw item.Error($"Revit refused the stair: {ex.Message}{recorder.Describe()} Check width, tread, risers and that the stair fits between the levels.");
        }

        if (doc.GetElement(built.StairsId) is not Stairs stairs)
        {
            throw item.Error("Revit rolled the stair back" + recorder.Describe());
        }

        session.Created(stairs.Id);
        foreach (var id in stairs.GetStairsRuns().Concat(stairs.GetStairsLandings()))
        {
            session.Created(id);
        }

        return new ItemOutcome(session.ItemIds, Summary(stairs, kind, baseLevel, topLevel, start, direction, width, first, second, tread, landingDepth, gap, turnLeft));
    }

    // Stairs edit scope -> one transaction for the runs and landing -> commit the scope with the call's failure handling.
    private static void Edit(
        ModelSession session,
        ItemArgs item,
        Level baseLevel,
        Level topLevel,
        Autodesk.Revit.DB.Architecture.StairsType? stairType,
        int risers,
        double tread,
        double width,
        FailureRecorder recorder,
        BuiltStair built,
        Action<Transaction> body)
    {
        var doc = session.Doc;
        var scope = new StairsEditScope(doc, "AI Copilot: stair");
        try
        {
            built.StairsId = scope.Start(baseLevel.Id, topLevel.Id);
            using (var transaction = new Transaction(doc, "AI Copilot: stair runs"))
            {
                var options = transaction.GetFailureHandlingOptions();
                options.SetFailuresPreprocessor(recorder);
                transaction.SetFailureHandlingOptions(options);
                if (transaction.Start() != TransactionStatus.Started)
                {
                    throw item.Error("Revit did not allow editing the stair right now.");
                }

                var stairs = doc.GetElement(built.StairsId) as Stairs
                    ?? throw item.Error("Revit did not create the stair element.");
                if (stairType is not null && stairs.GetTypeId() != stairType.Id)
                {
                    stairs.ChangeTypeId(stairType.Id);
                }

                stairs.DesiredRisersNumber = risers;
                stairs.ActualTreadDepth = tread;
                doc.Regenerate();
                body(transaction);
                if (transaction.Commit() != TransactionStatus.Committed)
                {
                    throw item.Error("Revit rejected the stair's runs" + recorder.Describe() + " Check width, tread and risers.");
                }
            }

            scope.Commit(recorder);
            if (recorder.Errors.Count > 0)
            {
                throw item.Error("Revit rejected the stair" + recorder.Describe());
            }
        }
        catch
        {
            // Close the scope without letting a failure to close it hide the original error.
            try
            {
                if (scope.IsValidObject && scope.IsActive)
                {
                    scope.Cancel();
                }
            }
            catch (Exception cancelError)
            {
                session.Context.Warn("Could not cancel the stairs edit scope", cancelError);
            }

            throw;
        }
        finally
        {
            try
            {
                scope.Dispose();
            }
            catch (Exception disposeError)
            {
                session.Context.Warn("Could not dispose the stairs edit scope", disposeError);
            }
        }
    }

    // Width, then the riser count: a run's height follows its base / top elevation (relative to the stair's base).
    private static void Fit(Document doc, StairsRun run, double width, int risers, double baseElevation, double riser)
    {
        run.ActualRunWidth = width;
        doc.Regenerate();
        if (run.ActualRisersNumber != risers)
        {
            run.TopElevation = baseElevation + (risers * riser);
            doc.Regenerate();
        }
    }

    private static XYZ? PathEnd(StairsRun run)
    {
        try
        {
            Curve? last = null;
            foreach (Curve curve in run.GetStairsPath())
            {
                last = curve;
            }

            return last is null ? null : ModelSession.Flat(last.GetEndPoint(1));
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }

    private static void Landing(ModelSession session, ItemArgs item, BuiltStair built, StairsRun run1, StairsRun run2, XYZ[] corners, double z0, double landingZ, bool automaticFirst)
    {
        var doc = session.Doc;
        if (automaticFirst && StairsLanding.CanCreateAutomaticLanding(doc, run1.Id, run2.Id))
        {
            built.Landings.AddRange(StairsLanding.CreateAutomaticLanding(doc, run1.Id, run2.Id));
            if (built.Landings.Count > 0)
            {
                return;
            }
        }

        try
        {
            var loop = CurveLoop.Create([.. ModelSession.Segments(item, "landing_depth", corners, closed: true, z0).Cast<Curve>()]);
            var landing = StairsLanding.CreateSketchedLanding(doc, built.StairsId, loop, landingZ);
            built.Landings.Add(landing.Id);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex) when (StairsLanding.CanCreateAutomaticLanding(doc, run1.Id, run2.Id))
        {
            session.Note($"the landing could not be drawn as given ({ex.Message}); Revit's automatic landing was used instead.");
            built.Landings.AddRange(StairsLanding.CreateAutomaticLanding(doc, run1.Id, run2.Id));
        }
    }

    private static JsonObject Summary(
        Stairs stairs,
        string kind,
        Level baseLevel,
        Level topLevel,
        XYZ start,
        XYZ direction,
        double width,
        int first,
        int second,
        double tread,
        double landingDepth,
        double gap,
        bool turnLeft)
    {
        var treadDepth = stairs.ActualTreadDepth;
        var flight1 = (first - 1) * treadDepth;
        var summary = new JsonObject
        {
            ["kind"] = kind,
            ["baseLevel"] = baseLevel.Name,
            ["topLevel"] = topLevel.Name,
            ["height"] = RevitUnits.Length(topLevel.Elevation - baseLevel.Elevation),
            ["risers"] = stairs.ActualRisersNumber,
            ["riserHeight"] = RevitUnits.Length(stairs.ActualRiserHeight),
            ["tread"] = RevitUnits.Length(treadDepth),
            ["treads"] = stairs.ActualTreadsNumber,
            ["width"] = RevitUnits.Length(width),
            ["start"] = RevitUnits.Point(start),
            ["climbs"] = ModelSession.Compass(direction),
        };
        if (kind == "straight")
        {
            summary["runLength"] = RevitUnits.Length(flight1);
            return summary;
        }

        var flight2 = (second - 1) * treadDepth;
        summary["flights"] = new JsonArray(
            new JsonObject { ["risers"] = first, ["length"] = RevitUnits.Length(flight1) },
            new JsonObject { ["risers"] = second, ["length"] = RevitUnits.Length(flight2) });
        summary["landingDepth"] = RevitUnits.Length(landingDepth);
        summary["turn"] = turnLeft ? "left" : "right";
        if (kind == "dog_legged")
        {
            summary["runLength"] = RevitUnits.Length(Math.Max(flight1, flight2) + landingDepth);
            summary["overallWidth"] = RevitUnits.Length((2 * width) + gap);
            if (gap > 0)
            {
                summary["gap"] = RevitUnits.Length(gap);
            }
        }
        else
        {
            summary["runLength"] = RevitUnits.Length(flight1 + landingDepth);
            summary["sideLength"] = RevitUnits.Length(flight2 + (width / 2.0));
        }

        if (Math.Abs(tread - treadDepth) > ModelSession.Tolerance)
        {
            summary["requestedTread"] = RevitUnits.Length(tread);
        }

        return summary;
    }

    /// <summary>Ids of what the edit scope built.</summary>
    private sealed class BuiltStair
    {
        public ElementId StairsId { get; set; } = ElementId.InvalidElementId;

        public List<ElementId> Runs { get; } = [];

        public List<ElementId> Landings { get; } = [];
    }

    /// <summary>Records Revit's error messages, then lets the call's failure handling dismiss warnings / roll back.</summary>
    private sealed class FailureRecorder(IFailuresPreprocessor inner) : IFailuresPreprocessor
    {
        public List<string> Errors { get; } = [];

        public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
        {
            foreach (var failure in failuresAccessor.GetFailureMessages())
            {
                if (failure.GetSeverity() != FailureSeverity.Warning && failure.GetDescriptionText() is { Length: > 0 } text && !Errors.Contains(text))
                {
                    Errors.Add(text);
                }
            }

            return inner.PreprocessFailures(failuresAccessor);
        }

        public string Describe() => Errors.Count == 0 ? "." : ": " + string.Join(" ", Errors) + ".";
    }
}
