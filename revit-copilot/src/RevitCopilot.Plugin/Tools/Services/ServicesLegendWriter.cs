using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;

namespace RevitCopilot.Plugin.Tools.Services;

/// <summary>
/// place_services_legend: one schedule per fixture category of the discipline (type + count, the plan's level only),
/// placed on the plan's sheet when it is on one, plus the "DRAFT - TO BE CHECKED BY A QUALIFIED ... ENGINEER" note.
/// One undo step.
/// </summary>
internal static class ServicesLegendWriter
{
    private static readonly (BuiltInCategory Category, string Label)[] Electrical =
    [
        (BuiltInCategory.OST_LightingFixtures, "Lighting fixtures"),
        (BuiltInCategory.OST_LightingDevices, "Switches"),
        (BuiltInCategory.OST_ElectricalFixtures, "Sockets and points"),
        (BuiltInCategory.OST_ElectricalEquipment, "Distribution boards"),
        (BuiltInCategory.OST_CommunicationDevices, "Communication devices"),
        (BuiltInCategory.OST_DataDevices, "Data devices"),
        (BuiltInCategory.OST_TelephoneDevices, "Telephone devices"),
        (BuiltInCategory.OST_SecurityDevices, "Security devices"),
        (BuiltInCategory.OST_FireAlarmDevices, "Fire alarm devices"),
    ];

    private static readonly (BuiltInCategory Category, string Label)[] Plumbing =
    [
        (BuiltInCategory.OST_PlumbingFixtures, "Plumbing fixtures"),
        (BuiltInCategory.OST_PlumbingEquipment, "Plumbing equipment"),
        (BuiltInCategory.OST_PipeAccessory, "Pipe accessories"),
    ];

    /// <summary>place_services_legend.</summary>
    public static async Task<ToolResult> PlaceAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var args = new ToolArguments(arguments);
        var kind = args.GetStringOrNull("kind") ?? throw new ToolException("kind is missing: electrical or plumbing.");
        if (kind is not ("electrical" or "plumbing"))
        {
            throw new ToolException($"kind '{kind}' is unknown: electrical or plumbing.");
        }

