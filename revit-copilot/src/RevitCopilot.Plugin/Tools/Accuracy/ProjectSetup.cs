using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;
using RevitCopilot.Plugin.Tools.Services;

namespace RevitCopilot.Plugin.Tools.Accuracy;

/// <summary>
/// setup_project: project units, levels with their plans, brick wall types, an RCC slab type, the usual door and window
/// types and the project information, all as ONE undo step. Existing levels, views and types with the planned names are
/// reused (the template's Level 1 / Level 2 are renamed), never duplicated; every item is reported as created, reused,
/// changed or skipped with the reason.
/// </summary>
internal static class ProjectSetup
{
    private static readonly string[] DefaultStoreyNames = ["GROUND FLOOR", "FIRST FLOOR", "SECOND FLOOR", "THIRD FLOOR", "FOURTH FLOOR"];

    private static readonly char[] InvalidNameCharacters = ['\\', ':', '{', '}', '[', ']', '|', ';', '<', '>', '?', '`', '~'];

    private static readonly OpeningSpec[] DoorSpecs =
    [
        new("MD 3'6\" x 7'", "MD", 3.5, 7, null, "main door", ["Single-Flush", "Single-Panel", "Single"]),
        new("D 3' x 7'", "D", 3, 7, null, "room doors", ["Single-Flush", "Single-Panel", "Single"]),
        new("D1 2'6\" x 7'", "D1", 2.5, 7, null, "toilet doors", ["Single-Flush", "Single-Panel", "Single"]),
    ];

    private static readonly OpeningSpec[] WindowSpecs =
    [
        new("W1 4' x 4'", "W1", 4, 4, 3, "rooms", ["Casement", "Fixed"]),
        new("W2 5' x 4'", "W2", 5, 4, 3, "living / large rooms", ["Casement", "Fixed"]),
        new("KW 3' x 3'", "KW", 3, 3, 3.5, "kitchen", ["Casement", "Fixed"]),
        new("V 2' x 1'6\"", "V", 2, 1.5, 5.5, "toilet ventilator", ["Fixed", "Casement"]),
    ];

    /// <summary>setup_project.</summary>
    public static async Task<ToolResult> RunAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var options = SetupOptions.From(new ToolArguments(arguments));

        // Which door / window families are loaded, and where the content library is (API context, read only).
        var (hasDoors, hasWindows, roots) = await context.ReadAsync(
            document => (
                HasFamily(document, BuiltInCategory.OST_Doors),
                HasFamily(document, BuiltInCategory.OST_Windows),
                options.OpeningTypes ? FamilyLibrary.Roots(document.Application) : Array.Empty<string>()),
            cancellationToken).ConfigureAwait(false);

        // Library files to load when no family of that category is loaded (file search off Revit's thread).
        var doorFiles = new List<string>();
        var windowFiles = new List<string>();
        var libraryCount = 0;
        if (options.OpeningTypes && (!hasDoors || !hasWindows))
        {
            var files = FamilyLibrary.Files(roots);
            libraryCount = files.Count;
            if (!hasDoors && FamilyLibrary.Pick(files, "Doors", "Single-Flush") is { } door)
            {
                doorFiles.Add(door.Path);
            }

            if (!hasWindows)
            {
                foreach (var word in new[] { "Casement", "Fixed" })
                {
                    if (FamilyLibrary.Pick(files, "Windows", word) is { } window)
                    {
                        windowFiles.Add(window.Path);
                    }
                }
            }
        }

        var library = new LibraryInfo(doorFiles, windowFiles, roots, libraryCount);
        var report = await context.WriteAsync("Set up project", scope => new Setup(scope, options, library).Run(), cancellationToken).ConfigureAwait(false);
        var data = new JsonObject
        {
            ["units"] = report.Units,
            ["levels"] = report.Levels,
            ["views"] = report.Views,
            ["types"] = report.Types,
            ["created"] = Strings(report.Created),
            ["reused"] = Strings(report.Reused),
            ["changed"] = Strings(report.Changed),
            ["skipped"] = Strings(report.Skipped),
        };
        if (report.ProjectInfo.Count > 0)
        {
            data["projectInfo"] = report.ProjectInfo;
        }

