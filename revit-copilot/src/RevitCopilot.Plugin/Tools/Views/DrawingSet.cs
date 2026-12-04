using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;

namespace RevitCopilot.Plugin.Tools.Views;

/// <summary>One drawing of the house drawing set (plan_drawing_set / create_drawing_set).</summary>
internal sealed class PlannedDrawing
{
    /// <summary>Key the AI passes in include ("plan_ground_floor", "elevation_front" ...).</summary>
    public required string Key { get; init; }

    /// <summary>Drawing title in capitals ("GROUND FLOOR PLAN").</summary>
    public required string Title { get; init; }

    /// <summary>The create_views kind.</summary>
    public required string Kind { get; init; }

    /// <summary>Scale ratio (48 = 1/4" = 1'-0").</summary>
    public int Scale { get; set; }

    /// <summary>Level of plans, layouts and the stair plan.</summary>
    public Level? Level { get; init; }

    /// <summary>walls / doors / windows / furniture for layouts.</summary>
    public string? Layout { get; init; }

    /// <summary>north / south / east / west for elevations.</summary>
    public string? Direction { get; init; }

    /// <summary>Section line or callout rectangle corners.</summary>
    public XYZ? A { get; init; }

    /// <summary>Section line or callout rectangle corners.</summary>
    public XYZ? B { get; init; }

    /// <summary>Schedule category word.</summary>
    public string? Category { get; init; }

    /// <summary>Schedule fields (null = defaults).</summary>
    public IReadOnlyList<string>? Fields { get; init; }

    /// <summary>Sheet number ("A-101").</summary>
    public required string SheetNumber { get; init; }

    /// <summary>Sheet name.</summary>
    public required string SheetName { get; init; }

    /// <summary>A suitable view that already exists, or null.</summary>
    public View? Existing { get; set; }

    /// <summary>Why it cannot be made (no stair ...), or null.</summary>
    public string? Skip { get; init; }

    /// <summary>One-line note (assumption) for the AI, or null.</summary>
    public string? Note { get; init; }
}

/// <summary>The planned set plus the facts it was planned from.</summary>
internal sealed record DrawingSetPlan(List<PlannedDrawing> Drawings, List<string> Assumptions, string? Paper, int PlanScale);

/// <summary>
/// The architect's drawing set of a house, planned from the model (levels with walls, rooms, stairs, existing views and
/// sheets) and created as views + sheets in one undo step. Sheet numbers: A-001 site, A-101.. plans and layouts, A-201..
/// elevations, A-301 section, A-401 stair, A-501 schedules. API context only.
/// </summary>
internal static class DrawingSet
{
    private static readonly int[] PlanScales = [48, 64, 96, 128, 192];
    private static readonly int[] SiteScales = [96, 192, 384];

