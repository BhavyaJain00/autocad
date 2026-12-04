using System.Globalization;
using System.Text.Json.Nodes;
using RevitCopilot.Core.Accuracy;

namespace RevitCopilot.Plugin.Tools.Accuracy;

/// <summary>What check_model found on one level.</summary>
internal sealed class ModelCheckReport
{
    /// <summary>Errors, warnings and hints, errors first.</summary>
    public required IReadOnlyList<PlanFinding> Findings { get; init; }

    /// <summary>Per planned room: planned and measured clear size.</summary>
    public required JsonArray Rooms { get; init; }

    /// <summary>Walls whose number of doors / windows differs from the plan.</summary>
    public required JsonArray OpeningsByWall { get; init; }

    /// <summary>Counts of what was read.</summary>
    public required JsonObject Read { get; init; }

    /// <summary>Number of errors.</summary>
    public int Errors => Findings.Count(f => f.Severity == Severity.Error);

    /// <summary>Number of warnings.</summary>
    public int Warnings => Findings.Count(f => f.Severity == Severity.Warning);
}

/// <summary>
/// check_model's judgement (pure, no Revit types): compares a <see cref="ModelSnapshot"/> of one level with a floor of
/// the validated plan, like AutoCAD's DrawingChecker does with the drawn lines. Walls are matched by centreline
/// (parallel, within 1/2"), rooms by their room point and name, doors and windows by wall and position (1"), the stair by
/// its base level. Every finding gives the place in project feet-inches and the fix.
/// </summary>
internal static class ModelChecker
{
    /// <summary>Tolerance for wall centrelines, thicknesses and room clear sizes (1/2").</summary>
    public const double SizeTolerance = 0.5;

    /// <summary>Tolerance for door and window positions (1").</summary>
    public const double PositionTolerance = 1.0;

    /// <summary>Most findings of one kind.</summary>
    public const int MaxPerKind = 12;

    /// <summary>Checks <paramref name="model"/> against <paramref name="floor"/> placed at <paramref name="origin"/>.</summary>
    public static ModelCheckReport Check(HousePlan plan, PlanFloor floor, Pt origin, ModelSnapshot model, string stage)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(floor);
        ArgumentNullException.ThrowIfNull(model);
        var analysis = new FloorAnalysis(floor, plan.OuterWall);
        var c = new Context(plan, analysis, origin, model);
        var findings = new FindingList();
        var rooms = new JsonArray();
        var byWall = new JsonArray();
        var all = stage == "all";
        var matches = MatchWalls(c);
        if (all || stage == "walls")
        {
            CheckWalls(c, matches, findings);
        }

        if (all || stage == "rooms")
        {
            CheckRooms(c, findings, rooms);
        }

        if (all || stage == "openings")
        {
            CheckOpenings(c, findings, byWall);
        }

        if (all || stage == "stair")
        {
            CheckStair(c, findings);
        }

        foreach (var note in model.Notes.Take(MaxPerKind))
        {
            findings.Hint("not_read", floor.Name, note);
        }

