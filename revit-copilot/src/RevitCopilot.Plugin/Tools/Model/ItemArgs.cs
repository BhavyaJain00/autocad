using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Json;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.Plugin.Tools.Model;

/// <summary>How a create_elements item field is written.</summary>
internal enum FieldKind
{
    /// <summary>Non-empty text.</summary>
    Text,

    /// <summary>A length (<see cref="RevitUnits.ParseLength(JsonNode?, string)"/>).</summary>
    Length,

    /// <summary>A plan point "x,y".</summary>
    Point,

    /// <summary>A list of plan points; "@dx,dy" is relative to the previous point.</summary>
    Points,

    /// <summary>A list of point lists (polygons).</summary>
    Polygons,

    /// <summary>true / false.</summary>
    Bool,

    /// <summary>A name (case-insensitive) or an element id.</summary>
    NameOrId,

    /// <summary>An element id.</summary>
    Id,

    /// <summary>Degrees.</summary>
    Angle,

    /// <summary>Roof slope: degrees or "rise:run".</summary>
    Slope,

    /// <summary>Degrees or a compass word.</summary>
    Direction,

    /// <summary>A whole number.</summary>
    Integer,

    /// <summary>A list of whole numbers.</summary>
    Integers,
}

/// <summary>
/// One create_elements item: labelled, typed access to its fields (errors read "items[3] (door).width: ..."), and the
/// table of which fields each item type needs and uses, checked for every item before anything is created.
/// Points are plan points (feet, z = 0): every element takes its height from its level. In point lists and in
/// <c>to</c>, "@dx,dy" is relative to the previous point.
/// </summary>
internal sealed class ItemArgs
{
    private const string WallFields = "family_type thickness height top_level top_offset base_offset location_line structural flip level";
    private const string HostedFields = "wall family_type width height sill mark facing_toward hinge_near level";

    private static readonly Dictionary<string, FieldKind> Kinds = new(StringComparer.Ordinal)
    {
        ["name"] = FieldKind.Text,
        ["elevation"] = FieldKind.Length,
        ["plan_views"] = FieldKind.Bool,
        ["from"] = FieldKind.Point,
        ["to"] = FieldKind.Point,
        ["points"] = FieldKind.Points,
        ["closed"] = FieldKind.Bool,
        ["family_type"] = FieldKind.NameOrId,
        ["thickness"] = FieldKind.Length,
        ["height"] = FieldKind.Length,
        ["top_level"] = FieldKind.NameOrId,
        ["top_offset"] = FieldKind.Length,
        ["base_offset"] = FieldKind.Length,
        ["location_line"] = FieldKind.Text,
        ["structural"] = FieldKind.Bool,
        ["flip"] = FieldKind.Bool,
        ["level"] = FieldKind.NameOrId,
        ["outline"] = FieldKind.Points,
        ["holes"] = FieldKind.Polygons,
        ["offset"] = FieldKind.Length,
        ["kind"] = FieldKind.Text,
        ["slope"] = FieldKind.Slope,
        ["overhang"] = FieldKind.Length,
        ["gable_edges"] = FieldKind.Integers,
        ["at"] = FieldKind.Point,
        ["wall"] = FieldKind.Id,
        ["width"] = FieldKind.Length,
        ["sill"] = FieldKind.Length,
        ["head"] = FieldKind.Length,
        ["mark"] = FieldKind.Text,
        ["facing_toward"] = FieldKind.Point,
        ["hinge_near"] = FieldKind.Point,
        ["number"] = FieldKind.Text,
        ["depth"] = FieldKind.Length,
        ["base_level"] = FieldKind.NameOrId,
        ["rotation"] = FieldKind.Angle,
        ["start"] = FieldKind.Point,
        ["direction"] = FieldKind.Direction,
        ["risers"] = FieldKind.Integer,
        ["first_risers"] = FieldKind.Integer,
        ["tread"] = FieldKind.Length,
        ["landing_depth"] = FieldKind.Length,
        ["gap"] = FieldKind.Length,
        ["turn"] = FieldKind.Text,
        ["host"] = FieldKind.Id,
        ["view"] = FieldKind.NameOrId,
        ["text"] = FieldKind.Text,
        ["size"] = FieldKind.Length,
    };