        var at = args.Has("at") ? RevitUnits.ParsePoint(args.Node("at"), "at") : null;
        var view = args.Node("view");
        var result = await context.WriteAsync(
            $"{(kind == "electrical" ? "Electrical" : "Plumbing")} legend",
            scope => new Writer(scope.Document, kind, at).Run(view),
            cancellationToken).ConfigureAwait(false);
        context.Log(result.Message ?? string.Empty);
        return result;
    }

    private sealed class Writer
    {
        private readonly Document _document;
        private readonly string _kind;
        private readonly XYZ? _at;
        private readonly List<long> _created = [];
        private readonly List<string> _notes = [];

        public Writer(Document document, string kind, XYZ? at)
        {
            _document = document;
            _kind = kind;
            _at = at;
        }

        public ToolResult Run(System.Text.Json.Nodes.JsonNode? viewNode)
        {
            var view = ServiceViews.Resolve(_document, viewNode);
            if (view is ViewSheet sheetGiven)
            {
                view = sheetGiven.GetAllPlacedViews().Select(id => _document.GetElement(id)).OfType<ViewPlan>().FirstOrDefault(v => v.ViewType == ViewType.FloorPlan)
                    ?? sheetGiven.GetAllPlacedViews().Select(id => _document.GetElement(id)).OfType<ViewPlan>().FirstOrDefault()
                    ?? throw new ToolException($"Sheet {sheetGiven.SheetNumber} has no plan on it; pass the plan view.");
            }

            if (view is not ViewPlan plan)
            {
                throw new ToolException($"{ServiceViews.Describe(view)} is not a plan; pass the floor plan the {_kind} layout is drawn on.");
            }

            var level = plan.GenLevel;
            var categories = _kind == "electrical" ? Electrical : Plumbing;
            var counts = new List<(BuiltInCategory Category, string Label, List<(string Type, int Count)> Types)>();
            foreach (var (category, label) in categories)
            {
                var types = Fixtures(plan, level, category)
                    .GroupBy(i => FamilySizes.FullName(i.Symbol))
                    .Select(g => (g.Key, g.Count()))
                    .OrderBy(t => t.Key, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (types.Count == 0)
                {
                    continue;
                }

                if (!ViewSchedule.IsValidCategoryForSchedule(new ElementId(category)))
                {
                    _notes.Add($"{label} cannot be scheduled in Revit; they are not in the legend ({types.Sum(t => t.Item2)} placed).");
                    continue;
                }

                counts.Add((category, label, types));
            }

            var where = level is null ? $"view {plan.Name}" : $"level {level.Name}";
            if (counts.Count == 0)
            {
                throw new ToolException($"No {_kind} fixtures are placed on {where} ({string.Join(", ", categories.Select(c => c.Label.ToLowerInvariant()))}). Place them first (load_family, then create_elements), then call place_services_legend.");
            }

            var title = _kind == "electrical" ? "ELECTRICAL" : "PLUMBING";
            var sheet = ServiceViews.SheetOf(_document, plan);
            var schedules = new JsonArray();
            var made = new List<ViewSchedule>();
            foreach (var (category, label, types) in counts)
            {
                var schedule = CreateSchedule(category, $"{title} LEGEND - {(level?.Name ?? plan.Name).ToUpperInvariant()} - {label.ToUpperInvariant()}", level);
                made.Add(schedule);
                schedules.Add(new JsonObject
                {
                    ["schedule"] = schedule.Name,
                    ["id"] = RevitIds.Text(schedule.Id),
                    ["category"] = label,
                    ["types"] = new JsonArray([.. types.Select(t => (JsonNode)new JsonObject { ["type"] = t.Type, ["count"] = t.Count })]),
                    ["total"] = types.Sum(t => t.Count),
                });
            }

            var note = $"DRAFT - TO BE CHECKED BY A QUALIFIED {title} ENGINEER";
            var data = new JsonObject
            {
                ["kind"] = _kind,
                ["view"] = ServiceViews.Describe(plan),
                ["level"] = level?.Name,
                ["schedules"] = schedules,
                ["note"] = note,
            };
            string placed;
            if (sheet is not null)
            {
                var noteAt = PlaceOnSheet(sheet, plan, made);
                var text = TextNote.Create(_document, sheet.Id, noteAt, note, TextType());
                _created.Add(text.Id.Value);
                data["sheet"] = $"{sheet.SheetNumber} - {sheet.Name}";
                data["noteId"] = RevitIds.Text(text.Id);
                placed = $"placed on sheet {sheet.SheetNumber} with the note";
            }
            else
            {
                var position = _at ?? new XYZ(0, -5, level?.ProjectElevation ?? 0);
                var text = TextNote.Create(_document, plan.Id, new XYZ(position.X, position.Y, level?.ProjectElevation ?? 0), note, TextType());
                _created.Add(text.Id.Value);
                data["noteId"] = RevitIds.Text(text.Id);
                placed = $"not on a sheet (plan {plan.Name} is on none: put the schedules on its sheet with create_sheets); the note is in the plan at {RevitUnits.PointInput(position)}";
            }

            var total = counts.Sum(c => c.Types.Sum(t => t.Count));
            var message = string.Create(
                CultureInfo.InvariantCulture,
                $"{(_kind == "electrical" ? "Electrical" : "Plumbing")} legend for {where}: {made.Count} schedule{(made.Count == 1 ? string.Empty : "s")} ({total} fixtures, {counts.Sum(c => c.Types.Count)} types), {placed}.");
            return ToolResult.Ok(message, data) with { CreatedIds = [.. _created], Warnings = [.. _notes] };
        }

        private IEnumerable<FamilyInstance> Fixtures(ViewPlan plan, Level? level, BuiltInCategory category)
        {
            if (level is null)
            {
                return new FilteredElementCollector(_document, plan.Id).OfCategory(category).WhereElementIsNotElementType().OfType<FamilyInstance>();
            }

            return new FilteredElementCollector(_document).OfCategory(category).WhereElementIsNotElementType().OfType<FamilyInstance>()
                .Where(i => i.LevelId == level.Id || (i.LevelId == ElementId.InvalidElementId && i.Host is Element host && host.LevelId == level.Id));
        }

        private ViewSchedule CreateSchedule(BuiltInCategory category, string name, Level? level)
        {
            var schedule = ViewSchedule.CreateSchedule(_document, new ElementId(category));
            _created.Add(schedule.Id.Value);
            Rename(schedule, name);
            var definition = schedule.Definition;
            var fields = definition.GetSchedulableFields();
            var typeField = fields.FirstOrDefault(f => f.ParameterId == new ElementId(BuiltInParameter.ELEM_FAMILY_AND_TYPE_PARAM))
                ?? fields.FirstOrDefault(f => f.ParameterId == new ElementId(BuiltInParameter.ELEM_TYPE_PARAM));
            if (typeField is null)
            {
                _notes.Add($"{schedule.Name}: the Family and Type field is not available; the schedule lists counts only.");
            }
            else
            {
                var added = definition.AddField(typeField);
                added.ColumnHeading = "DESCRIPTION";
                definition.AddSortGroupField(new ScheduleSortGroupField(added.FieldId));
            }

            var count = definition.AddField(ScheduleFieldType.Count);
            count.ColumnHeading = "QTY";
            definition.IsItemized = false;
            definition.ShowGrandTotal = true;
            definition.ShowGrandTotalCount = true;
            if (level is not null)
            {
                var levelField = fields.FirstOrDefault(f => f.ParameterId == new ElementId(BuiltInParameter.SCHEDULE_LEVEL_PARAM))
                    ?? fields.FirstOrDefault(f => f.ParameterId == new ElementId(BuiltInParameter.FAMILY_LEVEL_PARAM))
                    ?? fields.FirstOrDefault(f => string.Equals(f.GetName(_document), "Level", StringComparison.OrdinalIgnoreCase));
                if (levelField is null)
                {
                    _notes.Add($"{schedule.Name}: no Level field, so it counts the fixtures of every level.");
                }
                else
                {
                    var field = definition.AddField(levelField);
                    field.IsHidden = true;
                    definition.AddFilter(new ScheduleFilter(field.FieldId, ScheduleFilterType.Equal, level.Id));
                }
            }

            return schedule;
        }

        /// <summary>Places the schedules on the sheet (stacked) and returns where the note goes (below them).</summary>
        private XYZ PlaceOnSheet(ViewSheet sheet, ViewPlan plan, List<ViewSchedule> schedules)
        {
            var (minX, minY, maxX, maxY) = SheetBox(sheet);
            var viewport = new FilteredElementCollector(_document, sheet.Id).OfClass(typeof(Viewport)).Cast<Viewport>().FirstOrDefault(v => v.ViewId == plan.Id);
            double x;
            double y;
            if (_at is not null)
            {
                // Measured from the sheet's lower-left corner (the title block's), as the schema says.
                x = minX + _at.X;
                y = minY + _at.Y;
            }
            else
            {
                // Right of the plan when there is room (3 1/2" wide schedules), else the top-right of the sheet.
                var outline = viewport?.GetBoxOutline();
                x = outline is not null && outline.MaximumPoint.X + (4.0 / 12) < maxX - (0.5 / 12)
                    ? outline.MaximumPoint.X + (0.5 / 12)
                    : maxX - (6.0 / 12);
                y = maxY - (1.0 / 12);
            }

            foreach (var schedule in schedules)
            {
                var instance = ScheduleSheetInstance.Create(_document, sheet.Id, schedule.Id, new XYZ(x, y, 0));
                _created.Add(instance.Id.Value);
                _document.Regenerate();
                var box = instance.get_BoundingBox(sheet);
                var height = box is null ? (0.25 / 12) * (3 + schedule.Definition.GetFieldCount()) : box.Max.Y - box.Min.Y;
                y -= height + (0.25 / 12);
                if (y < minY + (1.0 / 12))
                {
                    _notes.Add($"The legend runs below the sheet's border; move the schedules (they are at x {RevitUnits.FeetInchText(x)}).");
                }
            }

            return new XYZ(x, y - (0.125 / 12), 0);
        }

        private (double MinX, double MinY, double MaxX, double MaxY) SheetBox(ViewSheet sheet)
        {
            var titleBlock = new FilteredElementCollector(_document, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsNotElementType().FirstElement();
            if (titleBlock?.get_BoundingBox(sheet) is { } box)
            {
                return (box.Min.X, box.Min.Y, box.Max.X, box.Max.Y);
            }

            var outline = sheet.Outline;
            return (outline.Min.U, outline.Min.V, outline.Max.U, outline.Max.V);
        }

        private ElementId TextType()
        {
            var id = _document.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
            if (id is null || id == ElementId.InvalidElementId)
            {
                id = new FilteredElementCollector(_document).OfClass(typeof(TextNoteType)).FirstElementId();
            }

            return id is null || id == ElementId.InvalidElementId
                ? throw new ToolException("The model has no text type for the note; create one (create_types) and try again.")
                : id;
        }

        private void Rename(Element element, string name)
        {
            var taken = new FilteredElementCollector(_document).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>()
                .Select(v => v.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var candidate = name;
            for (var i = 2; taken.Contains(candidate) && i < 100; i++)
            {
                candidate = string.Create(CultureInfo.InvariantCulture, $"{name} ({i})");
            }

            try
            {
                element.Name = candidate;
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                _notes.Add($"Schedule {element.Name} could not be named '{candidate}': {ex.Message}");
            }
        }
    }
}
