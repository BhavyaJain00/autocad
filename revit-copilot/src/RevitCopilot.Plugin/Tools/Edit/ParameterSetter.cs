using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Json;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;

namespace RevitCopilot.Plugin.Tools.Edit;

/// <summary>
/// The body of set_parameters: finds each parameter by its name (as shown in Revit's Properties; exact, then
/// case-insensitive) or by its BuiltInParameter name, and sets the value according to the parameter's storage and spec:
/// lengths with units (bare numbers are inches, like everywhere in the copilot), angles in degrees, areas and volumes in
/// square / cubic feet (or "m2" / "m3" text), yes/no, integers, text, and element references (level, type, phase,
/// material ...) by name or id. Read-only parameters and type parameters on instances fail with a clear message.
/// API context only, inside one write.
/// </summary>
internal static class ParameterSetter
{
    /// <summary>Most items per call.</summary>
    public const int MaxItems = 200;

    private const double SquareFeetPerSquareMetre = 10.763910416709722;
    private const double CubicFeetPerCubicMetre = 35.31466672148859;

    /// <summary>What was set.</summary>
    public sealed class Outcome
    {
        /// <summary>Changed elements.</summary>
        public List<long> Modified { get; } = [];

        /// <summary>One entry per item: {id, element, set:{name: new value}}.</summary>
        public JsonArray Items { get; } = [];
    }

