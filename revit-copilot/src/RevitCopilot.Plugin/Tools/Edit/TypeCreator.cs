using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Json;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;

namespace RevitCopilot.Plugin.Tools.Edit;

/// <summary>
/// The body of create_types: duplicates an existing type of a category under a new name and gives it the asked sizes:
/// walls / floors / roofs / ceilings get ONE core layer of the given thickness (and material); doors and windows get the
/// type's Width / Height; columns Width / Depth. A type that already has the name is reused unchanged (and reported).
/// API context only, inside one write.
/// </summary>
internal static class TypeCreator
{
    /// <summary>Most items per call.</summary>
    public const int MaxItems = 30;

    /// <summary>The categories it handles.</summary>
    public static readonly string[] Categories = ["walls", "floors", "roofs", "ceilings", "doors", "windows", "columns"];

    /// <summary>What was created or reused.</summary>
    public sealed class Outcome
    {
        /// <summary>New type ids.</summary>
        public List<long> Created { get; } = [];

        /// <summary>One entry per item.</summary>
        public JsonArray Items { get; } = [];

        /// <summary>Notes (reused types, sizes not applied ...).</summary>
        public List<string> Notes { get; } = [];
    }

    /// <summary>Creates (or reuses) every item.</summary>
    /// <exception cref="ToolException">An item is invalid or Revit refused it (everything is rolled back).</exception>
    public static Outcome Run(WriteScope scope, JsonArray items)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(items);
        var document = scope.Document;
        var outcome = new Outcome();
        for (var i = 0; i < items.Count; i++)
        {
            var where = string.Create(CultureInfo.InvariantCulture, $"items[{i}]");
            if (items[i] is not JsonObject item)
            {
                throw new ToolException($"{where}: expected {{\"category\": \"walls\", \"name\": \"Brick 9\\\"\", \"thickness\": \"9\\\"\"}}.");
            }

            try
            {
                outcome.Items.Add(CreateOne(document, item, where, outcome));
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                throw new ToolException($"{where}: Revit refused it: {ex.Message} Nothing was changed.");
            }
        }