    /// <summary>Plans the set.</summary>
    /// <param name="doc">The model.</param>
    /// <param name="paper">A3 / A2 / A1 / A0 / ARCH_D ... (null = whatever the title block is).</param>
    /// <param name="scale">Plan scale ratio (null = 1/4" = 1'-0", or the largest that fits <paramref name="paper"/>).</param>
    /// <param name="front">The side the front elevation shows (north / south / east / west; null = south).</param>
    public static DrawingSetPlan Plan(Document doc, string? paper, int? scale, string? front)
    {
        var assumptions = new List<string>();
        var levels = ViewLookup.Levels(doc);
        if (levels.Count == 0)
        {
            throw new ToolException("The model has no levels yet: set up the project (setup_project) and draw the ground floor first.");
        }

        var ground = ViewLookup.GroundLevel(doc)!;
        var wallLevels = new FilteredElementCollector(doc).OfClass(typeof(Wall)).WhereElementIsNotElementType().Select(w => w.LevelId).ToHashSet();
        var roomLevels = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().Select(r => r.LevelId).ToHashSet();
        var floors = levels.Where(l => wallLevels.Contains(l.Id) || roomLevels.Contains(l.Id)).ToList();
        if (floors.Count == 0)
        {
            floors = [ground];
            assumptions.Add("No walls or rooms yet: only the ground floor is planned.");
        }

        var box = ViewLookup.BuildingBox(doc);
        var inches = ViewLookup.PaperInches(paper);
        if (paper is not null && inches is null)
        {
            assumptions.Add($"Paper '{paper}' is not known (A4, A3, A2, A1, A0, ARCH_B/C/D/E/E1, ANSI_B/C/D); scales chosen for the title block as it is.");
        }

        var planScale = scale ?? FitScale(box, inches, PlanScales, 10.0, 48);
        var siteScale = FitScale(box, inches, SiteScales, 60.0, ViewFactory.DefaultSiteScale);
        var drawings = new List<PlannedDrawing>();

        // Site plan.
        drawings.Add(new PlannedDrawing
        {
            Key = "site_plan",
            Title = "SITE PLAN",
            Kind = "site_plan",
            Level = ground,
            Scale = siteScale,
            SheetNumber = "A-001",
            SheetName = "SITE PLAN",
        });

        // Floor plans, then the layouts of each floor.
        var number = 101;
        foreach (var level in floors)
        {
            var floor = ViewLookup.FloorName(doc, level);
            drawings.Add(new PlannedDrawing
            {
                Key = "plan_" + Slug(floor),
                Title = floor + " PLAN",
                Kind = "floor_plan",
                Level = level,
                Scale = planScale,
                SheetNumber = Number(number++),
                SheetName = floor + " PLAN",
            });
        }

        foreach (var level in floors)
        {
            var floor = ViewLookup.FloorName(doc, level);
            foreach (var (layout, word) in new[] { ("walls", "WALL"), ("doors", "DOOR"), ("windows", "WINDOW"), ("furniture", "FURNITURE") })
            {
                drawings.Add(new PlannedDrawing
                {
                    Key = $"layout_{layout}_{Slug(floor)}",
                    Title = $"{floor} - {word} LAYOUT",
                    Kind = "layout",
                    Layout = layout,
                    Level = level,
                    Scale = planScale,
                    SheetNumber = Number(number++),
                    SheetName = $"{floor} {word} LAYOUT",
                });
            }
        }

        // Elevations: the front on its own sheet, the sides and rear together.
        var frontSide = (front ?? "south").Trim().ToLowerInvariant();
        if (frontSide is not ("north" or "south" or "east" or "west"))
        {
            throw new ToolException("front must be north, south, east or west (the side of the building facing the road).");
        }

        if (front is null)
        {
            assumptions.Add("Front elevation assumed to face south (pass front: north/south/east/west = the side facing the road).");
        }

        var (rear, left, right) = Around(frontSide);
        foreach (var (key, title, side, sheet, sheetName) in new[]
        {
            ("elevation_front", "FRONT ELEVATION", frontSide, "A-201", "FRONT ELEVATION"),
            ("elevation_rear", "REAR ELEVATION", rear, "A-202", "SIDE & REAR ELEVATIONS"),
            ("elevation_left", "LEFT SIDE ELEVATION", left, "A-202", "SIDE & REAR ELEVATIONS"),
            ("elevation_right", "RIGHT SIDE ELEVATION", right, "A-202", "SIDE & REAR ELEVATIONS"),
        })
        {
            drawings.Add(new PlannedDrawing
            {
                Key = key,
                Title = title,
                Kind = "elevation",
                Direction = side,
                Scale = planScale,
                SheetNumber = sheet,
                SheetName = sheetName,
                Note = $"{side} face",
            });
        }

        // Section through the stair, and the stair plan.
        var stair = FindStair(doc, ground);
        if (box is null)
        {
            drawings.Add(new PlannedDrawing { Key = "section_stair", Title = "SECTION A-A", Kind = "section", Scale = planScale, SheetNumber = "A-301", SheetName = "SECTION A-A", Skip = "nothing is modelled yet." });
        }
        else
        {
            var (a, b, note) = SectionLine(box, stair?.Box);
            drawings.Add(new PlannedDrawing
            {
                Key = "section_stair",
                Title = "SECTION A-A",
                Kind = "section",
                A = a,
                B = b,
                Scale = planScale,
                SheetNumber = "A-301",
                SheetName = "SECTION A-A",
                Note = note,
            });
        }

        if (stair is null)
        {
            drawings.Add(new PlannedDrawing { Key = "stair_plan", Title = "STAIRCASE PLAN", Kind = "callout", Scale = ViewFactory.DefaultCalloutScale, SheetNumber = "A-401", SheetName = "STAIRCASE PLAN", Skip = "no stair in the model yet (create_elements type stair)." });
        }
        else
        {
            drawings.Add(new PlannedDrawing
            {
                Key = "stair_plan",
                Title = "STAIRCASE PLAN",
                Kind = "callout",
                Level = stair.Level,
                A = new XYZ(stair.Box.Min.X - 2, stair.Box.Min.Y - 2, 0),
                B = new XYZ(stair.Box.Max.X + 2, stair.Box.Max.Y + 2, 0),
                Scale = ViewFactory.DefaultCalloutScale,
                SheetNumber = "A-401",
                SheetName = "STAIRCASE PLAN",
                Note = $"enlarged callout of the {ViewLookup.FloorName(doc, stair.Level)} plan around the stair",
            });
        }

        // Schedules and the area statement on one sheet.
        drawings.Add(new PlannedDrawing { Key = "schedule_doors", Title = "DOOR SCHEDULE", Kind = "schedule", Category = "doors", SheetNumber = "A-501", SheetName = "SCHEDULES & AREA STATEMENT" });
        drawings.Add(new PlannedDrawing { Key = "schedule_windows", Title = "WINDOW SCHEDULE", Kind = "schedule", Category = "windows", SheetNumber = "A-501", SheetName = "SCHEDULES & AREA STATEMENT" });
        drawings.Add(new PlannedDrawing
        {
            Key = "area_statement",
            Title = "AREA STATEMENT",
            Kind = "schedule",
            Category = "rooms",
            Fields = ["Level", "Number", "Name", "Area"],
            SheetNumber = "A-501",
            SheetName = "SCHEDULES & AREA STATEMENT",
            Note = roomLevels.Count == 0 ? "no rooms yet: the statement stays empty until rooms are placed" : null,
        });

        MatchExisting(doc, drawings, box);
        return new DrawingSetPlan(drawings, assumptions, paper, planScale);
    }

