using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using RevitCopilot.Core.Accuracy;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Tools.Services;

namespace RevitCopilot.Plugin.Tools.Accuracy;

/// <summary>
/// check_model's reading of the Revit model: picks the level and plan floor to compare, then reads that level's walls
/// (centrelines, whatever their location line), doors, windows and wall openings (with the swing arc of the door
/// families' plan symbols), placed rooms (finish-face boundaries) and the stairs that start there. Everything is
/// converted to plan coordinates in inches (project feet x 12 minus the plan origin). API context only.
/// </summary>
internal static class ModelSnapshotReader
{
    /// <summary>Most elements of one kind read (larger models are sampled up to here).</summary>
    private const int MaxElements = 5000;

    /// <summary>Words every storey name may contain ("Floor 1", "FIRST FLOOR"): they tell no floor from another.</summary>
    private static readonly HashSet<string> GenericWords = new(StringComparer.Ordinal) { "floor", "floors", "level", "levels", "storey", "story", "plan", "the" };

    /// <summary>
    /// Reads the level that matches <paramref name="floorText"/> / <paramref name="levelNode"/>. The plan's plot corner
    /// 0,0 lies at <paramref name="origin"/> (project inches), else at the floor's own origin, else at project 0,0.
    /// </summary>
    /// <exception cref="ToolException">No levels, an unknown floor or level, or no level for the floor.</exception>
    public static ModelSnapshot Read(Document document, HousePlan plan, string? floorText, JsonNode? levelNode, Pt? origin)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(plan);
        var levels = new FilteredElementCollector(document).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ToList();
        if (levels.Count == 0)
        {
            throw new ToolException("The model has no levels. Run setup_project first (it creates the levels and plans), then build and check.");
        }

        var stories = levels.Where(IsStory).ToList();
        if (stories.Count == 0)
        {
            stories = levels;
        }

        var floor = string.IsNullOrWhiteSpace(floorText) ? null : FindFloor(plan, floorText);
        var level = levelNode is null ? null : FindLevel(document, levels, levelNode);
        string pairing;
        if (level is null)
        {
            floor ??= plan.Floors[0];
            (level, pairing) = LevelForFloor(floor, levels, stories);
        }
        else if (floor is null)
        {
            (floor, pairing) = FloorForLevel(plan, level, stories);
        }
        else
        {
            pairing = "as given";
        }

        var at = origin ?? floor.Origin ?? new Pt(0, 0);
        var next = stories.FirstOrDefault(l => l.Elevation > level.Elevation + 1e-6 && l.Id != level.Id);
        var planView = PlanViewOf(document, level);
        var snapshot = new ModelSnapshot
        {
            LevelName = level.Name,
            LevelId = RevitIds.Text(level.Id),
            Floor = floor,
            Pairing = pairing,
            Origin = at,
            NextLevelName = next?.Name,
            FloorHeight = next is null ? null : (next.Elevation - level.Elevation) * 12,
            HasPlanView = planView is not null,
        };