        return new ModelCheckReport
        {
            Findings = findings.Items,
            Rooms = rooms,
            OpeningsByWall = byWall,
            Read = new JsonObject
            {
                ["walls"] = model.Walls.Count,
                ["curvedWalls"] = model.CurvedWalls.Count,
                ["rooms"] = model.Rooms.Count,
                ["unplacedRooms"] = model.UnplacedRooms,
                ["doors"] = model.Openings.Count(o => o.Kind == "door"),
                ["windows"] = model.Openings.Count(o => o.Kind == "window"),
                ["wallOpenings"] = model.Openings.Count(o => o.Kind == "opening"),
                ["stairs"] = model.Stairs.Count,
            },
        };
    }

    // -----------------------------------------------------------------------------------------------------------
    // Walls
    // -----------------------------------------------------------------------------------------------------------

    private static Dictionary<PlanWall, List<WallMatch>> MatchWalls(Context c)
    {
        var result = new Dictionary<PlanWall, List<WallMatch>>();
        foreach (var wall in c.Floor.Walls)
        {
            var list = new List<WallMatch>();
            result[wall] = list;
            if (wall.Length < 1e-6)
            {
                continue;
            }

            foreach (var model in c.Model.Walls)
            {
                if (model.Length < 1e-6)
                {
                    continue;
                }

                var cross = Math.Abs((wall.Direction.X * model.Direction.Y) - (wall.Direction.Y * model.Direction.X));
                if (cross > 0.02)
                {
                    continue;
                }

                var offset = (wall.Side(model.A) + wall.Side(model.B)) / 2;
                if (Math.Abs(offset) > (Math.Max(wall.Thickness, model.Thickness) / 2) + 6)
                {
                    continue;
                }

                var ta = wall.Along(model.A);
                var tb = wall.Along(model.B);
                var from = Math.Min(ta, tb);
                var to = Math.Max(ta, tb);
                if (Math.Min(to, wall.Length) - Math.Max(from, 0) < 1)
                {
                    continue;
                }

                list.Add(new WallMatch(model, offset, from, to));
            }
        }

        return result;
    }

    private static void CheckWalls(Context c, Dictionary<PlanWall, List<WallMatch>> matches, FindingList findings)
    {
        var name = c.Name;
        if (c.Model.Walls.Count == 0)
        {
            findings.Error("no_walls", name, $"No walls on level {c.Model.LevelName}. Build the walls of {name} first (create_elements walls by the planned centrelines and thicknesses), or pass the right level.");
            return;
        }

        var used = new HashSet<ModelWall>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        bool Allow(string kind)
        {
            counts[kind] = counts.TryGetValue(kind, out var n) ? n + 1 : 1;
            return counts[kind] <= MaxPerKind;
        }

        foreach (var wall in c.Floor.Walls)
        {
            var list = matches[wall];
            foreach (var match in list)
            {
                used.Add(match.Model);
            }

            var thick = Inch.Text(wall.Thickness);
            if (list.Count == 0)
            {
                if (Allow("wall_missing"))
                {
                    findings.Error("wall_missing", name, $"Wall {wall.Id} ({thick}) is missing: no wall on its centreline from {c.At(wall.From)} to {c.At(wall.To)}. Add it: create_elements wall from \"{c.Input(wall.From)}\" to \"{c.Input(wall.To)}\", {thick} thick.");
                }

                continue;
            }

            var exact = list.Where(m => Math.Abs(m.Offset) <= SizeTolerance).ToList();
            if (exact.Count == 0)
            {
                var near = list.OrderBy(m => Math.Abs(m.Offset)).First();
                var away = wall.Normal * Math.Sign(near.Offset);
                if (Allow("wall_offset"))
                {
                    findings.Error("wall_offset", name, $"Wall {wall.Id}: model wall {near.Model.Id} lies {Inch.Text(Math.Abs(near.Offset))} {Compass(away)} of the planned centreline ({c.At(wall.From)} to {c.At(wall.To)}). Move it {Inch.Text(Math.Abs(near.Offset))} {Compass(away * -1)} (modify_elements move).");
                }

                continue;
            }

            foreach (var match in exact.Where(m => m.Model.Basic && Math.Abs(m.Model.Thickness - wall.Thickness) > (1.0 / 16) + 1e-6))
            {
                if (Allow("wall_thickness"))
                {
                    findings.Error("wall_thickness", name, $"Wall {wall.Id} is {Inch.Text(match.Model.Thickness)} thick in the model (wall {match.Model.Id}, type \"{match.Model.TypeName}\"); the plan says {thick}. Change its type to a {thick} wall type (modify_elements change_type, e.g. \"Brick - {thick}\" from setup_project; create_types makes one).");
                }
            }

            // Two model walls on top of each other.
            for (var i = 0; i < exact.Count; i++)
            {
                for (var j = i + 1; j < exact.Count; j++)
                {
                    var overlap = Math.Min(exact[i].To, exact[j].To) - Math.Max(exact[i].From, exact[j].From);
                    if (overlap > 1 && Allow("wall_overlap"))
                    {
                        findings.Error("wall_overlap", name, $"Walls {exact[i].Model.Id} and {exact[j].Model.Id} lie on top of each other along wall {wall.Id} for {Inch.Text(overlap)}: delete one (delete_elements).");
                    }
                }
            }

            // Parts of the planned centreline that no model wall covers.
            var covered = Merge(exact.Select(m => (Math.Max(m.From, 0), Math.Min(m.To, wall.Length))));
            foreach (var (from, to) in Gaps(covered, 0, wall.Length).Where(g => g.To - g.From >= 1))
            {
                var junction = string.Empty;
                var joined = from <= 0.01 ? JunctionWith(c.Floor, wall, wall.From)
                    : to >= wall.Length - 0.01 ? JunctionWith(c.Floor, wall, wall.To)
                    : null;
                if (joined is not null)
                {
                    // A wall drawn to the face of the wall it meets: Revit joins them, the room stays closed.
                    if (to - from <= (joined.Thickness / 2) + SizeTolerance)
                    {
                        continue;
                    }

                    junction = $": a gap at the junction with wall {joined.Id}";
                }

                if (Allow("wall_gap"))
                {
                    findings.Error("wall_gap", name, $"Wall {wall.Id} is not built from {c.At(wall.At(from))} to {c.At(wall.At(to))} ({Inch.Text(to - from)}){junction}. Extend the wall so the centrelines meet there, or add the missing piece (create_elements wall from \"{c.Input(wall.At(from))}\" to \"{c.Input(wall.At(to))}\", {thick}).");
                }
            }

            // Model walls running past the planned ends (not into a collinear planned wall).
            foreach (var match in exact)
            {
                var beforeStart = -match.From - wall.ExtendStart;
                if (beforeStart > SizeTolerance && !ContinuesInto(c.Floor, wall, wall.At(-wall.ExtendStart - (beforeStart / 2))) && Allow("wall_overshoot"))
                {
                    findings.Warning("wall_overshoot", name, $"Wall {match.Model.Id} runs {Inch.Text(beforeStart)} past the planned end {c.At(wall.From)} of wall {wall.Id}: shorten it to that point.");
                }

                var afterEnd = match.To - wall.Length - wall.ExtendEnd;
                if (afterEnd > SizeTolerance && !ContinuesInto(c.Floor, wall, wall.At(wall.Length + wall.ExtendEnd + (afterEnd / 2))) && Allow("wall_overshoot"))
                {
                    findings.Warning("wall_overshoot", name, $"Wall {match.Model.Id} runs {Inch.Text(afterEnd)} past the planned end {c.At(wall.To)} of wall {wall.Id}: shorten it to that point.");
                }
            }
        }

        foreach (var extra in c.Model.Walls.Where(w => !used.Contains(w)).Take(MaxPerKind))
        {
            findings.Warning("wall_extra", name, $"Wall {extra.Id} (\"{extra.TypeName}\", {Inch.Text(extra.Thickness)}, {c.At(extra.A)} to {c.At(extra.B)}) is not in the plan: delete it if it is a mistake (a parapet or compound wall is fine).");
        }

        if (c.Model.CurvedWalls.Count > 0)
        {
            findings.Hint("wall_curved", name, $"Curved walls are not checked: {string.Join(", ", c.Model.CurvedWalls.Take(10))}.");
        }
    }

    private static PlanWall? JunctionWith(PlanFloor floor, PlanWall wall, Pt end) =>
        floor.Walls.FirstOrDefault(w => !ReferenceEquals(w, wall) && w.Contains(end, 0.01));

    private static bool ContinuesInto(PlanFloor floor, PlanWall wall, Pt p) =>
        floor.Walls.Any(w => !ReferenceEquals(w, wall) && w.Contains(p, SizeTolerance));

    // -----------------------------------------------------------------------------------------------------------
    // Rooms
    // -----------------------------------------------------------------------------------------------------------

    private static void CheckRooms(Context c, FindingList findings, JsonArray table)
    {
        var name = c.Name;
        var used = new HashSet<ModelRoom>();
        foreach (var room in c.Floor.Rooms)
        {
            if (room.Type == "shaft")
            {
                continue;
            }

            var outdoor = RoomTypes.IsOutdoor(room.Type);
            var box = room.Shape.Bounds;
            var planned = Inch.Size(room.Width, room.Depth);
            var inside = c.Model.Rooms.Where(r => !used.Contains(r) && room.Shape.Contains(r.Location, 0.5)).ToList();
            var match = inside.FirstOrDefault(r => SameName(r.Name, room.Name)) ?? inside.FirstOrDefault();
            if (inside.Count > 1)
            {
                findings.Warning("room_duplicate", name, $"Rooms {string.Join(", ", inside.Select(r => r.Id))} all lie in {room.Name}: keep one and delete the others.");
                foreach (var r in inside)
                {
                    used.Add(r);
                }
            }

            if (match is null)
            {
                var named = c.Model.Rooms.FirstOrDefault(r => !used.Contains(r) && SameName(r.Name, room.Name));
                if (named is not null)
                {
                    used.Add(named);
                    findings.Warning("room_misplaced", name, $"Room \"{named.Name}\" ({named.Id}) is at {c.At(named.Location)}, outside its planned area (x {c.X(box.MinX)} to {c.X(box.MaxX)}, y {c.Y(box.MinY)} to {c.Y(box.MaxY)}): move it to {c.At(room.Shape.Centroid())}.");
                    table.Add(new JsonObject { ["room"] = room.Name, ["id"] = named.Id, ["planned"] = planned, ["measured"] = "room point outside the planned area" });
                    continue;
                }

                var text = $"No room in {room.Name} ({planned} clear, x {c.X(box.MinX)} to {c.X(box.MaxX)}, y {c.Y(box.MinY)} to {c.Y(box.MaxY)}): place one: create_elements room at \"{c.Input(room.Shape.Centroid())}\" named \"{room.Name}\".";
                if (outdoor)
                {
                    findings.Hint("room_missing", name, text);
                }
                else
                {
                    findings.Error("room_missing", name, text);
                }

                table.Add(new JsonObject { ["room"] = room.Name, ["planned"] = planned, ["measured"] = "no room" });
                continue;
            }

            used.Add(match);
            if (IsUnnamed(match.Name))
            {
                findings.Error("room_unnamed", name, $"Room {match.Id} in {room.Name} has no name (\"{match.Name}\"): set its Name to \"{room.Name}\" (set_parameters).");
            }
            else if (!SameName(match.Name, room.Name))
            {
                findings.Warning("room_name", name, $"Room {match.Id} in the planned {room.Name} is named \"{match.Name}\": rename it \"{room.Name}\" (set_parameters Name) unless the user chose that name.");
            }

            if (match.Area <= 1e-6 || match.Clear is not { } clear)
            {
                var text = $"Room {match.Id} ({room.Name}) is not enclosed: a wall around {c.At(room.Shape.Centroid())} is missing or leaves a gap (run check_model stage walls), or add room_separator lines across open sides.";
                if (outdoor)
                {
                    findings.Hint("room_open", name, text);
                }
                else
                {
                    findings.Error("room_open", name, text);
                }

                table.Add(new JsonObject { ["room"] = room.Name, ["id"] = match.Id, ["planned"] = planned, ["measured"] = "not enclosed" });
                continue;
            }

            var measured = Inch.Size(Inch.Snap(clear.Width), Inch.Snap(clear.Height));
            table.Add(new JsonObject
            {
                ["room"] = room.Name,
                ["id"] = match.Id,
                ["planned"] = planned,
                ["measured"] = measured,
                ["areaSqFt"] = Inch.SquareFeet(match.Area),
            });
            if (room.Shape.IsAxisRectangle)
            {
                if (Math.Abs(clear.Width - room.Width) > SizeTolerance || Math.Abs(clear.Height - room.Depth) > SizeTolerance)
                {
                    findings.Error("room_size", name, $"{room.Name} measures {measured} clear in the model; the plan says {planned} (tolerance 1/2\"). Its faces are at x {c.X(clear.MinX)} to {c.X(clear.MaxX)}, y {c.Y(clear.MinY)} to {c.Y(clear.MaxY)}; the plan has x {c.X(box.MinX)} to {c.X(box.MaxX)}, y {c.Y(box.MinY)} to {c.Y(box.MaxY)}: move the walls on the sides that differ.");
                }
                else if (Math.Abs(clear.MinX - box.MinX) > SizeTolerance || Math.Abs(clear.MinY - box.MinY) > SizeTolerance)
                {
                    findings.Warning("room_shift", name, $"{room.Name} has the planned clear size but lies at x {c.X(clear.MinX)} to {c.X(clear.MaxX)}, y {c.Y(clear.MinY)} to {c.Y(clear.MaxY)}; the plan has x {c.X(box.MinX)} to {c.X(box.MaxX)}, y {c.Y(box.MinY)} to {c.Y(box.MaxY)}.");
                }
            }
            else if (Math.Abs(match.Area - room.Shape.Area) > Math.Max(144, room.Shape.Area * 0.01))
            {
                findings.Warning("room_area", name, $"{room.Name} has {Inch.Area(match.Area)} in the model; the plan's outline gives {Inch.Area(room.Shape.Area)}.");
            }
        }

        foreach (var extra in c.Model.Rooms.Where(r => !used.Contains(r)).Take(MaxPerKind))
        {
            findings.Warning("room_extra", name, $"Room {extra.Id} \"{extra.Name}\" at {c.At(extra.Location)} lies in no planned room: delete it or check the plan.");
        }

        if (c.Model.UnplacedRooms > 0)
        {
            findings.Hint("room_unplaced", name, $"{c.Model.UnplacedRooms} unplaced room(s) of level {c.Model.LevelName} exist only in schedules: place or delete them.");
        }
    }

    private static bool SameName(string a, string b) => ModelSnapshotReader.NameKey(a) == ModelSnapshotReader.NameKey(b);

    private static bool IsUnnamed(string name) => ModelSnapshotReader.NameKey(name) is "" or "room";

    // -----------------------------------------------------------------------------------------------------------
    // Doors and windows
    // -----------------------------------------------------------------------------------------------------------

    private static void CheckOpenings(Context c, FindingList findings, JsonArray byWall)
    {
        var name = c.Name;
        var used = new HashSet<ModelOpening>();
        var planned = new Dictionary<PlanWall, (int Doors, int Windows, int ModelDoors, int ModelWindows)>();
        var swingsUnread = 0;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        bool Allow(string kind)
        {
            counts[kind] = counts.TryGetValue(kind, out var n) ? n + 1 : 1;
            return counts[kind] <= MaxPerKind;
        }

        void Count(PlanWall wall, bool door, bool inPlan, bool inModel)
        {
            var (d, w, md, mw) = planned.TryGetValue(wall, out var v) ? v : (0, 0, 0, 0);
            planned[wall] = (d + (door && inPlan ? 1 : 0), w + (!door && inPlan ? 1 : 0), md + (door && inModel ? 1 : 0), mw + (!door && inModel ? 1 : 0));
        }

        foreach (var info in c.Analysis.Openings)
        {
            var o = info.Opening;
            var wall = o.Wall;
            var kinds = o.IsDoor
                ? (o.Kind == "opening" ? new[] { "opening", "door" } : ["door"])
                : (o.Kind == "french" ? new[] { "window", "door" } : ["window"]);
            var centre = o.Offset + (o.Width / 2);
            var label = $"{o.Tag} ({KindText(o)}, {Inch.Text(o.Width)}, wall {wall.Id})";
            var match = c.Model.Openings
                .Where(m => !used.Contains(m) && kinds.Contains(m.Kind) &&
                    Math.Abs(wall.Side(m.Center)) <= (wall.Thickness / 2) + 6 &&
                    wall.Along(m.Center) >= o.Offset - 24 && wall.Along(m.Center) <= o.Offset + o.Width + 24)
                .OrderBy(m => Math.Abs(wall.Along(m.Center) - centre))
                .FirstOrDefault();
            Count(wall, o.IsDoor, inPlan: true, inModel: match is not null);
            if (match is null)
            {
                if (Allow("opening_missing"))
                {
                    findings.Error("opening_missing", name, $"{label} is missing: no {Noun(kinds[0])} around {c.At(o.Center)} (jambs {c.At(o.Start)} to {c.At(o.End)}). Add it: create_elements {(o.IsDoor ? "door" : "window")} in that wall centred at \"{c.Input(o.Center)}\", {Inch.Text(o.Width)} wide.");
                }

                continue;
            }

            used.Add(match);
            var along = wall.Along(match.Center);
            var shift = along - centre;
            if (Math.Abs(shift) > PositionTolerance && Allow("opening_position"))
            {
                findings.Error("opening_position", name, $"{o.Tag} ({Noun(match.Kind)} {match.Id}) is {Inch.Text(Math.Abs(shift))} off: its centre is at {c.At(wall.At(along))}, the plan has {c.At(o.Center)} (jambs {c.At(o.Start)} to {c.At(o.End)}). Move it {Inch.Text(Math.Abs(shift))} {Compass(wall.Direction * -Math.Sign(shift))} (modify_elements move).");
            }

            if (Math.Abs(wall.Side(match.Center)) > (wall.Thickness / 2) + PositionTolerance && Allow("opening_host"))
            {
                findings.Warning("opening_host", name, $"{o.Tag} ({match.Id}) is not in wall {wall.Id}: it sits {Inch.Text(Math.Abs(wall.Side(match.Center)))} from that wall's centreline (host wall {match.HostId ?? "none"}).");
            }

            if (match.Width is { } width)
            {
                if (Math.Abs(width - o.Width) > SizeTolerance && Allow("opening_width"))
                {
                    findings.Error("opening_width", name, $"{o.Tag} ({match.Id}, type \"{match.TypeName}\") is {Inch.Text(width)} wide; the plan says {Inch.Text(o.Width)}. Change its type to a {Inch.Text(o.Width)} wide type (modify_elements change_type; create_types makes one).");
                }
            }
            else
            {
                findings.Hint("opening_width_unknown", name, $"The width of {o.Tag} ({match.Id}, \"{match.TypeName}\") could not be read; check it is {Inch.Text(o.Width)}.");
            }

            if (!o.IsDoor && match.Kind == "window" && match.Sill is { } sill && match.Height is { } height &&
                (Math.Abs(sill - o.Sill) > PositionTolerance || Math.Abs(sill + height - o.Head) > PositionTolerance))
            {
                findings.Hint("opening_height", name, $"{o.Tag} ({match.Id}) has its sill at {Inch.Text(sill)} and head at {Inch.Text(sill + height)}; the plan says sill {Inch.Text(o.Sill)}, head {Inch.Text(o.Head)}.");
            }

            if (o.IsDoor && info.Swings.Count > 0 && match.Kind == "door")
            {
                if (match.Swing is not { } swing)
                {
                    swingsUnread++;
                    continue;
                }

                var side = Math.Sign(wall.Side(swing.Middle));
                if (side != 0 && info.SwingSide != 0 && side != info.SwingSide)
                {
                    var into = side > 0 ? info.Left.Describe() : info.Right.Describe();
                    if (Allow("door_swing_side"))
                    {
                        findings.Error("door_swing_side", name, $"{o.Tag} ({match.Id}) swings into {into} in the model; the plan has it swinging into {info.SwingRoom}. Flip it (modify_elements flip_facing).");
                    }
                }
                else if (o.Kind != "double" && info.HingeUsed is "start" or "end")
                {
                    var planHinge = wall.Along(info.Swings[0].Hinge);
                    var modelHinge = wall.Along(swing.Hinge);
                    if (Math.Abs(planHinge - modelHinge) > Math.Max(3, o.Width / 3) && Allow("door_hinge"))
                    {
                        findings.Warning("door_hinge", name, $"{o.Tag} ({match.Id}) is hinged at the other jamb ({c.At(wall.At(modelHinge))}); the plan has the hinge at {c.At(wall.At(planHinge))}, nearer the corner. Flip its hand (modify_elements flip_hand).");
                    }
                }
            }
        }

        foreach (var extra in c.Model.Openings.Where(m => !used.Contains(m)))
        {
            var wall = NearestWall(c.Floor, extra.Center);
            if (wall is not null)
            {
                Count(wall, extra.Kind != "window", inPlan: false, inModel: true);
            }

            if (Allow("opening_extra"))
            {
                var width = extra.Width is { } w ? ", " + Inch.Text(w) : string.Empty;
                findings.Warning("opening_extra", name, $"{Capital(Noun(extra.Kind))} {extra.Id} (\"{extra.TypeName}\"{width}) at {c.At(extra.Center)}{(wall is null ? string.Empty : " in wall " + wall.Id)} is not in the plan: delete it or move it to a planned opening.");
            }
        }

        foreach (var (wall, (doors, windows, modelDoors, modelWindows)) in planned)
        {
            if (doors != modelDoors || windows != modelWindows)
            {
                byWall.Add(new JsonObject
                {
                    ["wall"] = wall.Id,
                    ["planned"] = Openings(doors, windows),
                    ["model"] = Openings(modelDoors, modelWindows),
                });
            }
        }

        if (swingsUnread > 0)
        {
            findings.Hint("door_swing_unknown", name, c.Model.HasPlanView
                ? $"The swing of {swingsUnread} door(s) could not be read (their family draws no swing arc in the floor plan); check the swings in the plan view."
                : $"The swing of {swingsUnread} door(s) was not checked: level {c.Model.LevelName} has no floor plan view (create_views floor_plan).");
        }
    }

    private static PlanWall? NearestWall(PlanFloor floor, Pt p) =>
        floor.Walls
            .Where(w => w.Length > 1e-6 && Math.Abs(w.Side(p)) <= (w.Thickness / 2) + 6 && w.Along(p) >= -6 && w.Along(p) <= w.Length + 6)
            .OrderBy(w => Math.Abs(w.Side(p)))
            .FirstOrDefault();

    private static string Openings(int doors, int windows) =>
        string.Create(CultureInfo.InvariantCulture, $"{doors} door{(doors == 1 ? string.Empty : "s")}, {windows} window{(windows == 1 ? string.Empty : "s")}");

    private static string KindText(PlanOpening o) => o.Kind switch
    {
        "opening" => "opening",
        "sliding" => "sliding door",
        "double" => "double door",
        "ventilator" => "ventilator",
        "french" => "French window",
        _ => o.IsDoor ? "door" : "window",
    };

    private static string Noun(string kind) => kind switch
    {
        "door" => "door",
        "window" => "window",
        _ => "wall opening",
    };

    private static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    // -----------------------------------------------------------------------------------------------------------
    // Stair
    // -----------------------------------------------------------------------------------------------------------

    private static void CheckStair(Context c, FindingList findings)
    {
        var name = c.Name;
        var level = c.Model.LevelName;
        if (c.Model.FloorHeight is { } height && Math.Abs(height - c.Plan.FloorHeight) > 0.25)
        {
            findings.Warning("level_height", name, $"Floor to floor from {level} to {c.Model.NextLevelName} is {Inch.Text(height)}; the plan says {Inch.Text(c.Plan.FloorHeight)}: move level {c.Model.NextLevelName} (set_parameters Elevation) or run setup_project with that floor_height.");
        }

        var stair = c.Floor.Stair;
        if (stair is null)
        {
            foreach (var extra in c.Model.Stairs.Take(3))
            {
                findings.Hint("stair_extra", name, $"Stair {extra.Id} starts on {level}, but the plan gives no stair starting on {name}.");
            }

            return;
        }

        var described = string.Create(CultureInfo.InvariantCulture, $"{stair.Type.Replace('_', '-')} stair, {stair.Risers} risers of {Inch.Text(stair.Riser)}, treads {Inch.Text(stair.Tread)}, flight {Inch.Text(stair.FlightWidth)}") +
            (stair.Box is { } planBox ? $", in the box x {c.X(planBox.MinX)} to {c.X(planBox.MaxX)}, y {c.Y(planBox.MinY)} to {c.Y(planBox.MaxY)}" : string.Empty);
        if (c.Model.Stairs.Count == 0)
        {
            findings.Error("stair_missing", name, $"No stair starts on level {level}: the plan has a {described}. Add it (create_elements stair).");
            return;
        }

        var model = stair.Box is { } box
            ? c.Model.Stairs.OrderBy(s => s.Box is { } b ? b.Center.DistanceTo(box.Center) : double.MaxValue).First()
            : c.Model.Stairs[0];
        if (model.Risers is { } risers && risers != stair.Risers)
        {
            findings.Error("stair_risers", name, string.Create(CultureInfo.InvariantCulture, $"Stair {model.Id} has {risers} risers; the plan has {stair.Risers} of {Inch.Text(stair.Riser)}."));
        }

        if (model.Riser is { } riser && Math.Abs(riser - stair.Riser) > 0.125)
        {
            findings.Error("stair_riser", name, $"Stair {model.Id} has risers of {Inch.Text(riser)}; the plan says {Inch.Text(stair.Riser)}.");
        }

        if (model.Tread is { } tread && Math.Abs(tread - stair.Tread) > 0.25)
        {
            findings.Warning("stair_tread", name, $"Stair {model.Id} has treads of {Inch.Text(tread)}; the plan says {Inch.Text(stair.Tread)}.");
        }

        if (c.Model.FloorHeight is { } floorHeight)
        {
            if (model.Height is { } rise && Math.Abs(rise - floorHeight) > 0.25)
            {
                findings.Error("stair_height", name, $"Stair {model.Id} rises {Inch.Text(rise)} (top level {model.TopLevel ?? "?"}), but the floor-to-floor height from {level} to {c.Model.NextLevelName} is {Inch.Text(floorHeight)}: set its top level to {c.Model.NextLevelName} with no offset (set_parameters).");
            }
            else if (model.Risers is { } n && model.Riser is { } r && Math.Abs((n * r) - floorHeight) > 0.25)
            {
                findings.Error("stair_fit", name, string.Create(CultureInfo.InvariantCulture, $"Stair {model.Id}: {n} risers x {Inch.Text(r)} = {Inch.Text(n * r)} does not equal the floor-to-floor height {Inch.Text(floorHeight)}; use {Math.Max(1, Math.Round(floorHeight / Math.Max(stair.Riser, 1)))} risers."));
            }
        }
        else
        {
            findings.Hint("stair_no_level_above", name, $"There is no storey level above {level}, so the stair's rise was not checked against the floor height.");
        }

        if (stair.Box is { } plannedBox && model.Box is { } modelBox && modelBox.Center.DistanceTo(plannedBox.Center) > 6)
        {
            findings.Warning("stair_position", name, $"Stair {model.Id} occupies x {c.X(modelBox.MinX)} to {c.X(modelBox.MaxX)}, y {c.Y(modelBox.MinY)} to {c.Y(modelBox.MaxY)}; the plan's stair box is x {c.X(plannedBox.MinX)} to {c.X(plannedBox.MaxX)}, y {c.Y(plannedBox.MinY)} to {c.Y(plannedBox.MaxY)}.");
        }

        if (c.Model.Stairs.Count > 1)
        {
            findings.Hint("stair_more", name, $"{c.Model.Stairs.Count} stairs start on {level}: {string.Join(", ", c.Model.Stairs.Select(s => s.Id))}; {model.Id} was compared with the plan.");
        }
    }

    // -----------------------------------------------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------------------------------------------

    private static string Compass(Pt v)
    {
        var u = v.Unit();
        var ns = u.Y > 0.38 ? "north" : u.Y < -0.38 ? "south" : string.Empty;
        var ew = u.X > 0.38 ? "east" : u.X < -0.38 ? "west" : string.Empty;
        var text = ns.Length > 0 && ew.Length > 0 ? ns + "-" + ew : ns + ew;
        return text.Length == 0 ? "along the wall" : text;
    }

    private static List<(double From, double To)> Merge(IEnumerable<(double From, double To)> intervals)
    {
        var merged = new List<(double From, double To)>();
        foreach (var (from, to) in intervals.Where(i => i.To > i.From).OrderBy(i => i.From))
        {
            if (merged.Count > 0 && from <= merged[^1].To + 0.01)
            {
                merged[^1] = (merged[^1].From, Math.Max(merged[^1].To, to));
            }
            else
            {
                merged.Add((from, to));
            }
        }

        return merged;
    }

    private static List<(double From, double To)> Gaps(List<(double From, double To)> covered, double from, double to)
    {
        var gaps = new List<(double From, double To)>();
        var t = from;
        foreach (var (a, b) in covered)
        {
            if (a > t)
            {
                gaps.Add((t, Math.Min(a, to)));
            }

            t = Math.Max(t, b);
            if (t >= to)
            {
                break;
            }
        }

        if (t < to)
        {
            gaps.Add((t, to));
        }

        return [.. gaps.Where(g => g.To > g.From)];
    }

    private sealed record WallMatch(ModelWall Model, double Offset, double From, double To);

    private sealed class Context
    {
        public Context(HousePlan plan, FloorAnalysis analysis, Pt origin, ModelSnapshot model)
        {
            Plan = plan;
            Analysis = analysis;
            Origin = origin;
            Model = model;
        }

        public HousePlan Plan { get; }

        public FloorAnalysis Analysis { get; }

        public PlanFloor Floor => Analysis.Floor;

        public string Name => Floor.Name;

        public Pt Origin { get; }

        public ModelSnapshot Model { get; }

        /// <summary>A plan point as project feet-inches "(12'-6", 30'-0")".</summary>
        public string At(Pt p) => (p + Origin).Text();

        /// <summary>A plan point as tool input "12'6,30'".</summary>
        public string Input(Pt p) => (p + Origin).Input();

        public string X(double x) => Inch.Text(x + Origin.X);

        public string Y(double y) => Inch.Text(y + Origin.Y);
    }
}