    /// <summary>The plan as JSON (plus a Markdown summary).</summary>
    public static JsonObject ToJson(Document doc, DrawingSetPlan plan)
    {
        var sheetsByView = ViewLookup.SheetsByView(doc);
        var sheets = ViewLookup.Sheets(doc).ToDictionary(s => s.SheetNumber, StringComparer.OrdinalIgnoreCase);
        var list = new JsonArray();
        var markdown = new StringBuilder();
        markdown.AppendLine("| Key | Drawing | Kind | Level | Scale | View | Sheet |");
        markdown.AppendLine("|---|---|---|---|---|---|---|");
        var missing = 0;
        foreach (var d in plan.Drawings)
        {
            var onSheet = d.Existing is not null && sheetsByView.TryGetValue(d.Existing.Id, out var on) && on.Count > 0 ? on[0].SheetNumber : null;
            var sheetExists = sheets.TryGetValue(d.SheetNumber, out var sheet);
            var item = new JsonObject
            {
                ["key"] = d.Key,
                ["title"] = d.Title,
                ["kind"] = d.Kind,
            };
            if (d.Level is not null)
            {
                item["level"] = d.Level.Name;
            }

            if (d.Layout is not null)
            {
                item["layout"] = d.Layout;
            }

            if (d.Direction is not null)
            {
                item["direction"] = d.Direction;
            }

            if (d.Category is not null)
            {
                item["category"] = d.Category;
            }

            if (d.Kind != "schedule")
            {
                item["scale"] = ViewText.ScaleText(d.Scale);
            }

            if (d.A is not null && d.B is not null)
            {
                item[d.Kind == "section" ? "line" : "box"] = new JsonObject
                {
                    [d.Kind == "section" ? "from" : "min"] = RevitUnits.PointInput(d.A),
                    [d.Kind == "section" ? "to" : "max"] = RevitUnits.PointInput(d.B),
                };
            }

            item["view"] = d.Existing is null
                ? new JsonObject { ["exists"] = false }
                : new JsonObject { ["exists"] = true, ["name"] = d.Existing.Name, ["id"] = RevitIds.Text(d.Existing.Id), ["onSheet"] = onSheet };
            item["sheet"] = new JsonObject
            {
                ["number"] = onSheet ?? d.SheetNumber,
                ["name"] = onSheet is not null && sheets.TryGetValue(onSheet, out var placed) ? placed.Name : sheetExists ? sheet!.Name : d.SheetName,
                ["exists"] = onSheet is not null || sheetExists,
                ["placed"] = onSheet is not null,
            };
            if (d.Skip is not null)
            {
                item["cannotMake"] = d.Skip;
            }

            if (d.Note is not null)
            {
                item["note"] = d.Note;
            }

            if (d.Existing is null && d.Skip is null)
            {
                missing++;
            }

            list.Add(item);
            var viewText = d.Skip is not null ? "cannot: " + d.Skip : d.Existing is null ? "missing" : "exists: " + d.Existing.Name;
            var sheetText = onSheet is not null ? onSheet + " (placed)" : d.SheetNumber + (sheetExists ? " (exists)" : " (new)");
            markdown.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| {d.Key} | {d.Title} | {d.Kind} | {d.Level?.Name ?? "-"} | {(d.Kind == "schedule" ? "-" : ViewText.ScaleText(d.Scale))} | {viewText} | {sheetText} |"));
        }

        return new JsonObject
        {
            ["paper"] = plan.Paper ?? "title block as loaded",
            ["planScale"] = ViewText.ScaleText(plan.PlanScale),
            ["assumptions"] = ViewText.Strings(plan.Assumptions),
            ["missingViews"] = missing,
            ["drawings"] = list,
            ["markdown"] = markdown.ToString(),
        };
    }

