using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using RevitCopilot.Core;
using RevitCopilot.Core.Drafting;
using RevitCopilot.Core.Learning;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;
using RevitCopilot.Plugin.Tools.Services;

namespace RevitCopilot.Plugin.Tools.Accuracy;

/// <summary>
/// learn_style_from_model: reads the habits of the user's own model (units, wall types and thicknesses, door and window
/// sizes, stairs, level names and heights, floor and roof types, room names and numbers, text and dimension types, view
/// scales and templates, title blocks and sheet numbers) and merges them into style.md. It never changes the model.
/// </summary>
internal static class StyleFromModel
{
    /// <summary>Most lines per section.</summary>
    private const int MaxLines = 10;

    /// <summary>Most elements of one kind read.</summary>
    private const int MaxElements = 20000;

    /// <summary>learn_style_from_model.</summary>
    public static async Task<ToolResult> LearnAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var profile = await context.ReadAsync(Read, cancellationToken).ConfigureAwait(false);
        var store = RevitApp.Current?.Backend?.Knowledge ?? new KnowledgeStore(AppPaths.Knowledge);
        KnowledgeWrite write;
        try
        {
            write = store.MergeStyle(profile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            context.Warn("style.md could not be written.", ex);
            return ToolResult.Fail("style.md could not be written: " + ex.Message);
        }

        var style = new JsonObject();
        foreach (var (title, lines) in profile.Sections.Where(s => s.Lines.Count > 0))
        {
            style[title] = new JsonArray([.. lines.Select(l => (JsonNode)l)]);
        }

        context.Log(write.Message);
        return ToolResult.Ok(write.Message, new JsonObject
        {
            ["file"] = write.File,
            ["model"] = profile.Source,
            ["updated"] = new JsonArray([.. write.Replaced.Select(r => (JsonNode)r)]),
            ["style"] = style,
        });
    }

    /// <summary>Reads the style of <paramref name="document"/>. API context.</summary>
    private static StyleProfile Read(Document document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.IsFamilyDocument)
        {
            throw new ToolException("The active document is a family; learn_style_from_model reads a project.");
        }