    // type -> (alternatives of required fields, "|" between alternatives; optional fields)
    private static readonly Dictionary<string, (string Required, string Optional)> Shapes = new(StringComparer.Ordinal)
    {
        ["level"] = ("name elevation", "plan_views"),
        ["grid"] = ("from to", "name"),
        ["wall"] = ("from to", WallFields),
        ["walls"] = ("points", "closed " + WallFields),
        ["floor"] = ("outline", "holes family_type thickness level offset"),
        ["ceiling"] = ("outline", "holes family_type height level"),
        ["roof"] = ("outline", "kind slope overhang gable_edges family_type thickness level offset"),
        ["door"] = ("at", HostedFields),
        ["window"] = ("at", HostedFields),
        ["opening"] = ("from to head", "sill wall level"),
        ["room"] = ("at name", "number level"),
        ["room_separator"] = ("from to|points", "closed level"),
        ["column"] = ("at", "family_type width depth base_level top_level structural rotation level"),
        ["beam"] = ("from to", "family_type width depth level"),
        ["stair"] = ("start direction", "kind width base_level top_level risers first_risers tread landing_depth gap turn family_type level"),
        ["component"] = ("family_type at", "level rotation host offset view"),
        ["model_line"] = ("from to|points", "closed level"),
        ["detail_line"] = ("from to|points", "closed view"),
        ["text_note"] = ("at text", "view size family_type"),
    };

    // Fields that must be strictly positive / not negative when given.
    private static readonly HashSet<string> Positive = ["thickness", "width", "depth", "tread", "size", "landing_depth", "head"];
    private static readonly HashSet<string> NotNegative = ["gap", "overhang"];

    private ItemArgs(int index, string type, JsonObject raw)
    {
        Index = index;
        Type = type;
        Raw = raw;
    }

    /// <summary>All item types, in the order the description lists them.</summary>
    public static IReadOnlyList<string> Types { get; } = [.. Shapes.Keys];

    /// <summary>Allowed values of location_line.</summary>
    public static IReadOnlyList<string> LocationLines { get; } = ["center", "core_center", "exterior", "interior", "core_exterior", "core_interior"];

    /// <summary>Allowed values of kind (roof: flat, hip, gable; stair: straight, dog_legged, l_shaped).</summary>
    public static IReadOnlyList<string> RoofKinds { get; } = ["flat", "hip", "gable"];

    /// <summary>Allowed stair kinds.</summary>
    public static IReadOnlyList<string> StairKinds { get; } = ["straight", "dog_legged", "l_shaped"];

    /// <summary>0-based index of the item in the call.</summary>
    public int Index { get; }

    /// <summary>The item type ("wall", "door" ...).</summary>
    public string Type { get; }

    /// <summary>The raw item object.</summary>
    public JsonObject Raw { get; }

    /// <summary>"items[3] (door)", the prefix of every message about this item.</summary>
    public string Label => string.Create(CultureInfo.InvariantCulture, $"items[{Index}] ({Type})");

    /// <summary>
    /// Reads and checks one item (fields its type needs, every value parsable, sizes positive); problems go to
    /// <paramref name="errors"/>, fields its type does not use to <paramref name="notes"/>. Null when the item is unusable.
    /// </summary>
    public static ItemArgs? Check(int index, JsonNode? node, List<string> errors, List<string> notes)
    {
        var prefix = string.Create(CultureInfo.InvariantCulture, $"items[{index}]");
        if (node is not JsonObject raw)
        {
            errors.Add(prefix + ": each item must be an object with a \"type\".");
            return null;
        }

        var type = CopilotJson.TryGetString(raw["type"])?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!Shapes.TryGetValue(type, out var shape))
        {
            errors.Add($"{prefix}: unknown type '{type}'. Use one of: {string.Join(", ", Types)}.");
            return null;
        }