    /// <summary>
    /// Creates the missing views of <paramref name="include"/> (all when null) and their sheets with the views placed.
    /// Returns {created views, sheets, skipped}. One undo step (the caller's write).
    /// </summary>
    public static JsonObject Create(WriteScope scope, DrawingSetPlan plan, IReadOnlyCollection<string>? include, FamilySymbol? titleBlock, List<ElementId> created, List<ElementId> modified, List<string> notes)
    {
        var doc = scope.Document;
        var drawings = plan.Drawings;
        if (include is { Count: > 0 })
        {
            var unknown = include.Where(k => !drawings.Any(d => string.Equals(d.Key, k, StringComparison.OrdinalIgnoreCase))).ToList();
            if (unknown.Count > 0)
            {
                throw new ToolException($"Unknown drawing keys: {string.Join(", ", unknown)}. Keys: {string.Join(", ", drawings.Select(d => d.Key))} (from plan_drawing_set).");
            }

            drawings = [.. drawings.Where(d => include.Contains(d.Key, StringComparer.OrdinalIgnoreCase))];
        }

        var factory = new ViewFactory(scope);
        var skipped = new JsonArray();
        var views = new Dictionary<PlannedDrawing, View>();
        foreach (var d in drawings.Where(d => d.Existing is not null))
        {
            views[d] = d.Existing!;
        }

        // Views: plans before the stair callout (its parent is the plan of the stair's level).
        foreach (var d in drawings.Where(d => d.Existing is null).OrderBy(d => d.Kind == "callout" ? 1 : 0))
        {
            if (d.Skip is not null)
            {
                skipped.Add(new JsonObject { ["key"] = d.Key, ["reason"] = d.Skip });
                continue;
            }

            // What existed before this drawing, so a drawing that fails halfway leaves nothing behind.
            var created0 = factory.Created.Count;
            var made0 = factory.Made.Count;
            var views0 = new HashSet<ElementId>(new FilteredElementCollector(doc).OfClass(typeof(View)).ToElementIds());
            try
            {
                View view = d.Kind switch
                {
                    "site_plan" => factory.SitePlan(d.Level, d.Title, d.Scale),
                    "floor_plan" => factory.FloorPlan(d.Level!, d.Title, d.Scale),
                    "layout" => factory.Layout(d.Layout!, d.Level!, d.Title, d.Scale, tag: true),
                    "elevation" => factory.Elevations(d.Direction!, null, d.Title, d.Scale)[0],
                    "section" => factory.Section(d.A!, d.B!, null, null, d.Title, d.Scale),
                    "callout" => factory.Callout(ParentPlan(doc, plan.Drawings, views, d.Level!), d.A!, d.B!, d.Title, d.Scale),
                    "schedule" => factory.Schedule(d.Category!, d.Fields, null, null, null, d.Title),
                    _ => throw new ToolException("unknown kind " + d.Kind),
                };
                views[d] = view;
            }
            catch (Exception ex) when ((ViewLookup.IsRevitError(ex) || ex is ToolException) && doc.IsModifiable)
            {
                Discard(doc, factory, created0, made0, views0);
                skipped.Add(new JsonObject { ["key"] = d.Key, ["reason"] = ex.Message.Trim() });
            }
        }

        created.AddRange(factory.Created);
        notes.AddRange(factory.Notes);

        // Titles on sheets: existing views keep their names but print the planned title.
        foreach (var (d, view) in views)
        {
            if (SetTitleOnSheet(view, d.Title) && !created.Contains(view.Id) && !modified.Contains(view.Id))
            {
                modified.Add(view.Id);
            }
        }

        // Sheets, in plan order.
        var maker = new SheetMaker(scope);
        var sheetsJson = new JsonArray();
        var placedOn = ViewLookup.SheetsByView(doc);
        foreach (var group in drawings.GroupBy(d => d.SheetNumber))
        {
            var entries = new List<SheetEntry>();
            foreach (var d in group)
            {
                if (!views.TryGetValue(d, out var view))
                {
                    continue;
                }

                if (view is not ViewSchedule && placedOn.TryGetValue(view.Id, out var on) && on.Count > 0)
                {
                    notes.Add($"{d.Title}: '{view.Name}' is already on sheet {on[0].SheetNumber}.");
                    continue;
                }

                if (view is ViewSchedule && placedOn.TryGetValue(view.Id, out var scheduleOn) && scheduleOn.Count > 0)
                {
                    continue;
                }

                entries.Add(new SheetEntry(view, null));
            }

            if (entries.Count == 0)
            {
                continue;
            }

            var first = group.First();
            // An existing sheet with this number keeps the user's name.
            var (sheet, existed) = maker.Sheet(first.SheetNumber, first.SheetName, titleBlock, rename: false);
            if (!existed)
            {
                scope.Checkpoint();
            }

            var placed = maker.Place(sheet, entries);
            sheetsJson.Add(new JsonObject
            {
                ["number"] = sheet.SheetNumber,
                ["name"] = sheet.Name,
                ["id"] = RevitIds.Text(sheet.Id),
                ["existed"] = existed,
                ["views"] = placed,
            });
        }

        created.AddRange(maker.Created);
        modified.AddRange(maker.Modified);
        notes.AddRange(maker.Notes);
        return new JsonObject
        {
            ["createdViews"] = new JsonArray([.. factory.Made.Select(m => (JsonNode)ViewLookup.Describe(m.View))]),
            ["sheets"] = sheetsJson,
            ["skipped"] = skipped,
        };
    }