        var reader = new LevelReader(document, level, at, planView, snapshot);
        reader.ReadWalls();
        reader.ReadOpenings();
        reader.ReadRooms();
        reader.ReadStairs();
        return snapshot;
    }

    /// <summary>True for a building storey level (setup_project's GROUND LEVEL and PARAPET are not).</summary>
    public static bool IsStory(Level level)
    {
        try
        {
            return level.get_Parameter(BuiltInParameter.LEVEL_IS_BUILDING_STORY) is not { } story || story.AsInteger() != 0;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return true;
        }
    }

    /// <summary>Letters and digits only, lower case ("GROUND FLOOR" and "Ground floor" give "groundfloor").</summary>
    public static string NameKey(string? text) =>
        new string((text ?? string.Empty).ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    private static PlanFloor FindFloor(HousePlan plan, string text)
    {
        var trimmed = text.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            if (number >= 1 && number <= plan.Floors.Count)
            {
                return plan.Floors[number - 1];
            }
        }
        else if (plan.Floors.FirstOrDefault(f => NameKey(f.Name) == NameKey(trimmed)) is { } named)
        {
            return named;
        }

        throw new ToolException($"There is no floor '{text}' in the saved plan; floors: {string.Join(", ", plan.Floors.Select((f, i) => $"{i + 1} = {f.Name}"))}.");
    }

    private static Level FindLevel(Document document, List<Level> levels, JsonNode node)
    {
        if (RevitIds.TryParse(node, out var id) && document.GetElement(id) is Level byId)
        {
            return byId;
        }

        var text = node is JsonValue value && value.TryGetValue<string>(out var s) ? s.Trim() : node.ToJsonString();
        return levels.FirstOrDefault(l => string.Equals(l.Name, text, StringComparison.OrdinalIgnoreCase))
            ?? levels.FirstOrDefault(l => NameKey(l.Name) == NameKey(text))
            ?? throw new ToolException($"No level '{text}' in this model; levels: {string.Join(", ", levels.Select(l => l.Name))}.");
    }

    private static (Level Level, string Pairing) LevelForFloor(PlanFloor floor, List<Level> levels, List<Level> stories)
    {
        var key = NameKey(floor.Name);
        if (levels.FirstOrDefault(l => NameKey(l.Name) == key) is { } same)
        {
            return (same, "level named like the floor");
        }

        var word = FirstWord(floor.Name);
        if (IsTellingWord(word) && stories.Where(l => NameKey(l.Name).Contains(word, StringComparison.Ordinal)).ToList() is [var similar])
        {
            return (similar, $"level whose name contains '{word}'");
        }

        if (floor.Index < stories.Count)
        {
            return (stories[floor.Index], $"storey {floor.Index + 1} in elevation order");
        }

        throw new ToolException($"No level for {floor.Name}: the model has the storeys {string.Join(", ", stories.Select(l => l.Name))}. Pass level (name or id), or run setup_project with the number of floors.");
    }

    private static (PlanFloor Floor, string Pairing) FloorForLevel(HousePlan plan, Level level, List<Level> stories)
    {
        var key = NameKey(level.Name);
        if (plan.Floors.FirstOrDefault(f => NameKey(f.Name) == key) is { } same)
        {
            return (same, "floor named like the level");
        }

        if (plan.Floors.Where(f => FirstWord(f.Name) is var word && IsTellingWord(word) && key.Contains(word, StringComparison.Ordinal)).ToList() is [var similar])
        {
            return (similar, $"floor whose first word '{FirstWord(similar.Name)}' is in the level name");
        }

        var index = stories.FindIndex(l => l.Id == level.Id);
        if (index >= 0 && index < plan.Floors.Count)
        {
            return (plan.Floors[index], $"storey {index + 1} in elevation order");
        }

        throw new ToolException($"Which plan floor is level {level.Name}? Pass floor (name or number); the plan's floors: {string.Join(", ", plan.Floors.Select((f, i) => $"{i + 1} = {f.Name}"))}.");
    }

    private static string FirstWord(string name)
    {
        var word = name.Trim().Split([' ', '-', '_'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        return NameKey(word);
    }

    /// <summary>True for a first word long and specific enough to pair a floor with a level by name ("ground", "first").</summary>
    private static bool IsTellingWord(string word) => word.Length >= 4 && !GenericWords.Contains(word);

    /// <summary>
    /// The level's floor plan to read door swings in: the plan named like the level (setup_project names it so), else a
    /// primary (not dependent) plan that is not a site plan, else any floor plan of the level.
    /// </summary>
    private static ViewPlan? PlanViewOf(Document document, Level level)
    {
        var plans = new FilteredElementCollector(document).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
            .Where(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel is { } planLevel && planLevel.Id == level.Id)
            .ToList();
        return plans.FirstOrDefault(v => string.Equals(v.Name, level.Name, StringComparison.OrdinalIgnoreCase))
            ?? plans.FirstOrDefault(v => v.GetPrimaryViewId() == ElementId.InvalidElementId && !v.Name.Contains("site", StringComparison.OrdinalIgnoreCase))
            ?? plans.FirstOrDefault();
    }

    private sealed class LevelReader
    {
        private readonly Document _document;
        private readonly Level _level;
        private readonly Pt _origin;
        private readonly View? _planView;
        private readonly ModelSnapshot _snapshot;

        public LevelReader(Document document, Level level, Pt origin, View? planView, ModelSnapshot snapshot)
        {
            _document = document;
            _level = level;
            _origin = origin;
            _planView = planView;
            _snapshot = snapshot;
        }

        public void ReadWalls()
        {
            var read = 0;
            foreach (var wall in new FilteredElementCollector(_document).OfClass(typeof(Wall)).Cast<Wall>())
            {
                // A stacked wall's members lie on its line too: the stacked parent stands for the whole wall.
                if (wall.LevelId != _level.Id || IsDemolished(wall) || wall.IsStackedWallMember)
                {
                    continue;
                }

                if (++read > MaxElements)
                {
                    _snapshot.Notes.Add($"More than {MaxElements} walls on the level: only the first were read.");
                    break;
                }

                try
                {
                    if (wall.Location is not LocationCurve { Curve: { } curve })
                    {
                        continue;
                    }

                    if (curve is not Line line)
                    {
                        _snapshot.CurvedWalls.Add(RevitIds.Text(wall.Id));
                        continue;
                    }

                    var shift = CentrelineShift(wall);
                    var type = wall.WallType;
                    _snapshot.Walls.Add(new ModelWall(
                        RevitIds.Text(wall.Id),
                        P(line.GetEndPoint(0) + shift),
                        P(line.GetEndPoint(1) + shift),
                        wall.Width * 12,
                        type?.Name ?? "?",
                        type is null || type.Kind == WallKind.Basic));
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    _snapshot.Notes.Add($"Wall {RevitIds.Text(wall.Id)} could not be read: {ex.Message}");
                }
            }
        }

        public void ReadOpenings()
        {
            ReadFamilyOpenings(BuiltInCategory.OST_Doors, "door");
            ReadFamilyOpenings(BuiltInCategory.OST_Windows, "window");
            var read = 0;
            foreach (var opening in new FilteredElementCollector(_document).OfClass(typeof(Opening)).Cast<Opening>())
            {
                try
                {
                    if (opening.Host is not Wall host || host.LevelId != _level.Id || !opening.IsRectBoundary || ++read > MaxElements)
                    {
                        continue;
                    }

                    var rect = opening.BoundaryRect;
                    if (rect is null || rect.Count < 2)
                    {
                        continue;
                    }

                    var a = rect[0];
                    var b = rect[1];
                    var width = Math.Sqrt(((a.X - b.X) * (a.X - b.X)) + ((a.Y - b.Y) * (a.Y - b.Y)));
                    var sill = Math.Min(a.Z, b.Z) - _level.ProjectElevation;
                    _snapshot.Openings.Add(new ModelOpening(
                        RevitIds.Text(opening.Id),
                        "opening",
                        RevitIds.Text(host.Id),
                        P((a + b) * 0.5),
                        width * 12,
                        Math.Abs(a.Z - b.Z) * 12,
                        sill * 12,
                        "Wall opening",
                        null));
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    _snapshot.Notes.Add($"Opening {RevitIds.Text(opening.Id)} could not be read: {ex.Message}");
                }
            }
        }

        public void ReadRooms()
        {
            var options = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish };
            var read = 0;
            foreach (var room in new FilteredElementCollector(_document).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>())
            {
                if (room.LevelId != _level.Id || ++read > MaxElements)
                {
                    continue;
                }

                try
                {
                    if (room.Location is not LocationPoint point)
                    {
                        _snapshot.UnplacedRooms++;
                        continue;
                    }

                    Box? clear = null;
                    if (room.Area > 1e-6 && room.GetBoundarySegments(options) is { Count: > 0 } loops)
                    {
                        var points = new List<Pt>();
                        foreach (var segment in loops[0])
                        {
                            var curve = segment.GetCurve();
                            points.Add(P(curve.GetEndPoint(0)));
                            points.Add(P(curve.GetEndPoint(1)));
                            if (curve is not Line)
                            {
                                points.Add(P(curve.Evaluate(0.5, true)));
                            }
                        }

                        if (points.Count >= 2)
                        {
                            clear = Box.Of(points);
                        }
                    }

                    _snapshot.Rooms.Add(new ModelRoom(
                        RevitIds.Text(room.Id),
                        room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? string.Empty,
                        room.Number ?? string.Empty,
                        P(point.Point),
                        room.Area * 144,
                        clear));
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    _snapshot.Notes.Add($"Room {RevitIds.Text(room.Id)} could not be read: {ex.Message}");
                }
            }
        }

        public void ReadStairs()
        {
            foreach (var element in new FilteredElementCollector(_document).OfCategory(BuiltInCategory.OST_Stairs).WhereElementIsNotElementType())
            {
                try
                {
                    var baseLevel = element.get_Parameter(BuiltInParameter.STAIRS_BASE_LEVEL_PARAM)?.AsElementId();
                    var onLevel = baseLevel is not null && baseLevel != ElementId.InvalidElementId ? baseLevel == _level.Id : element.LevelId == _level.Id;
                    if (!onLevel)
                    {
                        continue;
                    }

                    var bounds = element.get_BoundingBox(null);
                    Box? box = bounds is null ? null : new Box((bounds.Min.X * 12) - _origin.X, (bounds.Min.Y * 12) - _origin.Y, (bounds.Max.X * 12) - _origin.X, (bounds.Max.Y * 12) - _origin.Y);
                    var topId = element.get_Parameter(BuiltInParameter.STAIRS_TOP_LEVEL_PARAM)?.AsElementId();
                    var top = topId is null ? null : (_document.GetElement(topId) as Level)?.Name;
                    if (element is Stairs stairs)
                    {
                        _snapshot.Stairs.Add(new ModelStair(
                            RevitIds.Text(element.Id),
                            box,
                            stairs.ActualRisersNumber,
                            stairs.ActualRiserHeight * 12,
                            stairs.ActualTreadDepth * 12,
                            stairs.Height * 12,
                            top));
                    }
                    else
                    {
                        _snapshot.Stairs.Add(new ModelStair(RevitIds.Text(element.Id), box, null, null, null, null, top));
                    }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    _snapshot.Notes.Add($"Stair {RevitIds.Text(element.Id)} could not be read: {ex.Message}");
                }
            }
        }

        private void ReadFamilyOpenings(BuiltInCategory category, string kind)
        {
            var read = 0;
            foreach (var instance in new FilteredElementCollector(_document).OfCategory(category).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>())
            {
                try
                {
                    var host = instance.Host as Wall;
                    var onLevel = instance.LevelId == _level.Id || (instance.LevelId == ElementId.InvalidElementId && host is not null && host.LevelId == _level.Id);
                    if (!onLevel || IsDemolished(instance) || instance.Location is not LocationPoint point)
                    {
                        continue;
                    }

                    if (++read > MaxElements)
                    {
                        break;
                    }

                    var (width, height) = FamilySizes.Of(instance);
                    var sill = instance.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM) is { StorageType: StorageType.Double, HasValue: true } s ? s.AsDouble() : (double?)null;
                    _snapshot.Openings.Add(new ModelOpening(
                        RevitIds.Text(instance.Id),
                        kind,
                        host is null ? null : RevitIds.Text(host.Id),
                        P(point.Point),
                        width * 12,
                        height * 12,
                        sill * 12,
                        FamilySizes.FullName(instance.Symbol),
                        kind == "door" ? ReadSwing(instance, width) : null));
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    _snapshot.Notes.Add($"{(kind == "door" ? "Door" : "Window")} {RevitIds.Text(instance.Id)} could not be read: {ex.Message}");
                }
            }
        }

        /// <summary>The door's swing arc from its plan symbol in the level's floor plan (radius near the width or half of it).</summary>
        private ModelSwing? ReadSwing(FamilyInstance door, double? width)
        {
            if (_planView is null)
            {
                return null;
            }

            try
            {
                var geometry = door.get_Geometry(new Options { View = _planView });
                if (geometry is null)
                {
                    return null;
                }

                var arcs = new List<Arc>();
                CollectArcs(geometry, arcs, 0);
                var candidates = arcs.Where(a => a.IsBound && a.Radius >= 0.75 && a.Radius <= 6.5 && SweepDegrees(a) is >= 60 and <= 120).ToList();
                if (candidates.Count == 0)
                {
                    return null;
                }

                Arc best;
                if (width is { } w && w > 0)
                {
                    best = candidates.OrderBy(a => Math.Min(Math.Abs(a.Radius - w), Math.Abs(a.Radius - (w / 2)))).First();
                    var miss = Math.Min(Math.Abs(best.Radius - w), Math.Abs(best.Radius - (w / 2)));
                    if (miss > w * 0.25)
                    {
                        return null;
                    }
                }
                else
                {
                    best = candidates.OrderByDescending(a => a.Radius).First();
                }

                return new ModelSwing(P(best.Center), P(best.Evaluate(0.5, true)), best.Radius * 12);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return null;
            }
        }

        private static void CollectArcs(GeometryElement element, List<Arc> arcs, int depth)
        {
            foreach (var item in element)
            {
                switch (item)
                {
                    case Arc arc:
                        arcs.Add(arc);
                        break;
                    case GeometryInstance instance when depth < 3:
                        if (instance.GetInstanceGeometry() is { } nested)
                        {
                            CollectArcs(nested, arcs, depth + 1);
                        }

                        break;
                }
            }
        }

        private static double SweepDegrees(Arc arc) => arc.Radius > 1e-9 ? arc.Length / arc.Radius * 180 / Math.PI : 0;

        private Pt P(XYZ point) => new((point.X * 12) - _origin.X, (point.Y * 12) - _origin.Y);

        private static bool IsDemolished(Element element)
        {
            try
            {
                return element.DemolishedPhaseId != ElementId.InvalidElementId;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return false;
            }
        }

        /// <summary>
        /// The shift from the wall's location line to its centreline: zero for "Wall Centerline"; for the other location
        /// lines half the width (finish faces) or the compound structure's offset (core lines), towards the exterior or
        /// interior side (<see cref="Wall.Orientation"/> points to the exterior).
        /// </summary>
        private static XYZ CentrelineShift(Wall wall)
        {
            try
            {
                var key = wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM)?.AsInteger() ?? 0;
                var line = (WallLocationLine)key;
                double toward;
                switch (line)
                {
                    case WallLocationLine.WallCenterline:
                        return XYZ.Zero;
                    case WallLocationLine.FinishFaceExterior:
                        toward = wall.Width / 2;
                        break;
                    case WallLocationLine.FinishFaceInterior:
                        toward = -wall.Width / 2;
                        break;
                    default:
                        var structure = wall.WallType?.GetCompoundStructure();
                        if (structure is null)
                        {
                            return XYZ.Zero;
                        }

                        // Calibrate the sign: the exterior finish face lies half the width towards the exterior.
                        var exterior = structure.GetOffsetForLocationLine(WallLocationLine.FinishFaceExterior);
                        var sign = exterior >= 0 ? 1.0 : -1.0;
                        toward = structure.GetOffsetForLocationLine(line) * sign;
                        break;
                }

                // The location line lies "toward" feet on the exterior side of the centreline.
                return wall.Orientation * -toward;
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidCastException)
            {
                return XYZ.Zero;
            }
        }
    }
}