        var item = new ItemArgs(index, type, raw);
        var before = errors.Count;
        var alternatives = shape.Required.Split('|').Select(a => a.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToList();
        var present = alternatives.Where(a => a.All(item.Has)).ToList();
        if (present.Count == 0)
        {
            errors.Add($"{item.Label}: needs {string.Join(" or ", alternatives.Select(a => string.Join(" + ", a)))}.");
        }
        else if (present.Count > 1)
        {
            errors.Add($"{item.Label}: give {string.Join(" or ", alternatives.Select(a => string.Join(" + ", a)))}, not both.");
        }

        var allowed = new HashSet<string>(StringComparer.Ordinal) { "type" };
        allowed.UnionWith(alternatives.SelectMany(a => a));
        allowed.UnionWith(shape.Optional.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        foreach (var (name, value) in raw)
        {
            if (name == "type" || value is null)
            {
                continue;
            }

            if (!allowed.Contains(name))
            {
                notes.Add($"{item.Label}: '{name}' is not used by {type}; ignored.");
                continue;
            }

            try
            {
                item.CheckField(name);
            }
            catch (ToolException ex)
            {
                errors.Add(ex.Message);
            }
        }

        if (errors.Count == before)
        {
            try
            {
                item.CheckCounts();
            }
            catch (ToolException ex)
            {
                errors.Add(ex.Message);
            }
        }

        return errors.Count == before ? item : null;
    }

    /// <summary>True when the field is present and not null.</summary>
    public bool Has(string name) => Raw.TryGetPropertyValue(name, out var node) && node is not null;

    /// <summary>The raw field, or null.</summary>
    public JsonNode? Node(string name) => Raw.TryGetPropertyValue(name, out var node) ? node : null;

    /// <summary>An error about this item.</summary>
    public ToolException Error(string message) => new($"{Label}: {message}");

    /// <summary>An error about one field of this item.</summary>
    public ToolException FieldError(string field, string message) => new($"{Label}.{field}: {message}");

    /// <summary>Optional trimmed text (null when absent or blank).</summary>
    public string? Text(string name)
    {
        if (!Has(name))
        {
            return null;
        }

        var node = Node(name);
        var text = CopilotJson.TryGetString(node) ?? (CopilotJson.TryGetDouble(node, out var number) ? number.ToString(CultureInfo.InvariantCulture) : null);
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    /// <summary>Required text.</summary>
    public string RequireText(string name) => Text(name) ?? throw FieldError(name, "required (non-empty text).");

    /// <summary>Optional lower-case word from <paramref name="allowed"/> (also accepts "-" or " " for "_").</summary>
    public string? Choice(string name, IReadOnlyList<string> allowed)
    {
        if (Text(name) is not { } text)
        {
            return null;
        }

        var word = text.ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        word = word switch
        {
            "centre" or "centerline" or "centreline" or "wall_centerline" or "wall_center" => "center",
            "core_centerline" or "core_centre" => "core_center",
            "finish_exterior" or "finish_face_exterior" or "exterior_face" or "outside" => "exterior",
            "finish_interior" or "finish_face_interior" or "interior_face" or "inside" => "interior",
            "doglegged" or "dog_leg" or "u" or "u_shaped" => "dog_legged",
            "l" or "lshaped" or "quarter_turn" => "l_shaped",
            _ => word,
        };
        return allowed.Contains(word)
            ? word
            : throw FieldError(name, $"'{text}' is not allowed here. Use one of: {string.Join(", ", allowed)}.");
    }

    /// <summary>Optional length in feet.</summary>
    public double? Length(string name) => Has(name) ? RevitUnits.ParseLength(Node(name), $"{Label}.{name}") : null;

    /// <summary>Required length in feet.</summary>
    public double RequireLength(string name) => Length(name) ?? throw FieldError(name, "required (a length such as \"10'6\" or \"9\").");

    /// <summary>Optional plan point (z = 0). <c>to</c> may be "@dx,dy" relative to <c>from</c>.</summary>
    public XYZ? Point(string name)
    {
        if (!Has(name))
        {
            return null;
        }

        var node = Node(name);
        var relativeTo = name == "to" && Has("from") ? Point("from") : null;
        return ReadPoint(node, $"{Label}.{name}", relativeTo);
    }

    /// <summary>Required plan point.</summary>
    public XYZ RequirePoint(string name) => Point(name) ?? throw FieldError(name, "required (a point \"x,y\" such as \"12'6,30'\").");

    /// <summary>A list of plan points ("@dx,dy" relative to the previous one); empty when absent.</summary>
    public IReadOnlyList<XYZ> Points(string name) => Has(name) ? ReadPoints(Node(name), $"{Label}.{name}") : [];

    /// <summary>A list of polygons; empty when absent.</summary>
    public IReadOnlyList<IReadOnlyList<XYZ>> Polygons(string name)
    {
        if (!Has(name))
        {
            return [];
        }

        if (Node(name) is not JsonArray array)
        {
            throw FieldError(name, "expected a list of polygons, each a list of points.");
        }

        return [.. array.Select((polygon, i) => ReadPoints(polygon, string.Create(CultureInfo.InvariantCulture, $"{Label}.{name}[{i}]")))];
    }

    /// <summary>Optional boolean.</summary>
    public bool? Bool(string name)
    {
        if (!Has(name))
        {
            return null;
        }

        var node = Node(name);
        if (CopilotJson.TryGetBool(node, out var value))
        {
            return value;
        }

        return CopilotJson.TryGetString(node)?.Trim().ToLowerInvariant() switch
        {
            "true" or "yes" => true,
            "false" or "no" => false,
            _ => throw FieldError(name, "expected true or false."),
        };
    }

    /// <summary>Optional whole number.</summary>
    public int? Integer(string name) => Has(name) ? ReadInteger(Node(name), $"{Label}.{name}") : null;

    /// <summary>Optional list of whole numbers (empty when absent).</summary>
    public IReadOnlyList<int> Integers(string name)
    {
        if (!Has(name))
        {
            return [];
        }

        return Node(name) is JsonArray array
            ? [.. array.Select((n, i) => ReadInteger(n, string.Create(CultureInfo.InvariantCulture, $"{Label}.{name}[{i}]")))]
            : [ReadInteger(Node(name), $"{Label}.{name}")];
    }

    /// <summary>Optional angle in degrees ("30", 30, "30deg").</summary>
    public double? Angle(string name) => Has(name) ? ReadDegrees(Node(name), $"{Label}.{name}") : null;

    /// <summary>
    /// Optional roof slope as an angle in degrees: a number or "30" / "30deg" (degrees), or "1:4" / "4/12" (rise:run).
    /// </summary>
    public double? Slope(string name)
    {
        if (!Has(name))
        {
            return null;
        }

        var node = Node(name);
        var what = $"{Label}.{name}";
        var text = CopilotJson.TryGetString(node)?.Trim();
        double degrees;
        if (text is not null && (text.Contains(':', StringComparison.Ordinal) || text.Contains('/', StringComparison.Ordinal)))
        {
            var parts = text.Split([':', '/'], StringSplitOptions.TrimEntries);
            if (parts.Length != 2
                || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var rise)
                || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var run)
                || rise <= 0 || run <= 0)
            {
                throw new ToolException($"{what}: '{text}' is not a slope. Write degrees (30) or rise:run (\"1:4\" = 1 up per 4 across).");
            }

            degrees = Math.Atan2(rise, run) * 180.0 / Math.PI;
        }
        else
        {
            degrees = ReadDegrees(node, what);
        }

        return degrees is > 0 and < 80
            ? degrees
            : throw new ToolException($"{what}: a roof slope must be between 0 and 80 degrees (got {degrees.ToString("0.##", CultureInfo.InvariantCulture)}).");
    }

    /// <summary>Optional plan direction in degrees counter-clockwise from east: a number or north/south/east/west/ne/nw/se/sw.</summary>
    public double? Direction(string name)
    {
        if (!Has(name))
        {
            return null;
        }

        var node = Node(name);
        var word = CopilotJson.TryGetString(node)?.Trim().ToLowerInvariant().Replace(" ", string.Empty, StringComparison.Ordinal).Replace("_", "-", StringComparison.Ordinal);
        double? compass = word switch
        {
            "east" or "e" or "+x" => 0,
            "north-east" or "northeast" or "ne" => 45,
            "north" or "n" or "+y" => 90,
            "north-west" or "northwest" or "nw" => 135,
            "west" or "w" or "-x" => 180,
            "south-west" or "southwest" or "sw" => 225,
            "south" or "s" or "-y" => 270,
            "south-east" or "southeast" or "se" => 315,
            _ => null,
        };
        return compass ?? ReadDegrees(node, $"{Label}.{name}");
    }

    private void CheckField(string name)
    {
        var what = $"{Label}.{name}";
        switch (Kinds.GetValueOrDefault(name, FieldKind.Text))
        {
            case FieldKind.Text:
            case FieldKind.NameOrId:
                if (Text(name) is null)
                {
                    throw new ToolException($"{what}: must not be empty.");
                }

                if (name == "location_line")
                {
                    Choice(name, LocationLines);
                }
                else if (name == "kind")
                {
                    Choice(name, Type == "stair" ? StairKinds : RoofKinds);
                }
                else if (name == "turn")
                {
                    Choice(name, ["left", "right"]);
                }

                break;
            case FieldKind.Length:
                var length = RequireLength(name);
                if (Positive.Contains(name) && length <= 1e-9)
                {
                    throw new ToolException($"{what}: must be more than zero.");
                }

                if (NotNegative.Contains(name) && length < 0)
                {
                    throw new ToolException($"{what}: must not be negative.");
                }

                if (name == "height" && Type is "wall" or "walls" or "door" or "window" && length <= 1e-9)
                {
                    throw new ToolException($"{what}: must be more than zero.");
                }

                break;
            case FieldKind.Point:
                RequirePoint(name);
                break;
            case FieldKind.Points:
                Points(name);
                break;
            case FieldKind.Polygons:
                foreach (var polygon in Polygons(name))
                {
                    if (polygon.Count < 3)
                    {
                        throw new ToolException($"{what}: each hole needs at least 3 points.");
                    }
                }

                break;
            case FieldKind.Bool:
                Bool(name);
                break;
            case FieldKind.Id:
                if (!RevitIds.TryParse(Node(name), out _))
                {
                    throw new ToolException($"{what}: '{Node(name)?.ToJsonString()}' is not an element id (a number such as 312456 from list_elements or an earlier result).");
                }

                break;
            case FieldKind.Angle:
                Angle(name);
                break;
            case FieldKind.Slope:
                Slope(name);
                break;
            case FieldKind.Direction:
                Direction(name);
                break;
            case FieldKind.Integer:
                if (Integer(name) is < 1)
                {
                    throw new ToolException($"{what}: must be 1 or more.");
                }

                break;
            case FieldKind.Integers:
                Integers(name);
                break;
        }
    }

    private void CheckCounts()
    {
        var minimum = Type switch
        {
            "floor" or "ceiling" or "roof" => ("outline", 3),
            "walls" or "room_separator" or "model_line" or "detail_line" => ("points", Bool("closed") == true ? 3 : 2),
            _ => (string.Empty, 0),
        };
        if (minimum.Item1.Length > 0 && Has(minimum.Item1) && Points(minimum.Item1).Count < minimum.Item2)
        {
            throw FieldError(minimum.Item1, string.Create(CultureInfo.InvariantCulture, $"needs at least {minimum.Item2} points."));
        }

        if (Type == "stair" && Integer("risers") is < 3)
        {
            throw FieldError("risers", "a stair needs at least 3 risers.");
        }
    }

    private static XYZ ReadPoint(JsonNode? node, string what, XYZ? previous)
    {
        if (CopilotJson.TryGetString(node) is { } text && text.TrimStart().StartsWith('@'))
        {
            if (previous is null)
            {
                throw new ToolException($"{what}: '{text}' is relative (@dx,dy) but there is no previous point.");
            }

            var delta = RevitUnits.ParsePoint(JsonValue.Create(text.TrimStart()[1..]), what);
            return new XYZ(previous.X + delta.X, previous.Y + delta.Y, 0);
        }

        var point = RevitUnits.ParsePoint(node, what);
        return new XYZ(point.X, point.Y, 0);
    }

    private static List<XYZ> ReadPoints(JsonNode? node, string what)
    {
        if (node is not JsonArray array)
        {
            throw new ToolException($"{what}: expected a list of points [\"x,y\", ...].");
        }

        var points = new List<XYZ>(array.Count);
        for (var i = 0; i < array.Count; i++)
        {
            points.Add(ReadPoint(array[i], string.Create(CultureInfo.InvariantCulture, $"{what}[{i}]"), points.Count > 0 ? points[^1] : null));
        }

        return points;
    }

    private static int ReadInteger(JsonNode? node, string what)
    {
        if (CopilotJson.TryGetDouble(node, out var number) ||
            double.TryParse(CopilotJson.TryGetString(node), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
        {
            if (Math.Abs(number - Math.Round(number)) < 1e-9 && Math.Abs(number) < 100000)
            {
                return (int)Math.Round(number);
            }
        }

        throw new ToolException($"{what}: expected a whole number.");
    }

    private static double ReadDegrees(JsonNode? node, string what)
    {
        if (CopilotJson.TryGetDouble(node, out var number))
        {
            return number;
        }

        var text = CopilotJson.TryGetString(node)?.Trim().ToLowerInvariant()
            .Replace("degrees", string.Empty, StringComparison.Ordinal)
            .Replace("degree", string.Empty, StringComparison.Ordinal)
            .Replace("deg", string.Empty, StringComparison.Ordinal)
            .Replace("°", string.Empty, StringComparison.Ordinal)
            .Trim();
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number)
            ? number
            : throw new ToolException($"{what}: expected an angle in degrees such as 90 (counter-clockwise from east).");
    }
}