    /// <summary>Sets every parameter of every item (one <see cref="WriteScope.Checkpoint"/> per item).</summary>
    /// <exception cref="ToolException">A parameter is missing, read-only, or the value does not fit (everything is rolled back).</exception>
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
                throw new ToolException($"{where}: expected {{\"id\": ..., \"parameters\": {{\"Name\": value}}}}.");
            }

            var element = RevitIds.Get(document, item["id"], where + ".id");
            if (item["parameters"] is not JsonObject parameters || parameters.Count == 0)
            {
                throw new ToolException($"{where}.parameters: give at least one parameter, e.g. {{\"Unconnected Height\": \"10'\", \"Comments\": \"by AI\"}}.");
            }

            var set = new JsonObject();
            foreach (var (name, value) in parameters)
            {
                var at = $"{where}.parameters['{name}']";
                var parameter = Find(element, name, at);
                try
                {
                    Set(document, element, parameter, value, at);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    throw new ToolException($"{at}: Revit refused {EditSupport.Show(value)} for '{parameter.Definition.Name}' of {EditSupport.Describe(element)}: {ex.Message} Nothing was changed.");
                }

                set[parameter.Definition.Name] = Display(document, parameter);
            }

            outcome.Modified.Add(element.Id.Value);
            outcome.Items.Add(new JsonObject
            {
                ["id"] = RevitIds.Text(element.Id),
                ["element"] = EditSupport.Describe(element),
                ["set"] = set,
            });
            scope.Checkpoint();
        }

        return outcome;
    }

    /// <summary>The parameter <paramref name="name"/> of <paramref name="element"/> (writable one preferred).</summary>
    /// <exception cref="ToolException">There is none (with the type-parameter hint and the editable names).</exception>
    public static Parameter Find(Element element, string name, string where)
    {
        ArgumentNullException.ThrowIfNull(element);
        var wanted = (name ?? string.Empty).Trim();
        var found = FindOn(element, wanted);
        if (found is not null)
        {
            return found;
        }

        if (element is not ElementType && element.GetTypeId() is { } typeId && typeId != ElementId.InvalidElementId &&
            element.Document.GetElement(typeId) is ElementType type && FindOn(type, wanted) is { } typeParameter)
        {
            throw new ToolException(
                $"{where}: '{typeParameter.Definition.Name}' is a TYPE parameter of '{EditSupport.TypeLabel(type)}' (type id {RevitIds.Text(typeId)}), " +
                $"so changing it changes EVERY element of that type. To change only {EditSupport.Describe(element)}, create a new type with " +
                $"create_types and switch to it with modify_elements change_type; to change all of them, call set_parameters with id {RevitIds.Text(typeId)}.");
        }

        var editable = element.Parameters.Cast<Parameter>()
            .Where(p => !p.IsReadOnly && p.Definition is not null)
            .Select(p => p.Definition.Name)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase);
        throw new ToolException($"{where}: {EditSupport.Describe(element)} has no parameter '{name}'. Its editable parameters: {EditSupport.ListForMessage(editable, 40)}. get_element lists all of them with values.");
    }

    private static Parameter? FindOn(Element element, string name)
    {
        if (name.Length == 0)
        {
            return null;
        }

        var matches = new List<Parameter>();
        try
        {
            matches.AddRange(element.GetParameters(name));
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            // Fall through to the scan.
        }

        if (matches.Count == 0)
        {
            matches.AddRange(element.Parameters.Cast<Parameter>()
                .Where(p => p.Definition is not null && string.Equals(p.Definition.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase)));
        }

        if (matches.Count == 0 && name.Any(char.IsLetter) &&
            Enum.TryParse<BuiltInParameter>(name, ignoreCase: true, out var builtIn) && Enum.IsDefined(builtIn) && builtIn != BuiltInParameter.INVALID)
        {
            try
            {
                if (element.get_Parameter(builtIn) is { } byBuiltIn)
                {
                    matches.Add(byBuiltIn);
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // Not on this element.
            }
        }

        return matches.FirstOrDefault(p => !p.IsReadOnly) ?? matches.FirstOrDefault();
    }

    private static void Set(Document document, Element element, Parameter parameter, JsonNode? value, string where)
    {
        var label = parameter.Definition.Name;
        if (parameter.IsReadOnly)
        {
            throw new ToolException(
                $"{where}: '{label}' of {EditSupport.Describe(element)} is read-only (Revit computes it, or a formula or the element's host drives it; current value {Display(document, parameter)}). " +
                "Change what drives it instead (e.g. a wall's length by moving its ends, an area by its boundaries).");
        }

        if (value is null)
        {
            throw new ToolException($"{where}: give a value (null cannot be set).");
        }

        var ok = parameter.StorageType switch
        {
            StorageType.Double => SetDouble(parameter, value, where),
            StorageType.Integer => SetInteger(parameter, value, where),
            StorageType.String => parameter.Set(Text(value)),
            StorageType.ElementId => SetElementId(document, parameter, value, where),
            _ => throw new ToolException($"{where}: '{label}' has no value that can be set."),
        };
        if (!ok)
        {
            throw new ToolException($"{where}: Revit did not accept {EditSupport.Show(value)} for '{label}' of {EditSupport.Describe(element)} (current value {Display(document, parameter)}). Nothing was changed.");
        }
    }

    private static bool SetDouble(Parameter parameter, JsonNode value, string where)
    {
        var spec = DataType(parameter);
        if (SameSpec(spec, SpecTypeId.Length))
        {
            return parameter.Set(RevitUnits.ParseLength(value, where));
        }

        if (SameSpec(spec, SpecTypeId.Angle))
        {
            return parameter.Set(Number(value, where, ["°", "degrees", "degree", "deg"], "an angle in degrees such as 90 or \"30°\"") * Math.PI / 180.0);
        }

        if (SameSpec(spec, SpecTypeId.Slope))
        {
            return SetSlope(parameter, value, where);
        }

        if (SameSpec(spec, SpecTypeId.Area))
        {
            return parameter.Set(Scaled(value, where, [("sqft", 1), ("sq.ft.", 1), ("sq.ft", 1), ("ft2", 1), ("ft²", 1), ("sf", 1), ("sqm", SquareFeetPerSquareMetre), ("sq.m", SquareFeetPerSquareMetre), ("m2", SquareFeetPerSquareMetre), ("m²", SquareFeetPerSquareMetre)], "an area in square feet such as 120, or \"11.2 m2\""));
        }

        if (SameSpec(spec, SpecTypeId.Volume))
        {
            return parameter.Set(Scaled(value, where, [("cuft", 1), ("cft", 1), ("ft3", 1), ("ft³", 1), ("cum", CubicFeetPerCubicMetre), ("m3", CubicFeetPerCubicMetre), ("m³", CubicFeetPerCubicMetre)], "a volume in cubic feet such as 400, or \"11 m3\""));
        }

        if (CopilotJson.TryGetString(value) is { } text && !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            // Other units (slope, ...): Revit reads the text in the project's display units.
            return parameter.SetValueString(text);
        }

        var number = Number(value, where, [], "a number");
        if (spec is not null && IsMeasurable(spec))
        {
            // A plain number is in the units Revit shows for this parameter.
            number = UnitUtils.ConvertToInternalUnits(number, parameter.GetUnitTypeId());
        }

        return parameter.Set(number);
    }

    // A slope (roof, ramp): a number or "30°" is degrees; other text ("6:12", "50%", "6\"/12\"") is read by Revit in the
    // project's slope units.
    private static bool SetSlope(Parameter parameter, JsonNode value, string where)
    {
        if (!CopilotJson.TryGetDouble(value, out var degrees))
        {
            var text = (CopilotJson.TryGetString(value) ?? string.Empty).Trim();
            var number = text.ToLowerInvariant();
            foreach (var suffix in new[] { "°", "degrees", "degree", "deg" })
            {
                if (number.EndsWith(suffix, StringComparison.Ordinal))
                {
                    number = number[..^suffix.Length].Trim();
                    break;
                }
            }

            if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out degrees))
            {
                return parameter.SetValueString(text);
            }
        }

        if (!(degrees > -90 && degrees < 90))
        {
            throw new ToolException($"{where}: a slope in degrees must be between -90 and 90 (e.g. 30), or text such as \"6:12\".");
        }

        return parameter.Set(UnitUtils.ConvertToInternalUnits(degrees, UnitTypeId.SlopeDegrees));
    }

    private static bool SetInteger(Parameter parameter, JsonNode value, string where)
    {
        var spec = DataType(parameter);
        if (SameSpec(spec, SpecTypeId.Boolean.YesNo))
        {
            return parameter.Set(YesNo(value, where) ? 1 : 0);
        }

        if (CopilotJson.TryGetDouble(value, out var number) ||
            (CopilotJson.TryGetString(value) is { } digits && double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out number)))
        {
            if (Math.Abs(number - Math.Round(number)) > 1e-9)
            {
                throw new ToolException($"{where}: '{parameter.Definition.Name}' takes a whole number.");
            }

            return parameter.Set((int)Math.Round(number));
        }

        var text = Text(value);
        if (BuiltInOf(parameter) == BuiltInParameter.WALL_KEY_REF_PARAM)
        {
            var key = new string(text.Where(char.IsLetter).ToArray()).ToLowerInvariant();
            WallLocationLine? line = key switch
            {
                "wallcenterline" or "centerline" or "centreline" or "wallcentreline" => WallLocationLine.WallCenterline,
                "corecenterline" or "corecentreline" => WallLocationLine.CoreCenterline,
                "finishfaceexterior" or "exteriorfinishface" => WallLocationLine.FinishFaceExterior,
                "finishfaceinterior" or "interiorfinishface" => WallLocationLine.FinishFaceInterior,
                "corefaceexterior" or "coreexterior" => WallLocationLine.CoreExterior,
                "corefaceinterior" or "coreinterior" => WallLocationLine.CoreInterior,
                _ => null,
            };
            if (line is null)
            {
                throw new ToolException($"{where}: Location Line is one of 'Wall Centerline', 'Core Centerline', 'Finish Face: Exterior', 'Finish Face: Interior', 'Core Face: Exterior', 'Core Face: Interior'.");
            }

            return parameter.Set((int)line.Value);
        }

        // An option list shown as text in Revit: Revit reads the text.
        return parameter.SetValueString(text);
    }

    private static bool SetElementId(Document document, Parameter parameter, JsonNode value, string where)
    {
        var label = parameter.Definition.Name;
        if (RevitIds.TryParse(value, out var id) && document.GetElement(id) is not null)
        {
            return parameter.Set(id);
        }

        var text = Text(value).Trim();
        if (text.Length == 0 || text.Equals("none", StringComparison.OrdinalIgnoreCase) || text.Equals("<none>", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("unconnected", StringComparison.OrdinalIgnoreCase) || text.Equals("<by category>", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("by category", StringComparison.OrdinalIgnoreCase))
        {
            return parameter.Set(ElementId.InvalidElementId);
        }

        var candidates = Candidates(document, parameter);
        var match = EditSupport.FindByNameOrId(candidates, value)
            ?? throw new ToolException(
                $"{where}: no {KindOf(candidates)} named '{text}' fits '{label}'. Choose one of: {EditSupport.ListForMessage(candidates.Select(c => c is ElementType t ? EditSupport.TypeLabel(t) : c.Name), 20)}" +
                (label.Contains("Constraint", StringComparison.OrdinalIgnoreCase) ? ", or \"Unconnected\"." : "."));
        return parameter.Set(match.Id);
    }

    // The elements a reference parameter can point to: those like its current value, else levels / phases / materials /
    // types by the parameter's name.
    private static List<Element> Candidates(Document document, Parameter parameter)
    {
        var current = parameter.AsElementId();
        var currentElement = current is null || current == ElementId.InvalidElementId ? null : document.GetElement(current);
        if (currentElement is ElementType currentType)
        {
            var categoryId = currentType.Category?.Id;
            return [.. OfClass(document, currentType.GetType()).Where(e => categoryId is null || e.Category?.Id == categoryId)];
        }

        if (currentElement is not null)
        {
            var same = OfClass(document, currentElement.GetType());
            if (same.Count > 0)
            {
                return same;
            }
        }

        var name = parameter.Definition.Name ?? string.Empty;
        if (SameSpec(DataType(parameter), SpecTypeId.Reference.Material) || name.Contains("Material", StringComparison.OrdinalIgnoreCase))
        {
            return OfClass(document, typeof(Material));
        }

        if (name.Contains("Phase", StringComparison.OrdinalIgnoreCase))
        {
            return OfClass(document, typeof(Phase));
        }

        if (name.Contains("Level", StringComparison.OrdinalIgnoreCase) || name.Contains("Constraint", StringComparison.OrdinalIgnoreCase))
        {
            return OfClass(document, typeof(Level));
        }

        return [.. OfClass(document, typeof(Level)), .. OfClass(document, typeof(Phase)), .. OfClass(document, typeof(Material))];
    }

    private static List<Element> OfClass(Document document, Type type)
    {
        try
        {
            return [.. new FilteredElementCollector(document).OfClass(type).ToElements()];
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            // Not a class the filter accepts (a derived API class): scan instead.
            return [.. new FilteredElementCollector(document).WhereElementIsNotElementType().ToElements().Where(type.IsInstanceOfType)
                .Concat(new FilteredElementCollector(document).WhereElementIsElementType().ToElements().Where(type.IsInstanceOfType))];
        }
    }

    private static string KindOf(List<Element> candidates) => candidates.FirstOrDefault() switch
    {
        Level => "level",
        Phase => "phase",
        Material => "material",
        ElementType => "type",
        _ => "element",
    };

    /// <summary>The parameter's value as Revit shows it.</summary>
    public static string Display(Document document, Parameter parameter)
    {
        try
        {
            if (parameter.StorageType == StorageType.ElementId)
            {
                var id = parameter.AsElementId();
                if (id is null || id == ElementId.InvalidElementId)
                {
                    return "<none>";
                }

                return document.GetElement(id) is { } element
                    ? element is ElementType type ? EditSupport.TypeLabel(type) : element.Name
                    : RevitIds.Text(id);
            }

            return parameter.AsValueString() ?? parameter.AsString() ?? string.Empty;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return string.Empty;
        }
    }

    private static BuiltInParameter BuiltInOf(Parameter parameter) =>
        parameter.Definition is InternalDefinition definition ? definition.BuiltInParameter : BuiltInParameter.INVALID;

    private static ForgeTypeId? DataType(Parameter parameter)
    {
        try
        {
            return parameter.Definition.GetDataType();
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }

    private static bool IsMeasurable(ForgeTypeId spec)
    {
        try
        {
            return UnitUtils.IsMeasurableSpec(spec);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return false;
        }
    }

    // Spec ids compared without their version suffix ("autodesk.spec.aec:length-2.0.0").
    private static bool SameSpec(ForgeTypeId? a, ForgeTypeId? b)
    {
        if (a is null || b is null)
        {
            return false;
        }

        return string.Equals(Unversioned(a.TypeId), Unversioned(b.TypeId), StringComparison.OrdinalIgnoreCase);
    }

    private static string Unversioned(string? typeId)
    {
        if (string.IsNullOrEmpty(typeId))
        {
            return string.Empty;
        }

        var dash = typeId.LastIndexOf('-');
        return dash > 0 && dash + 1 < typeId.Length && char.IsDigit(typeId[dash + 1]) ? typeId[..dash] : typeId;
    }

    private static double Number(JsonNode value, string where, string[] suffixes, string expected)
    {
        if (CopilotJson.TryGetDouble(value, out var number))
        {
            return number;
        }

        var text = (CopilotJson.TryGetString(value) ?? string.Empty).Trim().ToLowerInvariant();
        foreach (var suffix in suffixes)
        {
            if (text.EndsWith(suffix, StringComparison.Ordinal))
            {
                text = text[..^suffix.Length].Trim();
                break;
            }
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number)
            ? number
            : throw new ToolException($"{where}: expected {expected}; got {EditSupport.Show(value)}.");
    }

    private static double Scaled(JsonNode value, string where, (string Suffix, double Factor)[] units, string expected)
    {
        if (CopilotJson.TryGetDouble(value, out var number))
        {
            return number;
        }

        var text = (CopilotJson.TryGetString(value) ?? string.Empty).Trim().ToLowerInvariant().Replace(" ", string.Empty, StringComparison.Ordinal);
        foreach (var (suffix, factor) in units)
        {
            if (text.EndsWith(suffix, StringComparison.Ordinal) &&
                double.TryParse(text[..^suffix.Length], NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            {
                return number * factor;
            }
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number)
            ? number
            : throw new ToolException($"{where}: expected {expected}; got {EditSupport.Show(value)}.");
    }

    private static bool YesNo(JsonNode value, string where)
    {
        if (CopilotJson.TryGetBool(value, out var flag))
        {
            return flag;
        }

        if (CopilotJson.TryGetDouble(value, out var number))
        {
            return Math.Abs(number) > 1e-9;
        }

        return (CopilotJson.TryGetString(value) ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "yes" or "y" or "true" or "on" or "1" or "checked" => true,
            "no" or "n" or "false" or "off" or "0" or "unchecked" => false,
            _ => throw new ToolException($"{where}: a yes/no parameter takes true or false."),
        };
    }

    private static string Text(JsonNode value)
    {
        if (CopilotJson.TryGetString(value) is { } text)
        {
            return text;
        }

        if (CopilotJson.TryGetBool(value, out var flag))
        {
            return flag ? "Yes" : "No";
        }

        return CopilotJson.TryGetDouble(value, out var number)
            ? number.ToString(CultureInfo.InvariantCulture)
            : value.ToJsonString();
    }
}
