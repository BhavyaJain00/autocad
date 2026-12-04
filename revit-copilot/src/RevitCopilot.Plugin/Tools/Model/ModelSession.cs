using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Json;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;
using RevitCopilot.Plugin.Tools.Inspect;

namespace RevitCopilot.Plugin.Tools.Model;

/// <summary>What one create_elements item made: its element ids and a compact summary for the AI.</summary>
/// <param name="Ids">Created elements (the main one first).</param>
/// <param name="Summary">Key geometry and properties (lengths in RevitUnits.Length form, points in RevitUnits.Point form).</param>
internal sealed record ItemOutcome(IReadOnlyList<ElementId> Ids, JsonObject Summary);

/// <summary>
/// State of one create_elements call inside its write (one undo step): the document, the default level, the ids
/// created so far, notes for the AI, Watch-mode steps, and lookups shared by the item builders (levels, plan views,
/// walls near a point). API context only.
/// </summary>
internal sealed class ModelSession
{
    /// <summary>Matching tolerance for lengths (1/32 inch, in feet).</summary>
    public const double Tolerance = 1.0 / 384.0;

    private readonly JsonNode? _callLevel;
    private readonly List<ElementId> _itemIds = [];
    private Level? _defaultLevel;
    private bool _pending;

    /// <summary>Creates the session for one write.</summary>
    public ModelSession(WriteScope scope, ToolContext context, JsonNode? callLevel, CancellationToken cancellationToken)
    {
        Scope = scope;
        Context = context;
        _callLevel = callLevel;
        CancellationToken = cancellationToken;
    }

    /// <summary>The write scope (one undo step).</summary>
    public WriteScope Scope { get; }

    /// <summary>The tool call context (logging).</summary>
    public ToolContext Context { get; }

    /// <summary>Stop in the panel.</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>The document being changed.</summary>
    public Document Doc => Scope.Document;

    /// <summary>Notes for the AI (created types, rooms not enclosed, assumptions), returned as warnings.</summary>
    public List<string> Notes { get; } = [];

    /// <summary>Every element created by the call, in order.</summary>
    public List<ElementId> AllIds { get; } = [];

    /// <summary>The item being built.</summary>
    public ItemArgs? Item { get; private set; }

    /// <summary>
    /// Level of items without their own: the call's level, else the level of the active plan view, else the lowest
    /// level. Resolved when first needed, so a call can create its level first and then use it by name.
    /// </summary>
    public Level DefaultLevel => _defaultLevel ??= ResolveDefaultLevel();

    /// <summary>Starts an item.</summary>
    public void BeginItem(ItemArgs item)
    {
        Item = item;
        _itemIds.Clear();
    }

    /// <summary>Ids created for the current item.</summary>
    public IReadOnlyList<ElementId> ItemIds => [.. _itemIds];

    /// <summary>Registers a created element (shown at the next <see cref="Step"/>).</summary>
    public void Created(ElementId id)
    {
        if (id is null || id == ElementId.InvalidElementId || _itemIds.Contains(id))
        {
            return;
        }

        _itemIds.Add(id);
        AllIds.Add(id);
        _pending = true;
    }