        return outcome;
    }

    private static JsonObject CreateOne(Document document, JsonObject item, string where, Outcome outcome)
    {
        var category = (CopilotJson.TryGetString(item["category"]) ?? string.Empty).Trim().ToLowerInvariant();
        if (!Categories.Contains(category))
        {
            throw new ToolException($"{where}.category: '{category}' is not supported; use one of {string.Join(", ", Categories)}.");
        }

        var name = (CopilotJson.TryGetString(item["name"]) ?? string.Empty).Trim();
        if (name.Length == 0 || !NamingUtils.IsValidName(name))
        {
            throw new ToolException($"{where}.name: '{name}' is not a valid type name (not empty; none of \\ : {{ }} [ ] | ; < > ? ` ~). Example: \"Brick 9in\" or \"Door 3'0\\\" x 7'0\\\"\".");
        }

        double? thickness = item["thickness"] is { } t ? RevitUnits.ParseLength(t, where + ".thickness") : null;
        double? width = item["width"] is { } w ? RevitUnits.ParseLength(w, where + ".width") : null;
        double? height = item["height"] is { } h ? RevitUnits.ParseLength(h, where + ".height") : null;
        double? depth = item["depth"] is { } d ? RevitUnits.ParseLength(d, where + ".depth") : null;
        foreach (var (size, label) in new[] { (thickness, "thickness"), (width, "width"), (height, "height"), (depth, "depth") })
        {
            if (size is { } value && (value <= 1e-6 || value > 200))
            {
                throw new ToolException($"{where}.{label}: {RevitUnits.FeetInchText(value)} is not a sensible size.");
            }
        }

        var materialName = CopilotJson.TryGetString(item["material"])?.Trim();
        var host = category is "walls" or "floors" or "roofs" or "ceilings";
        if (host && (width is not null || height is not null || depth is not null))
        {
            outcome.Notes.Add($"{where}: width/height/depth apply to doors, windows and columns only; ignored for {category} (use thickness).");
        }

        if (!host && thickness is not null)
        {
            outcome.Notes.Add($"{where}: thickness applies to walls, floors, roofs and ceilings only; ignored for {category}.");
        }

        var types = TypesOf(document, category);

        // Family types: resolve 'from' first, so a type of that name in ANOTHER family is not taken for it (type names are
        // unique only within a family).
        ElementType? given = null;
        if (item["from"] is { } givenNode)
        {
            given = EditSupport.FindByNameOrId(types, givenNode)
                ?? throw new ToolException($"{where}.from: no {category} type '{EditSupport.Show(givenNode)}'. Existing: {EditSupport.ListForMessage(types.Select(EditSupport.TypeLabel), 15)}.");
        }

        var candidates = given is FamilySymbol fromSymbol
            ? types.Where(type => type is FamilySymbol symbol && symbol.Family.Id == fromSymbol.Family.Id)
            : types;
        var existing = candidates.FirstOrDefault(type => string.Equals(type.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            var summary = Summarize(existing, category);
            summary["created"] = false;
            outcome.Notes.Add($"{category} type '{EditSupport.TypeLabel(existing)}' (id {RevitIds.Text(existing.Id)}) exists already and was reused unchanged{SizeMismatch(existing, thickness, width, height)}. Give another name to make a new one.");
            return summary;
        }

        ElementType source;
        if (given is not null)
        {
            source = given;
        }
        else
        {
            source = DefaultSource(category, types, host && (thickness is not null || materialName is not null))
                ?? throw new ToolException(category is "doors" or "windows" or "columns"
                    ? $"{where}: this model has no {category} family loaded to copy from. Load one first (load_family, e.g. search \"{(category == "doors" ? "Single-Flush" : category == "windows" ? "Fixed" : "Rectangular Column")}\"), then call create_types again."
                    : $"{where}: this model has no {category} type with layers to copy from; give 'from' with an existing type (list_types).");
        }

        Material? material = null;
        if (!string.IsNullOrEmpty(materialName))
        {
            material = EditSupport.FindMaterial(document, materialName);
            if (material is null)
            {
                if (!NamingUtils.IsValidName(materialName))
                {
                    throw new ToolException($"{where}.material: '{materialName}' is not a valid material name.");
                }

                material = document.GetElement(Material.Create(document, materialName)) as Material;
                outcome.Notes.Add($"Material '{materialName}' did not exist; a plain new material was created (set its colour/appearance in Revit's Material Browser if needed).");
            }
        }

        var created = source.Duplicate(name);
        outcome.Created.Add(created.Id.Value);
        if (host)
        {
            ApplyLayers(created, category, thickness, material, where);
        }
        else
        {
            if (material is not null)
            {
                outcome.Notes.Add($"{where}: material is set per family for {category}; it was not applied (use set_parameters on the type's material parameter).");
            }

            ApplyFamilySizes((FamilySymbol)created, category, width, height, depth, where);
        }

        var result = Summarize(created, category);
        result["created"] = true;
        result["from"] = EditSupport.TypeLabel(source);
        return result;
    }

    private static List<ElementType> TypesOf(Document document, string category)
    {
        var collector = new FilteredElementCollector(document);
        IEnumerable<Element> elements = category switch
        {
            "walls" => collector.OfClass(typeof(WallType)).ToElements(),
            "floors" => collector.OfClass(typeof(FloorType)).ToElements(),
            "roofs" => collector.OfClass(typeof(RoofType)).ToElements(),
            "ceilings" => collector.OfClass(typeof(CeilingType)).ToElements(),
            "doors" => collector.OfClass(typeof(FamilySymbol)).OfCategory(BuiltInCategory.OST_Doors).ToElements(),
            "windows" => collector.OfClass(typeof(FamilySymbol)).OfCategory(BuiltInCategory.OST_Windows).ToElements(),
            _ => collector.OfClass(typeof(FamilySymbol))
                .WherePasses(new ElementMulticategoryFilter(new List<BuiltInCategory> { BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns }))
                .ToElements(),
        };
        return [.. elements.OfType<ElementType>().OrderBy(EditSupport.TypeLabel, StringComparer.OrdinalIgnoreCase)];
    }

    // The type to copy when 'from' is not given: a plain ("Generic") one with layers for host types, a common family otherwise.
    private static ElementType? DefaultSource(string category, List<ElementType> types, bool needsLayers)
    {
        IEnumerable<ElementType> usable = category switch
        {
            "walls" => types.OfType<WallType>().Where(t => t.Kind == WallKind.Basic),
            "floors" => types.OfType<FloorType>().Where(t => !t.IsFoundationSlab),
            _ => types,
        };
        if (needsLayers || category is "walls" or "floors" or "roofs" or "ceilings")
        {
            usable = usable.Where(t => t is not HostObjAttributes host || host.GetCompoundStructure() is not null);
        }

        var list = usable.ToList();
        string[] preferred = category switch
        {
            "doors" => ["Single-Flush", "Single"],
            "windows" => ["Fixed", "Casement", "Sliding"],
            "columns" => ["Rectangular Column", "Concrete-Rectangular", "Rectangular"],
            _ => ["Generic"],
        };
        foreach (var word in preferred)
        {
            if (list.FirstOrDefault(t => EditSupport.TypeLabel(t).Contains(word, StringComparison.OrdinalIgnoreCase)) is { } match)
            {
                return match;
            }
        }

        return list.FirstOrDefault();
    }

    private static void ApplyLayers(ElementType type, string category, double? thickness, Material? material, string where)
    {
        if (thickness is null && material is null)
        {
            return;
        }

        if (type is not HostObjAttributes host || host.GetCompoundStructure() is not { } structure)
        {
            throw new ToolException($"{where}: '{EditSupport.TypeLabel(type)}' has no layers (a curtain or stacked wall, or a basic ceiling); give 'from' with a {category} type that has layers.");
        }

        var core = Math.Max(0, structure.GetFirstCoreLayerIndex());
        var materialId = material?.Id ?? StructuralMaterial(structure, core);
        if (thickness is { } width)
        {
            host.SetCompoundStructure(CompoundStructure.CreateSingleLayerCompoundStructure(MaterialFunctionAssignment.Structure, width, materialId));
        }
        else
        {
            structure.SetMaterialId(core, materialId);
            host.SetCompoundStructure(structure);
        }
    }

    private static ElementId StructuralMaterial(CompoundStructure structure, int core)
    {
        try
        {
            var index = structure.StructuralMaterialIndex >= 0 ? structure.StructuralMaterialIndex : core;
            return structure.GetMaterialId(index);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return ElementId.InvalidElementId;
        }
    }

    private static void ApplyFamilySizes(FamilySymbol symbol, string category, double? width, double? height, double? depth, string where)
    {
        if (width is { } w)
        {
            SetSize(symbol, w, "width", where, category switch
            {
                "doors" => [BuiltInParameter.DOOR_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM],
                "windows" => [BuiltInParameter.WINDOW_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM],
                _ => [BuiltInParameter.FAMILY_WIDTH_PARAM],
            }, category == "columns" ? ["Width", "b"] : ["Width"]);
        }

        if (height is { } h)
        {
            if (category == "columns")
            {
                throw new ToolException($"{where}.height: a column's height comes from its levels; give width and depth for its section.");
            }

            SetSize(symbol, h, "height", where, category == "doors"
                ? [BuiltInParameter.DOOR_HEIGHT, BuiltInParameter.FAMILY_HEIGHT_PARAM]
                : [BuiltInParameter.WINDOW_HEIGHT, BuiltInParameter.FAMILY_HEIGHT_PARAM], ["Height"]);
        }

        if (depth is { } d)
        {
            if (category != "columns")
            {
                throw new ToolException($"{where}.depth: depth applies to columns only (doors and windows take width and height).");
            }

            SetSize(symbol, d, "depth", where, [], ["Depth", "h"]);
        }
    }

    // Sets the first writable length parameter among the built-ins and the names; fails when the family has none.
    private static void SetSize(FamilySymbol symbol, double feet, string what, string where, BuiltInParameter[] builtIns, string[] names)
    {
        var candidates = new List<Parameter>();
        foreach (var builtIn in builtIns)
        {
            if (symbol.get_Parameter(builtIn) is { } parameter)
            {
                candidates.Add(parameter);
            }
        }

        foreach (var name in names)
        {
            candidates.AddRange(symbol.GetParameters(name));
        }

        var writable = candidates.FirstOrDefault(p => !p.IsReadOnly && p.StorageType == StorageType.Double);
        if (writable is null)
        {
            throw new ToolException(
                $"{where}.{what}: the family '{symbol.FamilyName}' does not let its {what} be set per type (no editable {what} type parameter, or a formula drives it). " +
                "Give 'from' with another family's type (list_types), or load a family that has it (load_family).");
        }

        if (!writable.Set(feet))
        {
            throw new ToolException($"{where}.{what}: Revit did not accept {RevitUnits.FeetInchText(feet)} for '{writable.Definition.Name}' of '{symbol.FamilyName}'.");
        }
    }

    private static JsonObject Summarize(ElementType type, string category)
    {
        var node = new JsonObject
        {
            ["category"] = category,
            ["name"] = type.Name,
            ["label"] = EditSupport.TypeLabel(type),
            ["id"] = RevitIds.Text(type.Id),
        };
        if (type is HostObjAttributes host && host.GetCompoundStructure() is { } structure)
        {
            node["thickness"] = RevitUnits.Length(structure.GetWidth());
            node["layers"] = structure.LayerCount;
        }
        else if (type is FamilySymbol symbol)
        {
            if (Size(symbol, BuiltInParameter.DOOR_WIDTH, BuiltInParameter.WINDOW_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM) is { } width)
            {
                node["width"] = RevitUnits.Length(width);
            }

            if (Size(symbol, BuiltInParameter.DOOR_HEIGHT, BuiltInParameter.WINDOW_HEIGHT, BuiltInParameter.FAMILY_HEIGHT_PARAM) is { } height)
            {
                node["height"] = RevitUnits.Length(height);
            }
        }

        return node;
    }

    private static double? Size(FamilySymbol symbol, params BuiltInParameter[] builtIns)
    {
        foreach (var builtIn in builtIns)
        {
            if (symbol.get_Parameter(builtIn) is { StorageType: StorageType.Double, HasValue: true } parameter)
            {
                return parameter.AsDouble();
            }
        }

        return null;
    }

    private static string SizeMismatch(ElementType type, double? thickness, double? width, double? height)
    {
        var problems = new List<string>();
        if (thickness is { } t && type is HostObjAttributes host && host.GetCompoundStructure() is { } structure && Math.Abs(structure.GetWidth() - t) > 1e-4)
        {
            problems.Add($"its thickness is {RevitUnits.FeetInchText(structure.GetWidth())}, not {RevitUnits.FeetInchText(t)}");
        }

        if (type is FamilySymbol symbol)
        {
            if (width is { } w && Size(symbol, BuiltInParameter.DOOR_WIDTH, BuiltInParameter.WINDOW_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM) is { } actualWidth && Math.Abs(actualWidth - w) > 1e-4)
            {
                problems.Add($"its width is {RevitUnits.FeetInchText(actualWidth)}, not {RevitUnits.FeetInchText(w)}");
            }

            if (height is { } h && Size(symbol, BuiltInParameter.DOOR_HEIGHT, BuiltInParameter.WINDOW_HEIGHT, BuiltInParameter.FAMILY_HEIGHT_PARAM) is { } actualHeight && Math.Abs(actualHeight - h) > 1e-4)
            {
                problems.Add($"its height is {RevitUnits.FeetInchText(actualHeight)}, not {RevitUnits.FeetInchText(h)}");
            }
        }

        return problems.Count == 0 ? string.Empty : " (careful: " + string.Join("; ", problems) + ")";
    }
}