    /// <summary>
    /// Sets the view's "Title on Sheet" to <paramref name="title"/> when its name differs and the title is empty; true
    /// when it was set.
    /// </summary>
    private static bool SetTitleOnSheet(View view, string title)
    {
        if (view is ViewSchedule || string.Equals(view.Name, title, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var parameter = view.get_Parameter(BuiltInParameter.VIEW_DESCRIPTION);
            if (parameter is { IsReadOnly: false } && string.IsNullOrWhiteSpace(parameter.AsString()))
            {
                return parameter.Set(title);
            }
        }
        catch (Exception ex) when (ViewLookup.IsRevitError(ex))
        {
            // The viewport shows the view name then.
        }

        return false;
    }

    // Deletes what a failed drawing left behind (marker, half-made view or schedule, tags) and forgets it.
    private static void Discard(Document doc, ViewFactory factory, int created0, int made0, HashSet<ElementId> views0)
    {
        var leftovers = factory.Created.Skip(created0).ToList();
        leftovers.AddRange(new FilteredElementCollector(doc).OfClass(typeof(View)).ToElementIds().Where(id => !views0.Contains(id)));
        foreach (var id in leftovers.Distinct())
        {
            try
            {
                if (doc.GetElement(id) is not null)
                {
                    doc.Delete(id);
                }
            }
            catch (Exception ex) when (ViewLookup.IsRevitError(ex))
            {
                // It stays; harmless.
            }
        }

        factory.Created.RemoveRange(created0, factory.Created.Count - created0);
        factory.Made.RemoveRange(made0, factory.Made.Count - made0);
    }

    // The floor plan of the stair's level: the planned one (just made, or existing even when not included), else a
    // plain floor plan of that level (not a site or layout plan; the callout copies its cut plane), the one named like
    // the planned title or the level first, then one cut below 8'.
    private static View ParentPlan(Document doc, List<PlannedDrawing> allDrawings, Dictionary<PlannedDrawing, View> views, Level level)
    {
        var planned = allDrawings.FirstOrDefault(d => d.Kind == "floor_plan" && d.Level?.Id == level.Id);
        if (planned is not null && (views.TryGetValue(planned, out var view) ? view : planned.Existing) is { } plan)
        {
            return plan;
        }

        bool Named(View v, string? text) => text is not null && (string.Equals(v.Name, text, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(v.get_Parameter(BuiltInParameter.VIEW_DESCRIPTION)?.AsString(), text, StringComparison.OrdinalIgnoreCase));
        bool LowCut(ViewPlan v)
        {
            try
            {
                var range = v.GetViewRange();
                var offset = range.GetOffset(PlanViewPlane.CutPlane);
                return range.GetLevelId(PlanViewPlane.CutPlane) == level.Id && offset > 0 && offset < 8.0;
            }
            catch (Exception ex) when (ViewLookup.IsRevitError(ex))
            {
                return false;
            }
        }

        return new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                .Where(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel?.Id == level.Id && !v.IsCallout &&
                    !v.Name.Contains("SITE", StringComparison.OrdinalIgnoreCase) && !v.Name.Contains("LAYOUT", StringComparison.OrdinalIgnoreCase))
                .OrderBy(v => Named(v, planned?.Title) || Named(v, level.Name) ? 0 : 1)
                .ThenBy(v => LowCut(v) ? 0 : 1)
                .FirstOrDefault()
            ?? throw new ToolException($"No floor plan of {level.Name} to draw the stair callout in: include its floor plan (plan_...) too.");
    }

    private static void MatchExisting(Document doc, List<PlannedDrawing> drawings, BoundingBoxXYZ? building)
    {
        // An existing elevation (e.g. the template's "North") is reused only when the whole building lies in front of
        // it; a marker standing inside or beyond the house would show part of it, so a new one is made instead.
        bool Frames(View v)
        {
            if (building is null)
            {
                return true;
            }

            try
            {
                if (v.CropBox is not { } crop)
                {
                    return false;
                }

                var inverse = crop.Transform.Inverse;
                foreach (var x in new[] { building.Min.X, building.Max.X })
                {
                    foreach (var y in new[] { building.Min.Y, building.Max.Y })
                    {
                        foreach (var z in new[] { building.Min.Z, building.Max.Z })
                        {
                            if (inverse.OfPoint(new XYZ(x, y, z)).Z > crop.Max.Z + 0.01)
                            {
                                return false;
                            }
                        }
                    }
                }

                return true;
            }
            catch (Exception ex) when (ViewLookup.IsRevitError(ex))
            {
                return true;
            }
        }

        var views = ViewLookup.AllViews(doc).Where(v => v is not ViewSheet).ToList();
        bool Named(View v, string text) => string.Equals(v.Name, text, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(v.get_Parameter(BuiltInParameter.VIEW_DESCRIPTION)?.AsString(), text, StringComparison.OrdinalIgnoreCase);
        bool Has(View v, string text) => v.Name.Contains(text, StringComparison.OrdinalIgnoreCase);

        foreach (var d in drawings)
        {
            d.Existing = d.Kind switch
            {
                "site_plan" => views.FirstOrDefault(v => v.ViewType == ViewType.FloorPlan && (Named(v, d.Title) || Has(v, "site"))),
                "floor_plan" => views.FirstOrDefault(v => v.ViewType == ViewType.FloorPlan && !v.IsCallout && v.GenLevel?.Id == d.Level?.Id && (Named(v, d.Title) || Named(v, d.Level!.Name))),
                "layout" => views.FirstOrDefault(v => v.ViewType == ViewType.FloorPlan && (Named(v, d.Title) ||
                    (v.GenLevel?.Id == d.Level?.Id && Has(v, d.Title[(d.Title.IndexOf(" - ", StringComparison.Ordinal) + 3)..])))),
                "elevation" => views.FirstOrDefault(v => v.ViewType == ViewType.Elevation && (Named(v, d.Title) || Named(v, d.Direction!) || Named(v, d.Direction + " ELEVATION")) && Frames(v)),
                "section" => views.FirstOrDefault(v => v.ViewType == ViewType.Section && (Named(v, d.Title) || Has(v, "stair"))),
                "callout" => views.FirstOrDefault(v => v.ViewType is ViewType.FloorPlan or ViewType.Detail && Has(v, "stair")),
                "schedule" => views.OfType<ViewSchedule>().FirstOrDefault(v => Named(v, d.Title) || (d.Key != "area_statement" && ScheduleOf(v, doc) == d.Category)),
                _ => null,
            };
        }
    }

    private static string? ScheduleOf(ViewSchedule schedule, Document doc)
    {
        try
        {
            var bic = Category.GetCategory(doc, schedule.Definition.CategoryId)?.BuiltInCategory;
            return bic switch
            {
                BuiltInCategory.OST_Doors => "doors",
                BuiltInCategory.OST_Windows => "windows",
                BuiltInCategory.OST_Rooms => "rooms",
                _ => null,
            };
        }
        catch (Exception ex) when (ViewLookup.IsRevitError(ex))
        {
            return null;
        }
    }

    private sealed record StairInfo(BoundingBoxXYZ Box, Level Level);

    // The stair (lowest one, preferring the ground level), with its plan box.
    private static StairInfo? FindStair(Document doc, Level ground)
    {
        StairInfo? best = null;
        foreach (var element in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Stairs).WhereElementIsNotElementType())
        {
            if (element.get_BoundingBox(null) is not { } box || box.Max.X - box.Min.X < 1 || box.Max.Y - box.Min.Y < 1)
            {
                continue;
            }

            // ProjectElevation: the same Z as the model geometry (Elevation may be relative to the survey point).
            var level = doc.GetElement(element.LevelId) as Level
                ?? ViewLookup.Levels(doc).Where(l => l.ProjectElevation <= box.Min.Z + 0.5).OrderByDescending(l => l.ProjectElevation).FirstOrDefault()
                ?? ground;
            if (best is null || level.Id == ground.Id && best.Level.Id != ground.Id || level.ProjectElevation < best.Level.ProjectElevation)
            {
                best = new StairInfo(box, level);
            }
        }

        return best;
    }

    // A section line through the stair along its longer side (the flights), across the whole building; else through the middle.
    private static (XYZ A, XYZ B, string Note) SectionLine(BoundingBoxXYZ building, BoundingBoxXYZ? stair)
    {
        const double over = 8.0;
        if (stair is null)
        {
            var cx = (building.Min.X + building.Max.X) / 2;
            var cy = (building.Min.Y + building.Max.Y) / 2;
            return building.Max.X - building.Min.X >= building.Max.Y - building.Min.Y
                ? (new XYZ(building.Min.X - over, cy, 0), new XYZ(building.Max.X + over, cy, 0), "no stair found: cut through the middle of the building, looking north")
                : (new XYZ(cx, building.Max.Y + over, 0), new XYZ(cx, building.Min.Y - over, 0), "no stair found: cut through the middle of the building, looking east");
        }

        var sx = (stair.Min.X + stair.Max.X) / 2;
        var sy = (stair.Min.Y + stair.Max.Y) / 2;
        return stair.Max.X - stair.Min.X >= stair.Max.Y - stair.Min.Y
            ? (new XYZ(building.Min.X - over, sy, 0), new XYZ(building.Max.X + over, sy, 0), "cuts through the stair along its flights, looking north")
            : (new XYZ(sx, building.Max.Y + over, 0), new XYZ(sx, building.Min.Y - over, 0), "cuts through the stair along its flights, looking east");
    }

    // The largest scale at which the building (plus margin) fits the paper's drawing area; fallback when unknown.
    private static int FitScale(BoundingBoxXYZ? box, (double Width, double Height)? paper, int[] scales, double marginFeet, int fallback)
    {
        if (box is null || paper is not { } p)
        {
            return fallback;
        }

        var areaWidth = (p.Width * 0.84) - 1.2;
        var areaHeight = p.Height - 1.6;
        var w = (box.Max.X - box.Min.X + marginFeet) * 12;
        var h = (box.Max.Y - box.Min.Y + marginFeet) * 12;
        foreach (var ratio in scales)
        {
            if (w / ratio <= areaWidth && h / ratio <= areaHeight)
            {
                return ratio;
            }
        }

        return scales[^1];
    }

    private static (string Rear, string Left, string Right) Around(string front) => front switch
    {
        // Standing in front of the building, looking at the front face.
        "south" => ("north", "west", "east"),
        "north" => ("south", "east", "west"),
        "east" => ("west", "south", "north"),
        _ => ("east", "north", "south"),
    };

    private static string Number(int n) => string.Create(CultureInfo.InvariantCulture, $"A-{n:000}");

    private static string Slug(string text) =>
        string.Join('_', text.ToLowerInvariant().Split([' ', '-', '/', '(', ')'], StringSplitOptions.RemoveEmptyEntries));
}