    /// <summary>
    /// Commits what was created since the last step (still one undo step), so Revit's errors and warnings surface here
    /// and are attributed to the current item. Watch mode also redraws and pauses; Fast mode only commits. No-op when
    /// nothing new was created.
    /// </summary>
    public void Step()
    {
        CancellationToken.ThrowIfCancellationRequested();
        if (!_pending)
        {
            return;
        }

        _pending = false;
        if (Scope.StepPause > TimeSpan.Zero)
        {
            Scope.Checkpoint();
        }
        else
        {
            Scope.CommitStep();
        }

        CancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>Adds a note for the AI, prefixed with the current item label.</summary>
    public void Note(string text)
    {
        var line = Item is null ? text : Item.Label + ": " + text;
        if (!Notes.Contains(line))
        {
            Notes.Add(line);
        }
    }

    /// <summary>
    /// Model-coordinate height of <paramref name="level"/> for geometry (lines, loops, insertion points): its elevation
    /// from the project origin. Level.Elevation is relative to the survey point when the level's Elevation Base is set
    /// so; use it only for displayed values and level-to-level differences.
    /// </summary>
    public static double Z(Level level) => level.ProjectElevation;

    /// <summary>All levels, lowest first.</summary>
    public List<Level> Levels() =>
        [.. new FilteredElementCollector(Doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>The item's level field (<paramref name="field"/>), else <see cref="DefaultLevel"/>.</summary>
    public Level LevelOf(ItemArgs item, string field = "level") =>
        item.Has(field) ? FindLevel(item.Node(field), $"{item.Label}.{field}") : DefaultLevel;

    /// <summary>
    /// A level by id or name: exact (case-insensitive), else the one level whose name contains the text (the same rule
    /// as <see cref="InspectLookup.FindLevel"/>); an error listing the levels when missing.
    /// </summary>
    public Level FindLevel(JsonNode? node, string what)
    {
        var levels = Levels();
        if (RevitIds.TryParse(node, out var id) && Doc.GetElement(id) is Level byId)
        {
            return byId;
        }

        var name = CopilotJson.TryGetString(node)?.Trim() ?? node?.ToJsonString() ?? string.Empty;
        var partial = name.Length == 0 ? new List<Level>() : levels.Where(l => l.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();
        return levels.FirstOrDefault(l => string.Equals(l.Name.Trim(), name, StringComparison.OrdinalIgnoreCase))
            ?? (partial.Count == 1 ? partial[0] : null)
            ?? throw new ToolException($"{what}: no level '{name}'. Levels: {DescribeLevels(levels)}. Create it with an item {{\"type\":\"level\",\"name\":...,\"elevation\":...}} first.");
    }

    /// <summary>The next level above <paramref name="level"/>, or null.</summary>
    public Level? LevelAbove(Level level) =>
        Levels().FirstOrDefault(l => l.Elevation > level.Elevation + Tolerance);

    /// <summary>"Ground Floor (0'-0\"), First Floor (10'-6\")".</summary>
    public static string DescribeLevels(IEnumerable<Level> levels)
    {
        var text = string.Join(", ", levels.Take(12).Select(l => $"{l.Name} ({RevitUnits.FeetInchText(l.Elevation)})"));
        return text.Length == 0 ? "none" : text;
    }

    /// <summary>A floor plan view of <paramref name="level"/> (the active view when it is one), or null.</summary>
    public ViewPlan? PlanViewOf(Level level)
    {
        if (Scope.UiDocument?.ActiveView is ViewPlan { IsTemplate: false, ViewType: ViewType.FloorPlan, GenLevel: { } activeLevel } active &&
            activeLevel.Id == level.Id)
        {
            return active;
        }

        return new FilteredElementCollector(Doc)
            .OfClass(typeof(ViewPlan))
            .Cast<ViewPlan>()
            .Where(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel is { } planLevel && planLevel.Id == level.Id)
            .OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    /// <summary>The item's view field (name or id), else the active view; plan, drafting and legend views only.</summary>
    public View AnnotationView(ItemArgs item)
    {
        View? view;
        if (item.Has("view"))
        {
            view = FindView(item.Node("view"), $"{item.Label}.view");
        }
        else
        {
            view = Scope.UiDocument?.ActiveView
                ?? throw item.Error("no view given and this model is not the active one. Give view (name or id of a plan or drafting view).");
        }

        if (view.IsTemplate)
        {
            throw item.FieldError("view", $"'{view.Name}' is a view template. Give a real plan or drafting view.");
        }

        if (view is not ViewPlan && view.ViewType is not (ViewType.DraftingView or ViewType.Legend))
        {
            throw item.Error($"the view '{view.Name}' is a {view.ViewType}; this item can be placed in plan, drafting and legend views only. Give view (a floor plan such as the level's plan, or a drafting view).");
        }

        return view;
    }

    /// <summary>
    /// A view by id, name (case-insensitive; a floor plan wins over the ceiling plan of the same name) or "Floor Plan:
    /// Name" - the same rules as the read tools (<see cref="InspectLookup.FindView"/>).
    /// </summary>
    public View FindView(JsonNode? node, string what)
    {
        try
        {
            return InspectLookup.FindView(Scope.Application, Doc, node);
        }
        catch (ToolException ex)
        {
            throw new ToolException($"{what}: {ex.Message}", ex);
        }
    }

    /// <summary>A view's name with its kind for results: "Floor Plan: First Floor" (Revit's view title).</summary>
    public static string ViewLabel(View view) => $"{InspectLookup.KindLabel(view)}: {view.Name}";

    /// <summary>A view point for annotation: plan views at their level's elevation, others at z = 0.</summary>
    public static XYZ OnView(View view, XYZ plan) =>
        new(plan.X, plan.Y, view is ViewPlan { GenLevel: { } level } ? Z(level) : 0);

    /// <summary>
    /// The wall whose location line passes nearest to <paramref name="at"/> among the walls based on
    /// <paramref name="level"/> (within <paramref name="maxDistance"/> feet).
    /// </summary>
    public Wall NearestWall(ItemArgs item, XYZ at, Level level, double maxDistance)
    {
        Wall? best = null;
        var bestDistance = double.MaxValue;
        foreach (var wall in new FilteredElementCollector(Doc).OfClass(typeof(Wall)).Cast<Wall>())
        {
            if (wall.LevelId != level.Id || wall.Location is not LocationCurve { Curve: { } curve })
            {
                continue;
            }

            var distance = PlanDistance(curve, at);
            if (distance < bestDistance)
            {
                best = wall;
                bestDistance = distance;
            }
        }

        if (best is null)
        {
            throw item.Error($"there is no wall on level '{level.Name}'. Create the walls first (same call is fine), or give wall (id) / level.");
        }

        if (bestDistance > maxDistance + Tolerance)
        {
            throw item.Error($"no wall passes within {RevitUnits.FeetInchText(maxDistance)} of {RevitUnits.PointInput(at)} on level '{level.Name}'; the nearest is wall {RevitIds.Text(best.Id)}, {RevitUnits.FeetInchText(bestDistance)} away. Give a point on the wall's location line (its centre line) or wall (id).");
        }

        return best;
    }

    /// <summary>Plan (XY) distance from a point to a curve.</summary>
    public static double PlanDistance(Curve curve, XYZ point)
    {
        var z = curve.GetEndPoint(0).Z;
        var projected = curve.Project(new XYZ(point.X, point.Y, z));
        if (projected?.XYZPoint is not { } on)
        {
            return double.MaxValue;
        }

        return Flat(on).DistanceTo(Flat(point));
    }

    /// <summary>The point with z = 0.</summary>
    public static XYZ Flat(XYZ point) => new(point.X, point.Y, 0);

    /// <summary>Horizontal unit vector of <paramref name="vector"/> (zero when vertical).</summary>
    public static XYZ FlatUnit(XYZ vector)
    {
        var flat = new XYZ(vector.X, vector.Y, 0);
        return flat.GetLength() < 1e-9 ? XYZ.Zero : flat.Normalize();
    }

    /// <summary>Unit direction in plan for an angle in degrees counter-clockwise from east.</summary>
    public static XYZ DirectionOf(double degrees)
    {
        var radians = degrees * Math.PI / 180.0;
        var x = Math.Cos(radians);
        var y = Math.Sin(radians);
        return new XYZ(Math.Abs(x) < 1e-12 ? 0 : x, Math.Abs(y) < 1e-12 ? 0 : y, 0);
    }

    /// <summary>A compass word for a plan direction ("north", "south-east") with its angle, e.g. "north (90 deg)".</summary>
    public static string Compass(XYZ vector)
    {
        var flat = FlatUnit(vector);
        if (flat.IsZeroLength())
        {
            return "vertical";
        }

        var degrees = Math.Atan2(flat.Y, flat.X) * 180.0 / Math.PI;
        if (degrees < 0)
        {
            degrees += 360;
        }

        string[] names = ["east", "north-east", "north", "north-west", "west", "south-west", "south", "south-east"];
        var name = names[(int)Math.Round(degrees / 45.0) % 8];
        return string.Create(CultureInfo.InvariantCulture, $"{name} ({Math.Round(degrees) % 360} deg)");
    }

    /// <summary>Area for results: {"sqft", "sqm"} from square feet.</summary>
    public static JsonObject Area(double squareFeet) => new()
    {
        ["sqft"] = Math.Round(squareFeet, 2),
        ["sqm"] = Math.Round(squareFeet * 0.09290304, 2),
    };

    /// <summary>Sets a length/number parameter when it exists and is writable; true when set.</summary>
    public static bool TrySet(Element element, BuiltInParameter parameter, double value)
    {
        var p = element.get_Parameter(parameter);
        if (p is null || p.IsReadOnly || p.StorageType != StorageType.Double)
        {
            return false;
        }

        return p.Set(value);
    }

    /// <summary>Sets an element-id parameter when it exists and is writable; true when set.</summary>
    public static bool TrySet(Element element, BuiltInParameter parameter, ElementId value)
    {
        var p = element.get_Parameter(parameter);
        if (p is null || p.IsReadOnly || p.StorageType != StorageType.ElementId)
        {
            return false;
        }

        return p.Set(value);
    }

    /// <summary>Sets a text parameter when it exists and is writable; true when set.</summary>
    public static bool TrySet(Element element, BuiltInParameter parameter, string value)
    {
        var p = element.get_Parameter(parameter);
        if (p is null || p.IsReadOnly || p.StorageType != StorageType.String)
        {
            return false;
        }

        return p.Set(value);
    }

    /// <summary>A double parameter's value, or null.</summary>
    public static double? Read(Element element, BuiltInParameter parameter)
    {
        var p = element.get_Parameter(parameter);
        return p is { HasValue: true, StorageType: StorageType.Double } ? p.AsDouble() : null;
    }

    /// <summary>Lines from a point list; closes back to the first point when <paramref name="closed"/>.</summary>
    /// <exception cref="ToolException">Two consecutive points are the same.</exception>
    public static List<Line> Segments(ItemArgs item, string field, IReadOnlyList<XYZ> points, bool closed, double z)
    {
        if (points.Count < (closed ? 3 : 2))
        {
            throw item.FieldError(field, closed ? "closed needs at least 3 different points." : "needs at least 2 points.");
        }

        var lines = new List<Line>();
        var count = closed ? points.Count : points.Count - 1;
        for (var i = 0; i < count; i++)
        {
            var a = points[i];
            var b = points[(i + 1) % points.Count];
            if (Flat(a).DistanceTo(Flat(b)) < 0.0026)
            {
                throw item.FieldError(field, string.Create(CultureInfo.InvariantCulture, $"points {i} and {(i + 1) % points.Count} are the same point ({RevitUnits.PointInput(a)}); remove one."));
            }

            lines.Add(Line.CreateBound(new XYZ(a.X, a.Y, z), new XYZ(b.X, b.Y, z)));
        }

        return lines;
    }

    /// <summary>A closed polygon (the last point may repeat the first) as a curve loop at height <paramref name="z"/>.</summary>
    public static CurveLoop Loop(ItemArgs item, string field, IReadOnlyList<XYZ> polygon, double z)
    {
        var points = OpenPolygon(polygon);
        if (points.Count < 3)
        {
            throw item.FieldError(field, "a closed outline needs at least 3 different points.");
        }

        try
        {
            return CurveLoop.Create([.. Segments(item, field, points, closed: true, z).Cast<Curve>()]);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            throw item.FieldError(field, "the points do not make a closed outline (" + ex.Message + ").");
        }
    }

    /// <summary>The polygon without a repeated closing point.</summary>
    public static List<XYZ> OpenPolygon(IReadOnlyList<XYZ> polygon)
    {
        var points = polygon.ToList();
        if (points.Count > 3 && Flat(points[0]).DistanceTo(Flat(points[^1])) < 0.0026)
        {
            points.RemoveAt(points.Count - 1);
        }

        return points;
    }

    /// <summary>Signed plan area (positive when counter-clockwise), square feet.</summary>
    public static double SignedArea(IReadOnlyList<XYZ> polygon)
    {
        double sum = 0;
        for (var i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % polygon.Count];
            sum += (a.X * b.Y) - (b.X * a.Y);
        }

        return sum / 2.0;
    }

    /// <summary>Plan bounding box of points: {min, max} in RevitUnits.Point form.</summary>
    public static JsonObject Box(IEnumerable<XYZ> points)
    {
        var list = points.ToList();
        return new JsonObject
        {
            ["min"] = RevitUnits.Point(new XYZ(list.Min(p => p.X), list.Min(p => p.Y), 0)),
            ["max"] = RevitUnits.Point(new XYZ(list.Max(p => p.X), list.Max(p => p.Y), 0)),
        };
    }

    private Level ResolveDefaultLevel()
    {
        if (_callLevel is not null)
        {
            return FindLevel(_callLevel, "level");
        }

        if (Scope.UiDocument?.ActiveView is ViewPlan { GenLevel: { } planLevel })
        {
            return planLevel;
        }

        return Levels().FirstOrDefault()
            ?? throw new ToolException("This model has no levels. Add an item {\"type\":\"level\",\"name\":\"Ground Floor\",\"elevation\":0} first.");
    }
}