        var message = string.Create(
            CultureInfo.InvariantCulture,
            $"Project set up as one undo step: {report.Created.Count} created, {report.Reused.Count} reused, {report.Changed.Count} changed, {report.Skipped.Count} skipped. " +
            $"Levels: {string.Join(", ", report.LevelSummary)}.") +
            (report.Skipped.Count > 0 ? " Skipped: " + string.Join(" ", report.Skipped.Select(s => s.TrimEnd('.') + ".")) : string.Empty);
        context.Log(message);
        return ToolResult.Ok(message, data) with
        {
            CreatedIds = [.. report.CreatedIds.Distinct()],
            ModifiedIds = [.. report.ModifiedIds.Distinct().Except(report.CreatedIds)],
            Warnings = [.. report.Warnings],
        };
    }

    private static bool HasFamily(Document document, BuiltInCategory category) =>
        new FilteredElementCollector(document).OfClass(typeof(FamilySymbol)).OfCategory(category).Any();

    private static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode)v)]);

    private static string Ft(double feet) => RevitUnits.FeetInchText(feet);

    /// <summary>One door or window type to make.</summary>
    private sealed record OpeningSpec(string Name, string Mark, double Width, double Height, double? Sill, string Use, string[] Families);

    /// <summary>Library files found before the write.</summary>
    private sealed record LibraryInfo(IReadOnlyList<string> DoorFiles, IReadOnlyList<string> WindowFiles, IReadOnlyList<string> Roots, int FileCount);

    /// <summary>One planned level.</summary>
    private sealed record LevelPlan(string Name, double Elevation, bool Storey, bool FloorPlan, bool CeilingPlan);

    /// <summary>The checked arguments.</summary>
    private sealed record SetupOptions(
        bool Metric,
        int Floors,
        double FloorHeight,
        double Plinth,
        double Parapet,
        IReadOnlyList<string> StoreyNames,
        string TerraceName,
        bool WallTypes,
        bool OpeningTypes,
        string? ProjectName,
        string? ProjectNumber,
        string? Client,
        string? Address)
    {
        public static SetupOptions From(ToolArguments args)
        {
            var units = args.GetStringOrNull("units") ?? "feet_inches";
            if (units is not ("feet_inches" or "millimetres"))
            {
                throw new ToolException($"units '{units}' is unknown; use feet_inches or millimetres.");
            }

            var floors = (int)args.GetLong("floors", 2);
            if (floors is < 1 or > 5)
            {
                throw new ToolException("floors must be 1 to 5 (1 = G, 2 = G+1, 3 = G+2).");
            }

            var floorHeight = Length(args, "floor_height", 10.5, 7, 20, "a floor-to-floor height of 7' to 20' (usually 10' to 11')");
            var plinth = Length(args, "plinth", 1.5, 0, 6, "0 to 6' (usually 1'6\" to 2')");
            var parapet = Length(args, "parapet", 3, 0, 6, "0 to 6' (usually 3' to 3'6\")");
            var given = args.Has("level_names") ? args.GetStringList("level_names") : [];
            if (given.Count > floors + 1)
            {
                throw new ToolException($"level_names has {given.Count} names but there are only {floors + 1} levels ({floors} storeys + the terrace).");
            }

            var names = new List<string>();
            for (var i = 0; i <= floors; i++)
            {
                var name = i < given.Count ? given[i].Trim() : (i < floors ? DefaultStoreyNames[i] : "TERRACE");
                if (name.Length == 0 || name.IndexOfAny(InvalidNameCharacters) >= 0)
                {
                    throw new ToolException($"Level name '{name}' is not allowed in Revit (empty, or one of \\ : {{ }} [ ] | ; < > ? ` ~).");
                }

                if (names.Any(n => ModelSnapshotReader.NameKey(n) == ModelSnapshotReader.NameKey(name)) ||
                    ModelSnapshotReader.NameKey(name) is "groundlevel" or "parapet")
                {
                    throw new ToolException($"Level name '{name}' is used twice (GROUND LEVEL and PARAPET are added by setup_project).");
                }

                names.Add(name);
            }

            var info = args.Node("project_info") as JsonObject;
            return new SetupOptions(
                units == "millimetres",
                floors,
                floorHeight,
                plinth,
                parapet,
                names.Take(floors).ToList(),
                names[floors],
                args.GetBool("wall_types", fallback: true),
                args.GetBool("door_window_types", fallback: true),
                Text(info, "name"),
                Text(info, "number"),
                Text(info, "client"),
                Text(info, "address"));
        }

        /// <summary>The levels to have, lowest first.</summary>
        public IReadOnlyList<LevelPlan> Levels()
        {
            var levels = new List<LevelPlan>();
            if (Plinth > 1e-6)
            {
                levels.Add(new LevelPlan("GROUND LEVEL", 0, Storey: false, FloorPlan: false, CeilingPlan: false));
            }

            for (var i = 0; i < Floors; i++)
            {
                levels.Add(new LevelPlan(StoreyNames[i], Plinth + (i * FloorHeight), Storey: true, FloorPlan: true, CeilingPlan: true));
            }

            var terrace = Plinth + (Floors * FloorHeight);
            levels.Add(new LevelPlan(TerraceName, terrace, Storey: true, FloorPlan: true, CeilingPlan: false));
            if (Parapet > 1e-6)
            {
                levels.Add(new LevelPlan("PARAPET", terrace + Parapet, Storey: false, FloorPlan: false, CeilingPlan: false));
            }

            return levels;
        }

        private static double Length(ToolArguments args, string name, double fallback, double min, double max, string expected)
        {
            if (!args.Has(name))
            {
                return fallback;
            }

            var feet = RevitUnits.ParseLength(args.Node(name), name);
            if (feet < min - 1e-9 || feet > max + 1e-9)
            {
                throw new ToolException($"{name} {Ft(feet)} is out of range: give {expected}.");
            }

            return feet;
        }

        private static string? Text(JsonObject? info, string name) =>
            info?[name] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
    }

    /// <summary>What setup_project did.</summary>
    private sealed class SetupReport
    {
        public List<string> Created { get; } = [];

        public List<string> Reused { get; } = [];

        public List<string> Changed { get; } = [];

        public List<string> Skipped { get; } = [];

        public List<string> Warnings { get; } = [];

        public List<long> CreatedIds { get; } = [];

        public List<long> ModifiedIds { get; } = [];

        public List<string> LevelSummary { get; } = [];

        public JsonObject Units { get; } = [];

        public JsonArray Levels { get; } = [];

        public JsonArray Views { get; } = [];

        public JsonObject Types { get; } = [];

        public JsonObject ProjectInfo { get; } = [];
    }

    /// <summary>The write (API context, inside the undo step).</summary>
    private sealed class Setup
    {
        private readonly WriteScope _scope;
        private readonly Document _document;
        private readonly SetupOptions _options;
        private readonly LibraryInfo _library;
        private readonly SetupReport _report = new();

        public Setup(WriteScope scope, SetupOptions options, LibraryInfo library)
        {
            _scope = scope;
            _document = scope.Document;
            _options = options;
            _library = library;
        }

        public SetupReport Run()
        {
            if (_document.IsFamilyDocument)
            {
                throw new ToolException("The active document is a family, not a project: setup_project works on a project (File > New > Project).");
            }

            Guard("units", SetUnits);
            var levels = Guard("levels", SetLevels) ?? [];
            _scope.Regenerate();
            Guard("views", () => SetViews(levels));
            _scope.Checkpoint();
            if (_options.WallTypes)
            {
                Guard("wall and floor types", SetWallAndFloorTypes);
            }
            else
            {
                _report.Skipped.Add("Wall and floor types: not asked (wall_types false).");
            }

            if (_options.OpeningTypes)
            {
                Guard("door types", () => SetOpeningTypes(BuiltInCategory.OST_Doors, "door", DoorSpecs, _library.DoorFiles));
                Guard("window types", () => SetOpeningTypes(BuiltInCategory.OST_Windows, "window", WindowSpecs, _library.WindowFiles));
            }
            else
            {
                _report.Skipped.Add("Door and window types: not asked (door_window_types false).");
            }

            Guard("project information", SetProjectInfo);

            // Revit reports a transaction's warnings when it commits: commit the last step now so they reach the report.
            _scope.Checkpoint();
            _report.Warnings.AddRange(_scope.Warnings);
            return _report;
        }

        // -------------------------------------------------------------------------------------------------------
        // Units
        // -------------------------------------------------------------------------------------------------------

        private void SetUnits()
        {
            var units = _document.GetUnits();
            if (_options.Metric)
            {
                Format(units, SpecTypeId.Length, UnitTypeId.Millimeters, 1, null);
                Format(units, SpecTypeId.Area, UnitTypeId.SquareMeters, 0.01, SymbolTypeId.MSup2);
                _report.Units["length"] = "millimetres (1 mm)";
                _report.Units["area"] = "square metres (0.01)";
            }
            else
            {
                Format(units, SpecTypeId.Length, UnitTypeId.FeetFractionalInches, 1.0 / 24, null);
                Format(units, SpecTypeId.Area, UnitTypeId.SquareFeet, 0.01, SymbolTypeId.Sf);
                _report.Units["length"] = "feet and fractional inches, to 1/2\"";
                _report.Units["area"] = "square feet (0.01)";
            }

            _document.SetUnits(units);
            _report.Changed.Add("Project units: " + _report.Units["length"] + "; areas in " + _report.Units["area"] + ".");
        }

        /// <summary>
        /// Sets the unit and accuracy of <paramref name="spec"/>, keeping the template's unit symbol when it suits the unit
        /// (else <paramref name="fallbackSymbol"/>, e.g. SF / m², when valid): new FormatOptions(unit) alone has no symbol.
        /// </summary>
        private static void Format(Units units, ForgeTypeId spec, ForgeTypeId unit, double accuracy, ForgeTypeId? fallbackSymbol)
        {
            var valid = FormatOptions.GetValidSymbols(unit);
            ForgeTypeId? symbol = null;
            try
            {
                var old = units.GetFormatOptions(spec);
                if (!old.UseDefault && old.GetSymbolTypeId() is { } oldSymbol && !oldSymbol.Empty() && valid.Any(v => v.Equals(oldSymbol)))
                {
                    symbol = oldSymbol;
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // No readable symbol: use the fallback below.
            }

            if (symbol is null && fallbackSymbol is not null && valid.Any(v => v.Equals(fallbackSymbol)))
            {
                symbol = fallbackSymbol;
            }

            var format = symbol is null ? new FormatOptions(unit) : new FormatOptions(unit, symbol);
            format.UseDefault = false;
            if (FormatOptions.IsValidAccuracy(unit, accuracy))
            {
                format.Accuracy = accuracy;
            }

            units.SetFormatOptions(spec, format);
        }

        // -------------------------------------------------------------------------------------------------------
        // Levels and views
        // -------------------------------------------------------------------------------------------------------

        private List<(Level Level, LevelPlan Plan, string? OldName)> SetLevels()
        {
            var existing = Collect<Level>().OrderBy(l => l.Elevation).ToList();
            var used = new HashSet<long>();
            var planned = _options.Levels();
            var plannedKeys = planned.Select(p => ModelSnapshotReader.NameKey(p.Name)).ToHashSet(StringComparer.Ordinal);
            var result = new List<(Level, LevelPlan, string?)>();
            foreach (var plan in planned)
            {
                var key = ModelSnapshotReader.NameKey(plan.Name);
                var level = existing.FirstOrDefault(l => !used.Contains(l.Id.Value) && ModelSnapshotReader.NameKey(l.Name) == key);
                string? oldName = null;
                string status;
                if (level is not null)
                {
                    status = "reused";
                    _report.Reused.Add($"Level {level.Name}.");
                }
                else if (plan.Storey && existing.FirstOrDefault(l => !used.Contains(l.Id.Value) && IsTemplateLevel(l.Name) && !plannedKeys.Contains(ModelSnapshotReader.NameKey(l.Name))) is { } template)
                {
                    level = template;
                    var templateName = level.Name;
                    if (TryRename(level, plan.Name))
                    {
                        oldName = templateName;
                        status = $"renamed from {templateName}";
                        _report.Changed.Add($"Level {templateName} renamed {level.Name}.");
                        _report.ModifiedIds.Add(level.Id.Value);
                    }
                    else
                    {
                        // Not renamed: the level (and its plans) keep the template name, so nothing is reported as renamed.
                        status = $"reused as {templateName} (could not be renamed {plan.Name})";
                        _report.Warnings.Add($"Level {templateName} could not be renamed {plan.Name}; it is used as {plan.Name} under its old name.");
                        _report.Reused.Add($"Level {templateName}.");
                    }
                }
                else
                {
                    level = Level.Create(_document, plan.Elevation);
                    if (!TryRename(level, plan.Name))
                    {
                        _report.Warnings.Add($"The new level at {Ft(plan.Elevation)} could not be named {plan.Name} (it is {level.Name}).");
                    }

                    status = "created";
                    _report.Created.Add($"Level {level.Name} at {Ft(plan.Elevation)}.");
                    _report.CreatedIds.Add(level.Id.Value);
                }

                used.Add(level.Id.Value);
                if (Math.Abs(level.Elevation - plan.Elevation) > 1e-6)
                {
                    var before = level.Elevation;
                    level.Elevation = plan.Elevation;
                    status += $", moved from {Ft(before)}";
                    _report.Changed.Add($"Level {level.Name} moved from {Ft(before)} to {Ft(plan.Elevation)}.");
                    _report.ModifiedIds.Add(level.Id.Value);
                }

                SetStorey(level, plan.Storey);
                result.Add((level, plan, oldName));
                _report.Levels.Add(new JsonObject
                {
                    ["name"] = level.Name,
                    ["id"] = RevitIds.Text(level.Id),
                    ["elevation"] = Ft(plan.Elevation),
                    ["storey"] = plan.Storey,
                    ["status"] = status,
                });
                _report.LevelSummary.Add($"{level.Name} {Ft(plan.Elevation)}");
            }

            return result;
        }

        private void SetStorey(Level level, bool storey)
        {
            try
            {
                if (level.get_Parameter(BuiltInParameter.LEVEL_IS_BUILDING_STORY) is { IsReadOnly: false, StorageType: StorageType.Integer } parameter &&
                    parameter.AsInteger() != (storey ? 1 : 0))
                {
                    parameter.Set(storey ? 1 : 0);
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                _report.Warnings.Add($"Level {level.Name}: Building Story could not be set ({ex.Message}).");
            }
        }

        private void SetViews(List<(Level Level, LevelPlan Plan, string? OldName)> levels)
        {
            var plans = Collect<ViewPlan>().Where(v => !v.IsTemplate).ToList();
            var types = Collect<ViewFamilyType>().ToList();
            var floorType = types.FirstOrDefault(t => t.ViewFamily == ViewFamily.FloorPlan);
            var ceilingType = types.FirstOrDefault(t => t.ViewFamily == ViewFamily.CeilingPlan);
            foreach (var (level, plan, oldName) in levels)
            {
                if (plan.FloorPlan)
                {
                    EnsurePlan(plans, level, oldName, ViewType.FloorPlan, floorType, "Floor plan");
                }

                if (plan.CeilingPlan)
                {
                    EnsurePlan(plans, level, oldName, ViewType.CeilingPlan, ceilingType, "Ceiling plan");
                }
            }
        }

        private void EnsurePlan(List<ViewPlan> plans, Level level, string? oldName, ViewType viewType, ViewFamilyType? type, string label)
        {
            var existing = plans.Where(v => v.ViewType == viewType && v.GenLevel is { } genLevel && genLevel.Id == level.Id).ToList();
            if (existing.Count > 0)
            {
                var view = existing.FirstOrDefault(v => string.Equals(v.Name, level.Name, StringComparison.OrdinalIgnoreCase))
                    ?? existing.FirstOrDefault(v => oldName is not null && string.Equals(v.Name, oldName, StringComparison.OrdinalIgnoreCase))
                    ?? existing[0];
                if (oldName is not null && string.Equals(view.Name, oldName, StringComparison.OrdinalIgnoreCase))
                {
                    if (TryRename(view, level.Name))
                    {
                        _report.Changed.Add($"{label} {oldName} renamed {level.Name}.");
                        _report.ModifiedIds.Add(view.Id.Value);
                    }
                }
                else
                {
                    _report.Reused.Add($"{label} {view.Name}.");
                }

                AddView(view, label, "reused");
                return;
            }

            if (type is null)
            {
                _report.Skipped.Add($"{label} of {level.Name}: the project has no {label.ToLowerInvariant()} view type.");
                return;
            }

            var created = ViewPlan.Create(_document, type.Id, level.Id);
            if (!TryRename(created, level.Name))
            {
                _report.Warnings.Add($"The new {label.ToLowerInvariant()} of {level.Name} keeps the name {created.Name} (the name {level.Name} is taken).");
            }

            plans.Add(created);
            _report.Created.Add($"{label} {created.Name}.");
            _report.CreatedIds.Add(created.Id.Value);
            AddView(created, label, "created");
        }

        private void AddView(View view, string label, string status) =>
            _report.Views.Add(new JsonObject
            {
                ["view"] = $"{label}: {view.Name}",
                ["id"] = RevitIds.Text(view.Id),
                ["status"] = status,
            });

        private static bool IsTemplateLevel(string name)
        {
            var trimmed = name.Trim();
            return trimmed.StartsWith("Level ", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(trimmed[6..], NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
        }

        // -------------------------------------------------------------------------------------------------------
        // Wall and floor types
        // -------------------------------------------------------------------------------------------------------

        private void SetWallAndFloorTypes()
        {
            var brick = MaterialFor("Brick", ["Brick"], new Color(166, 86, 60), "Masonry");
            var concrete = MaterialFor("Concrete", ["Concrete - Cast-in-Place", "Concrete"], new Color(192, 192, 192), "Concrete");
            var walls = new JsonArray();
            foreach (var (name, inches, function) in new[] { ("Brick - 9\"", 9.0, WallFunction.Exterior), ("Brick - 4 1/2\"", 4.5, WallFunction.Interior) })
            {
                if (EnsureWallType(name, inches / 12, function, brick) is { } type)
                {
                    walls.Add(new JsonObject { ["name"] = type.Name, ["id"] = RevitIds.Text(type.Id), ["width"] = Ft(inches / 12), ["function"] = function.ToString() });
                }
            }

            _report.Types["walls"] = walls;
            if (EnsureFloorType("RCC Slab - 5\"", 5.0 / 12, concrete) is { } slab)
            {
                _report.Types["floor"] = new JsonObject { ["name"] = slab.Name, ["id"] = RevitIds.Text(slab.Id), ["thickness"] = Ft(5.0 / 12) };
            }
        }

        private WallType? EnsureWallType(string name, double width, WallFunction function, ElementId material)
        {
            var all = Collect<WallType>().ToList();
            if (all.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)) is { } existing)
            {
                _report.Reused.Add($"Wall type {existing.Name} ({Ft(existing.Width)}).");
                if (Math.Abs(existing.Width - width) > 1e-6)
                {
                    _report.Warnings.Add($"Wall type {existing.Name} is {Ft(existing.Width)} thick, not {Ft(width)}: it was kept as it is.");
                }

                return existing;
            }

            var source = all.Where(t => t.Kind == WallKind.Basic)
                .OrderBy(t => t.Name.StartsWith("Generic", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(t => Math.Abs(t.Width - width))
                .FirstOrDefault();
            if (source is null)
            {
                _report.Skipped.Add($"Wall type {name}: the project has no basic wall type to copy.");
                return null;
            }

            if (source.Duplicate(name) is not WallType type)
            {
                _report.Skipped.Add($"Wall type {name}: Revit did not duplicate {source.Name}.");
                return null;
            }

            type.SetCompoundStructure(CompoundStructure.CreateSingleLayerCompoundStructure(MaterialFunctionAssignment.Structure, width, material));
            try
            {
                type.Function = function;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                _report.Warnings.Add($"Wall type {name}: its function could not be set ({ex.Message}).");
            }

            _report.Created.Add($"Wall type {name} ({Ft(width)} brick, {function.ToString().ToLowerInvariant()}).");
            _report.CreatedIds.Add(type.Id.Value);
            return type;
        }

        private FloorType? EnsureFloorType(string name, double thickness, ElementId material)
        {
            var all = Collect<FloorType>().ToList();
            if (all.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)) is { } existing)
            {
                _report.Reused.Add($"Floor type {existing.Name}.");
                return existing;
            }

            var source = all.Where(t => !t.IsFoundationSlab)
                .OrderBy(t => t.Name.StartsWith("Generic", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .FirstOrDefault();
            if (source is null)
            {
                _report.Skipped.Add($"Floor type {name}: the project has no floor type to copy.");
                return null;
            }

            if (source.Duplicate(name) is not FloorType type)
            {
                _report.Skipped.Add($"Floor type {name}: Revit did not duplicate {source.Name}.");
                return null;
            }

            type.SetCompoundStructure(CompoundStructure.CreateSingleLayerCompoundStructure(MaterialFunctionAssignment.Structure, thickness, material));
            _report.Created.Add($"Floor type {name} ({Ft(thickness)} RCC).");
            _report.CreatedIds.Add(type.Id.Value);
            return type;
        }

        private ElementId MaterialFor(string name, string[] prefixes, Color color, string materialClass)
        {
            var materials = Collect<Material>().ToList();
            var found = materials.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
            foreach (var prefix in prefixes)
            {
                found ??= materials.FirstOrDefault(m => m.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            }

            found ??= materials.FirstOrDefault(m => m.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
            if (found is not null)
            {
                return found.Id;
            }

            var id = Material.Create(_document, name);
            if (_document.GetElement(id) is Material created)
            {
                created.Color = color;
                created.MaterialClass = materialClass;
            }

            _report.Created.Add($"Material {name}.");
            _report.CreatedIds.Add(id.Value);
            return id;
        }

        // -------------------------------------------------------------------------------------------------------
        // Door and window types
        // -------------------------------------------------------------------------------------------------------

        private void SetOpeningTypes(BuiltInCategory category, string noun, OpeningSpec[] specs, IReadOnlyList<string> libraryFiles)
        {
            var symbols = Symbols(category);
            var loadedNote = string.Empty;
            if (symbols.Count == 0)
            {
                if (libraryFiles.Count == 0)
                {
                    _report.Skipped.Add($"{Capital(noun)} types {string.Join(", ", specs.Select(s => s.Mark))}: no {noun} family is loaded and none was found in the Revit library ({_library.FileCount} families in {(_library.Roots.Count == 0 ? "no library folder" : string.Join("; ", _library.Roots))}). Load a {noun} family (Insert > Load Autodesk Family, or load_family with a path), then run setup_project again.");
                    return;
                }

                foreach (var file in libraryFiles)
                {
                    LoadFamily(file);
                }

                symbols = Symbols(category);
                loadedNote = " (family loaded from the Revit library)";
            }

            var list = new JsonArray();
            foreach (var spec in specs)
            {
                if (symbols.FirstOrDefault(s => string.Equals(s.Name, spec.Name, StringComparison.OrdinalIgnoreCase)) is { } existing)
                {
                    _report.Reused.Add($"{Capital(noun)} type {FamilySizes.FullName(existing)}.");
                    list.Add(Describe(existing, spec, "reused"));
                    continue;
                }

                var source = Pick(symbols, spec);
                if (source is null)
                {
                    _report.Skipped.Add($"{Capital(noun)} type {spec.Name}: no loaded {noun} family has a type width and height that can be changed ({string.Join(", ", symbols.Select(s => s.FamilyName).Distinct().Take(5))}).");
                    continue;
                }

                if (source.Duplicate(spec.Name) is not FamilySymbol type)
                {
                    _report.Skipped.Add($"{Capital(noun)} type {spec.Name}: Revit did not duplicate {FamilySizes.FullName(source)}.");
                    continue;
                }

                var widthSet = FamilySizes.Writable(type, FamilySizes.WidthParameters, "Width")?.Set(spec.Width) ?? false;
                var heightSet = FamilySizes.Writable(type, FamilySizes.HeightParameters, "Height")?.Set(spec.Height) ?? false;
                var (realWidth, realHeight) = FamilySizes.Of(type);
                var tolerance = 1.0 / 64 / 12;
                if (!widthSet || !heightSet
                    || realWidth is not { } w || Math.Abs(w - spec.Width) > tolerance
                    || realHeight is not { } h || Math.Abs(h - spec.Height) > tolerance)
                {
                    _report.Warnings.Add($"{Capital(noun)} type {spec.Name}: the family did not take the size {Ft(spec.Width)} x {Ft(spec.Height)}; it is {(realWidth is { } rw ? Ft(rw) : "?")} x {(realHeight is { } rh ? Ft(rh) : "?")} (see types[].size).");
                }

                SetMark(type, spec.Mark);
                if (spec.Sill is { } sill && type.LookupParameter("Default Sill Height") is { StorageType: StorageType.Double, IsReadOnly: false } sillParameter)
                {
                    sillParameter.Set(sill);
                }

                symbols.Add(type);
                _report.Created.Add($"{Capital(noun)} type {FamilySizes.FullName(type)} for {spec.Use}{loadedNote}.");
                _report.CreatedIds.Add(type.Id.Value);
                list.Add(Describe(type, spec, "created"));
            }

            _report.Types[noun == "door" ? "doors" : "windows"] = list;
        }

        private List<FamilySymbol> Symbols(BuiltInCategory category) =>
            [.. new FilteredElementCollector(_document).OfClass(typeof(FamilySymbol)).OfCategory(category).Cast<FamilySymbol>()];

        private static FamilySymbol? Pick(List<FamilySymbol> symbols, OpeningSpec spec)
        {
            bool Sizable(FamilySymbol symbol) =>
                FamilySizes.Writable(symbol, FamilySizes.WidthParameters, "Width") is not null &&
                FamilySizes.Writable(symbol, FamilySizes.HeightParameters, "Height") is not null;

            foreach (var family in spec.Families)
            {
                var key = ModelSnapshotReader.NameKey(family);
                var match = symbols
                    .Where(s => ModelSnapshotReader.NameKey(s.FamilyName).Contains(key, StringComparison.Ordinal) && Sizable(s))
                    .OrderBy(s => ModelSnapshotReader.NameKey(s.FamilyName).Length)
                    .FirstOrDefault();
                if (match is not null)
                {
                    return match;
                }
            }

            return symbols.FirstOrDefault(Sizable);
        }

        private void LoadFamily(string path)
        {
            try
            {
                if (_document.LoadFamily(path, out var family) && family is not null)
                {
                    _report.Created.Add($"Family {family.Name} loaded from {Path.GetFileName(Path.GetDirectoryName(path))}.");
                    _report.CreatedIds.Add(family.Id.Value);
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                _report.Warnings.Add($"{Path.GetFileName(path)} could not be loaded: {ex.Message}");
            }
        }

        private void SetMark(FamilySymbol type, string mark)
        {
            try
            {
                var parameter = type.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK) ?? type.get_Parameter(BuiltInParameter.WINDOW_TYPE_ID);
                if (parameter is { IsReadOnly: false, StorageType: StorageType.String })
                {
                    parameter.Set(mark);
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                _report.Warnings.Add($"Type {type.Name}: the type mark could not be set ({ex.Message}).");
            }
        }

        private static JsonObject Describe(FamilySymbol type, OpeningSpec spec, string status)
        {
            var (width, height) = FamilySizes.Of(type);
            return new JsonObject
            {
                ["type"] = FamilySizes.FullName(type),
                ["id"] = RevitIds.Text(type.Id),
                ["mark"] = spec.Mark,
                ["size"] = width is { } w && height is { } h ? $"{Ft(w)} x {Ft(h)}" : "?",
                ["use"] = spec.Use,
                ["status"] = status,
            };
        }

        // -------------------------------------------------------------------------------------------------------
        // Project information
        // -------------------------------------------------------------------------------------------------------

        private void SetProjectInfo()
        {
            var info = _document.ProjectInformation;
            if (info is null)
            {
                return;
            }

            void Set(string label, string? value, Action<string> apply)
            {
                if (value is null)
                {
                    return;
                }

                apply(value);
                _report.ProjectInfo[label] = value;
                _report.Changed.Add($"Project {label}: {value}.");
            }

            Set("name", _options.ProjectName, v => info.Name = v);
            Set("number", _options.ProjectNumber, v => info.Number = v);
            Set("client", _options.Client, v => info.ClientName = v);
            Set("address", _options.Address, v => info.Address = v);
            if (_report.ProjectInfo.Count > 0)
            {
                _report.ModifiedIds.Add(info.Id.Value);
            }
        }

        // -------------------------------------------------------------------------------------------------------
        // Helpers
        // -------------------------------------------------------------------------------------------------------

        private IEnumerable<T> Collect<T>()
            where T : Element =>
            new FilteredElementCollector(_document).OfClass(typeof(T)).Cast<T>();

        private static bool TryRename(Element element, string name)
        {
            if (string.Equals(element.Name, name, StringComparison.Ordinal))
            {
                return true;
            }

            try
            {
                element.Name = name;
                return true;
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException)
            {
                return false;
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                return false;
            }
        }

        private static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

        private void Guard(string part, Action action) => Guard<object?>(part, () =>
        {
            action();
            return null;
        });

        private T? Guard<T>(string part, Func<T> action)
        {
            try
            {
                return action();
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                _report.Skipped.Add($"{Capital(part)}: Revit refused ({ex.Message}).");
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
            {
                _report.Skipped.Add($"{Capital(part)}: Revit refused ({ex.Message}).");
            }

            return default;
        }
    }
}