        var reader = new Reader(document);
        return new StyleProfile
        {
            Source = DrawingDirectory.Title(document),
            Sections =
            [
                (StyleProfile.UnitsSection, reader.Units()),
                (StyleProfile.WallsSection, reader.Walls()),
                (StyleProfile.OpeningsSection, reader.Openings()),
                ("Levels", reader.Levels()),
                ("Floors and roofs", reader.FloorsAndRoofs()),
                ("Rooms", reader.Rooms()),
                (StyleProfile.TextSection, reader.Text()),
                (StyleProfile.DimensionsSection, reader.Dimensions()),
                ("Views and sheets", reader.ViewsAndSheets()),
            ],
        };
    }

    private static string Ft(double feet) => RevitUnits.FeetInchText(feet);

    private static string Inches(double feet)
    {
        var inches = feet * 12;
        return inches < 12 ? FeetInches.FormatForInput(inches) : Ft(feet);
    }

    /// <summary>A text height to 1/64" with millimetres (Revit's standard 3/32" text would round to 1/8" at 1/16").</summary>
    private static string TextSize(double feet) =>
        string.Create(CultureInfo.InvariantCulture, $"{FeetInches.FormatForInput(feet * 12, 64)} ({feet * 304.8:0.#} mm)");

    private sealed class Reader
    {
        private readonly Document _document;

        public Reader(Document document)
        {
            _document = document;
        }

        public IReadOnlyList<string> Units()
        {
            var lines = new List<string>();
            try
            {
                var units = _document.GetUnits();
                var length = units.GetFormatOptions(SpecTypeId.Length);
                var unit = length.GetUnitTypeId();
                var accuracy = length.Accuracy;
                var feetInches = unit.NameEquals(UnitTypeId.FeetFractionalInches);
                var rounding = feetInches || unit.NameEquals(UnitTypeId.FractionalInches)
                    ? $"rounded to {FeetInches.FormatForInput(feetInches ? accuracy * 12 : accuracy, 64)}"
                    : string.Create(CultureInfo.InvariantCulture, $"rounded to {accuracy:0.######}");
                lines.Add($"Lengths in {LabelUtils.GetLabelForUnit(unit)}, {rounding}.");
                var area = units.GetFormatOptions(SpecTypeId.Area);
                lines.Add($"Areas in {LabelUtils.GetLabelForUnit(area.GetUnitTypeId())}.");
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // Units that cannot be read are left out.
            }

            return lines;
        }

        public IReadOnlyList<string> Walls()
        {
            var walls = Instances<Wall>(BuiltInCategory.OST_Walls).Where(w => w.WallType is { Kind: WallKind.Basic }).ToList();
            var lines = walls
                .GroupBy(w => w.GetTypeId().Value)
                .OrderByDescending(g => g.Count())
                .Take(MaxLines - 1)
                .Select(g =>
                {
                    var type = g.First().WallType;
                    var function = Safe(() => type.Function.ToString().ToLowerInvariant(), "?");
                    return string.Create(CultureInfo.InvariantCulture, $"Wall type \"{type.Name}\": {Inches(type.Width)} thick ({function}), {g.Count()} wall{(g.Count() == 1 ? string.Empty : "s")}.");
                })
                .ToList();
            var locationLines = walls
                .Select(w => w.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM)?.AsValueString())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .GroupBy(t => t!)
                .OrderByDescending(g => g.Count())
                .FirstOrDefault();
            if (locationLines is not null)
            {
                lines.Add($"Walls are mostly drawn by their location line \"{locationLines.Key}\".");
            }

            return lines;
        }

        public IReadOnlyList<string> Openings()
        {
            var lines = new List<string>();
            foreach (var (category, noun) in new[] { (BuiltInCategory.OST_Doors, "Door"), (BuiltInCategory.OST_Windows, "Window") })
            {
                var instances = Instances<FamilyInstance>(category).ToList();
                foreach (var group in instances.GroupBy(i => i.GetTypeId().Value).OrderByDescending(g => g.Count()).Take(noun == "Door" ? 5 : 5))
                {
                    var first = group.First();
                    var (width, height) = FamilySizes.Of(first);
                    var size = width is { } w && height is { } h ? $"{Ft(w)} x {Ft(h)}" : "size unknown";
                    var sills = group
                        .Select(i => i.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM))
                        .Where(p => p is { StorageType: StorageType.Double, HasValue: true })
                        .Select(p => Math.Round(p!.AsDouble() * 12 * 2) / 2)
                        .GroupBy(s => s)
                        .OrderByDescending(g => g.Count())
                        .FirstOrDefault();
                    var sill = noun == "Window" && sills is not null ? $", sill {Ft(sills.Key / 12)}" : string.Empty;
                    lines.Add(string.Create(CultureInfo.InvariantCulture, $"{noun} \"{FamilySizes.FullName(first.Symbol)}\": {size}{sill}, {group.Count()} placed."));
                }
            }

            foreach (var stair in Instances<Stairs>(BuiltInCategory.OST_Stairs).Take(2))
            {
                var text = Safe(
                    () => string.Create(CultureInfo.InvariantCulture, $"Stair \"{_document.GetElement(stair.GetTypeId())?.Name}\": {stair.ActualRisersNumber} risers of {Inches(stair.ActualRiserHeight)}, treads {Inches(stair.ActualTreadDepth)}."),
                    string.Empty);
                if (text.Length > 0)
                {
                    lines.Add(text);
                }
            }

            return lines;
        }

        public IReadOnlyList<string> Levels()
        {
            var levels = Collect<Level>().OrderBy(l => l.Elevation).ToList();
            if (levels.Count == 0)
            {
                return [];
            }

            var lines = new List<string>
            {
                "Levels: " + string.Join(", ", levels.Take(12).Select(l => $"{l.Name} {(l.Elevation >= 0 ? "+" : string.Empty)}{Ft(l.Elevation)}")) + ".",
            };
            var stories = levels.Where(ModelSnapshotReader.IsStory).ToList();
            var heights = stories.Zip(stories.Skip(1), (a, b) => b.Elevation - a.Elevation).Where(h => h > 1e-6).ToList();
            if (heights.Count > 0)
            {
                var common = heights.GroupBy(h => Math.Round(h * 96) / 96).OrderByDescending(g => g.Count()).First().Key;
                lines.Add($"Floor-to-floor height {Ft(common)}" + (heights.Any(h => Math.Abs(h - common) > 1.0 / 96) ? " (some storeys differ)." : "."));
            }

            if (levels.FirstOrDefault(l => Math.Abs(l.Elevation) < 1e-6) is { } zero && stories.FirstOrDefault() is { } ground && ground.Elevation > 1e-6)
            {
                lines.Add($"Plinth: {ground.Name} is {Ft(ground.Elevation)} above {zero.Name}.");
            }

            return lines;
        }

        public IReadOnlyList<string> FloorsAndRoofs()
        {
            var lines = new List<string>();
            foreach (var (category, noun) in new[] { (BuiltInCategory.OST_Floors, "Floor"), (BuiltInCategory.OST_Roofs, "Roof") })
            {
                foreach (var group in Instances<HostObject>(category).GroupBy(e => e.GetTypeId().Value).OrderByDescending(g => g.Count()).Take(4))
                {
                    if (_document.GetElement(new ElementId(group.Key)) is not HostObjAttributes type)
                    {
                        continue;
                    }

                    var thickness = Safe(() => type.GetCompoundStructure()?.GetWidth(), null);
                    lines.Add(string.Create(CultureInfo.InvariantCulture, $"{noun} type \"{type.Name}\"{(thickness is { } t ? ", " + Inches(t) + " thick" : string.Empty)}, used {group.Count()} time{(group.Count() == 1 ? string.Empty : "s")}."));
                }
            }

            return lines;
        }

        public IReadOnlyList<string> Rooms()
        {
            var rooms = Instances<Room>(BuiltInCategory.OST_Rooms).Where(r => r.Area > 1e-6).ToList();
            if (rooms.Count == 0)
            {
                return [];
            }

            var names = rooms
                .Select(r => r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString()?.Trim() ?? string.Empty)
                .Where(n => n.Length > 0)
                .ToList();
            var lines = new List<string>();
            if (names.Count > 0)
            {
                var common = names.GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(g => g.Count())
                    .Take(14)
                    .Select(g => g.Count() > 1 ? $"{g.First()} ({g.Count()})" : g.First());
                lines.Add("Room names: " + string.Join(", ", common) + ".");
                var upper = names.Count(n => n == n.ToUpperInvariant());
                lines.Add(upper * 2 >= names.Count ? "Room names are written in CAPITALS." : "Room names are written in Title Case.");
            }

            var numbers = rooms.Select(r => r.Number?.Trim() ?? string.Empty).Where(n => n.Length > 0).Distinct().OrderBy(n => n, StringComparer.Ordinal).Take(8).ToList();
            if (numbers.Count > 0)
            {
                lines.Add("Room numbers like " + string.Join(", ", numbers) + ".");
            }

            return lines;
        }

        public IReadOnlyList<string> Text()
        {
            var lines = new List<string>();
            foreach (var group in Instances<TextNote>(BuiltInCategory.OST_TextNotes).GroupBy(t => t.GetTypeId().Value).OrderByDescending(g => g.Count()).Take(5))
            {
                if (_document.GetElement(new ElementId(group.Key)) is not ElementType type)
                {
                    continue;
                }

                var size = type.get_Parameter(BuiltInParameter.TEXT_SIZE) is { StorageType: StorageType.Double, HasValue: true } s ? TextSize(s.AsDouble()) : "?";
                var font = type.get_Parameter(BuiltInParameter.TEXT_FONT)?.AsString() ?? "?";
                lines.Add(string.Create(CultureInfo.InvariantCulture, $"Text type \"{type.Name}\": {size} {font}, used {group.Count()} time{(group.Count() == 1 ? string.Empty : "s")}."));
            }

            return lines;
        }

        public IReadOnlyList<string> Dimensions()
        {
            var lines = new List<string>();
            var dimensions = Instances<Dimension>(BuiltInCategory.OST_Dimensions).ToList();
            foreach (var group in dimensions.GroupBy(d => d.GetTypeId().Value).OrderByDescending(g => g.Count()).Take(4))
            {
                if (_document.GetElement(new ElementId(group.Key)) is not ElementType type)
                {
                    continue;
                }

                var size = type.get_Parameter(BuiltInParameter.TEXT_SIZE) is { StorageType: StorageType.Double, HasValue: true } s ? TextSize(s.AsDouble()) : "?";
                lines.Add(string.Create(CultureInfo.InvariantCulture, $"Dimension type \"{type.Name}\": text {size}, used {group.Count()} time{(group.Count() == 1 ? string.Empty : "s")}."));
            }

            return lines;
        }

        public IReadOnlyList<string> ViewsAndSheets()
        {
            var lines = new List<string>();
            var views = Collect<View>().Where(v => !v.IsTemplate).ToList();
            foreach (var (viewType, label) in new[] { (ViewType.FloorPlan, "Floor plans"), (ViewType.Elevation, "Elevations"), (ViewType.Section, "Sections") })
            {
                var scales = views.Where(v => v.ViewType == viewType).Select(v => Safe(() => v.Scale, 0)).Where(s => s > 0).ToList();
                if (scales.Count > 0)
                {
                    var scale = scales.GroupBy(s => s).OrderByDescending(g => g.Count()).First().Key;
                    lines.Add($"{label} at {ScaleText(scale)}.");
                }
            }

            var templates = views
                .Where(v => v.ViewTemplateId != ElementId.InvalidElementId)
                .GroupBy(v => v.ViewTemplateId.Value)
                .OrderByDescending(g => g.Count())
                .Take(4)
                .Select(g => $"\"{_document.GetElement(new ElementId(g.Key))?.Name ?? "?"}\" ({g.Count()} views)")
                .ToList();
            if (templates.Count > 0)
            {
                lines.Add("View templates: " + string.Join(", ", templates) + ".");
            }

            var titleBlocks = Instances<FamilyInstance>(BuiltInCategory.OST_TitleBlocks)
                .GroupBy(t => t.GetTypeId().Value)
                .OrderByDescending(g => g.Count())
                .Take(2)
                .Select(g => $"\"{FamilySizes.FullName(g.First().Symbol)}\" ({g.Count()} sheets)")
                .ToList();
            if (titleBlocks.Count > 0)
            {
                lines.Add("Title block: " + string.Join(", ", titleBlocks) + ".");
            }

            var sheets = views.OfType<ViewSheet>().Where(s => !s.IsPlaceholder).OrderBy(s => s.SheetNumber, StringComparer.Ordinal).Take(6).ToList();
            if (sheets.Count > 0)
            {
                lines.Add("Sheets numbered like " + string.Join(", ", sheets.Select(s => $"{s.SheetNumber} {s.Name}")) + ".");
            }

            return lines;
        }

        private static string ScaleText(int scale) => scale switch
        {
            12 => "1\" = 1'-0\"",
            16 => "3/4\" = 1'-0\"",
            24 => "1/2\" = 1'-0\"",
            32 => "3/8\" = 1'-0\"",
            48 => "1/4\" = 1'-0\"",
            64 => "3/16\" = 1'-0\"",
            96 => "1/8\" = 1'-0\"",
            128 => "3/32\" = 1'-0\"",
            192 => "1/16\" = 1'-0\"",
            _ => string.Create(CultureInfo.InvariantCulture, $"1:{scale}"),
        };

        private IEnumerable<T> Instances<T>(BuiltInCategory category)
            where T : Element =>
            new FilteredElementCollector(_document).OfCategory(category).WhereElementIsNotElementType().OfType<T>().Take(MaxElements);

        private IEnumerable<T> Collect<T>()
            where T : Element =>
            new FilteredElementCollector(_document).OfClass(typeof(T)).Cast<T>();

        private static T Safe<T>(Func<T> read, T fallback)
        {
            try
            {
                return read();
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                return fallback;
            }
        }
    }
}
