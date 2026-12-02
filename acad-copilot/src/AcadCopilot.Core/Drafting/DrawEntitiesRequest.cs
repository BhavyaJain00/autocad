using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using AcadCopilot.Core.Accuracy;
using AcadCopilot.Core.Json;
using AcadCopilot.Core.Presentation;
using AcadCopilot.Core.Services;


namespace AcadCopilot.Core.Drafting;

/// <summary>What one draw_entities item creates.</summary>
public enum DrawKind
{
    /// <summary>LINE from - to.</summary>
    Line,

    /// <summary>LWPOLYLINE through the points.</summary>
    Polyline,

    /// <summary>Closed 4-vertex LWPOLYLINE from two opposite corners.</summary>
    Rectangle,

    /// <summary>CIRCLE.</summary>
    Circle,

    /// <summary>ARC (always stored counter-clockwise: centre, radius, start and end angle).</summary>
    Arc,

    /// <summary>Single-line TEXT.</summary>
    Text,

    /// <summary>MTEXT.</summary>
    MText,

    /// <summary>Linear (rotated) DIMENSION.</summary>
    Dimension,

    /// <summary>Aligned DIMENSION.</summary>
    AlignedDimension,

    /// <summary>HATCH inside a closed boundary.</summary>
    Hatch,

    /// <summary>Block INSERT.</summary>
    Insert,
}

/// <summary>A 2D point in drawing units (World coordinates).</summary>
/// <param name="X">X.</param>
/// <param name="Y">Y.</param>
public readonly record struct DrawPoint(double X, double Y)
{
    /// <summary>This point moved by <paramref name="dx"/>, <paramref name="dy"/>.</summary>
    public DrawPoint Offset(double dx, double dy) => new(X + dx, Y + dy);

    /// <summary>Distance to <paramref name="other"/>.</summary>
    public double DistanceTo(DrawPoint other) => Math.Sqrt(((other.X - X) * (other.X - X)) + ((other.Y - Y) * (other.Y - Y)));
}

/// <summary>How a colour is given.</summary>
public enum DrawColorKind
{
    /// <summary>ByLayer.</summary>
    ByLayer,

    /// <summary>ByBlock.</summary>
    ByBlock,

    /// <summary>An AutoCAD Color Index 1-255.</summary>
    Index,

    /// <summary>A true colour (R, G, B).</summary>
    TrueColor,
}

/// <summary>An entity colour.</summary>
/// <param name="Kind">How it is given.</param>
/// <param name="Index">ACI 1-255 for <see cref="DrawColorKind.Index"/>.</param>
/// <param name="Rgb">The colour for <see cref="DrawColorKind.TrueColor"/>.</param>
public sealed record DrawColor(DrawColorKind Kind, short Index = 0, Rgb Rgb = default)
{
    /// <summary>Text for results ("bylayer", "1", "255,0,0").</summary>
    public override string ToString() => Kind switch
    {
        DrawColorKind.ByLayer => "bylayer",
        DrawColorKind.ByBlock => "byblock",
        DrawColorKind.Index => Index.ToString(CultureInfo.InvariantCulture),
        _ => Rgb.ToString(),
    };
}

/// <summary>An attribute value of an insert.</summary>
/// <param name="Tag">Tag (upper case).</param>
/// <param name="Value">Value.</param>
public sealed record DrawAttribute(string Tag, string Value);

/// <summary>Properties of a standard layer the copilot knows (drawing template A-* layers and the services layers).</summary>
/// <param name="Name">Layer name.</param>
/// <param name="Color">ACI colour.</param>
/// <param name="Linetype">Linetype name.</param>
/// <param name="Lineweight">Lineweight in 1/100 mm.</param>
/// <param name="Description">What goes on it.</param>
public sealed record StandardLayer(string Name, short Color, string Linetype, int Lineweight, string Description)
{
    /// <summary>The standard layer named <paramref name="name"/> (any case), or null.</summary>
    public static StandardLayer? Find(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var trimmed = name.Trim();
        if (DrawingTemplate.Default.Layers.FirstOrDefault(l => string.Equals(l.Name, trimmed, StringComparison.OrdinalIgnoreCase)) is { } layer)
        {
            return new StandardLayer(layer.Name, layer.Color, layer.Linetype, (int)Math.Round(layer.Lineweight * 100), layer.Description);
        }

        return ServiceLayers.Find(trimmed) is { } service
            ? new StandardLayer(service.Name, service.ColorIndex, service.Linetype, service.Lineweight, service.Description)
            : null;
    }
}

/// <summary>
/// One checked draw_entities item, in World drawing units. Which members are used depends on <see cref="Kind"/>:
/// <list type="bullet">
/// <item>Line, Dimension, AlignedDimension: <see cref="Points"/> = [from, to]; dimensions also <see cref="DimLine"/>, <see cref="Rotation"/> (linear) and <see cref="Text"/> (override).</item>
/// <item>Polyline: <see cref="Points"/>, <see cref="Closed"/>, <see cref="Width"/>. Rectangle: the four corners, closed, <see cref="Width"/>. Hatch: the boundary <see cref="Points"/>, <see cref="Pattern"/>, <see cref="Scale"/>, <see cref="Angle"/>.</item>
/// <item>Circle: <see cref="Center"/>, <see cref="Radius"/>. Arc: also <see cref="StartAngle"/> and <see cref="EndAngle"/> (counter-clockwise).</item>
/// <item>Text: <see cref="At"/>, <see cref="Text"/>, <see cref="Height"/>, <see cref="Rotation"/>, <see cref="HorizontalMode"/>, <see cref="VerticalMode"/>, <see cref="Style"/>. MText: <see cref="Attachment"/> and <see cref="Width"/> instead of the modes.</item>
/// <item>Insert: <see cref="BlockName"/>, <see cref="At"/>, <see cref="Scale"/>, <see cref="Rotation"/>, <see cref="Attributes"/>.</item>
/// </list>
/// Angles are degrees, counter-clockwise from +X.
/// </summary>
public sealed record DrawItem
{
    /// <summary>Index of the item in the call (0-based).</summary>
    public required int Index { get; init; }

    /// <summary>What it creates.</summary>
    public required DrawKind Kind { get; init; }

    /// <summary>The "type" text ("line", "aligned_dimension").</summary>
    public required string TypeName { get; init; }

    /// <summary>Points (see the class remarks).</summary>
    public IReadOnlyList<DrawPoint> Points { get; init; } = [];

    /// <summary>Polyline closed.</summary>
    public bool Closed { get; init; }

    /// <summary>Polyline / rectangle constant width, or MText wrapping width (0 = none).</summary>
    public double Width { get; init; }

    /// <summary>Circle / arc centre.</summary>
    public DrawPoint Center { get; init; }

    /// <summary>Circle / arc radius.</summary>
    public double Radius { get; init; }

    /// <summary>Arc start angle (degrees).</summary>
    public double StartAngle { get; init; }

    /// <summary>Arc end angle (degrees).</summary>
    public double EndAngle { get; init; }

    /// <summary>Text / mtext insertion point, insert base point.</summary>
    public DrawPoint At { get; init; }

    /// <summary>Text contents (MText with \P paragraph breaks), or the dimension text override (null = measured).</summary>
    public string? Text { get; init; }

    /// <summary>Text height, or null for the style's fixed height / TEXTSIZE.</summary>
    public double? Height { get; init; }

    /// <summary>Rotation (degrees): text, mtext, insert, linear dimension.</summary>
    public double Rotation { get; init; }

    /// <summary>Single-line text horizontal mode (AutoCAD TextHorizontalMode: 0 left, 1 center, 2 right, 4 middle).</summary>
    public int HorizontalMode { get; init; }

    /// <summary>Single-line text vertical mode (AutoCAD TextVerticalMode: 0 baseline, 1 bottom, 2 middle, 3 top).</summary>
    public int VerticalMode { get; init; }

    /// <summary>MText attachment (AutoCAD AttachmentPoint 1 top left ... 9 bottom right).</summary>
    public int Attachment { get; init; } = 1;

    /// <summary>Text style name, or null for the current style.</summary>
    public string? Style { get; init; }

    /// <summary>A point on the dimension line.</summary>
    public DrawPoint DimLine { get; init; }

    /// <summary>Hatch pattern name (upper case).</summary>
    public string Pattern { get; init; } = "SOLID";

    /// <summary>Hatch pattern scale or insert scale.</summary>
    public double Scale { get; init; } = 1;

    /// <summary>Hatch pattern angle (degrees).</summary>
    public double Angle { get; init; }

    /// <summary>Insert: block name.</summary>
    public string? BlockName { get; init; }

    /// <summary>Insert: attribute values.</summary>
    public IReadOnlyList<DrawAttribute> Attributes { get; init; } = [];

    /// <summary>Layer (the item's, else the call's), or null for the current layer.</summary>
    public string? Layer { get; init; }

    /// <summary>Colour, or null for the drawing's current colour (normally ByLayer).</summary>
    public DrawColor? Color { get; init; }

    /// <summary>Linetype name ("ByLayer", "ByBlock" or a loaded linetype), or null for the current linetype.</summary>
    public string? Linetype { get; init; }

    /// <summary>"items[3] (line)" for messages.</summary>
    public string Label => string.Create(CultureInfo.InvariantCulture, $"items[{Index}] ({TypeName})");
}

/// <summary>
/// Arguments of draw_entities, read and checked without AutoCAD: every item is parsed (feet-inch lengths and points,
/// relative points, the origin offset, justification, colours, names) and every problem is collected with its item
/// index and a fix, so a call with any error draws nothing. What only the drawing can tell (layers, linetypes, styles and
/// blocks that exist) is checked by the plug-in before it creates anything.
/// </summary>
public sealed record DrawEntitiesRequest
{
    private const double MaxCoordinate = 1e10;
    private const int MaxReportedErrors = 60;
    private const int MaxReportedWarnings = 20;

    private static readonly IReadOnlyDictionary<DrawKind, string[]> FieldsOf = new Dictionary<DrawKind, string[]>
    {
        [DrawKind.Line] = ["from", "to"],
        [DrawKind.Polyline] = ["points", "closed", "width"],
        [DrawKind.Rectangle] = ["corner1", "corner2", "width"],
        [DrawKind.Circle] = ["center", "radius"],
        [DrawKind.Arc] = ["center", "radius", "startAngle", "endAngle", "start", "mid", "end"],
        [DrawKind.Text] = ["at", "text", "height", "rotation", "justify", "style"],
        [DrawKind.MText] = ["at", "text", "height", "width", "rotation", "justify", "style"],
        [DrawKind.Dimension] = ["from", "to", "dimLine", "rotation", "text"],
        [DrawKind.AlignedDimension] = ["from", "to", "dimLine", "text"],
        [DrawKind.Hatch] = ["points", "pattern", "scale", "angle"],
        [DrawKind.Insert] = ["name", "at", "scale", "rotation", "attributes"],
    };

    private static readonly HashSet<string> CommonFields = new(StringComparer.Ordinal) { "type", "layer", "color", "linetype" };

    /// <summary>Short title ("Outer walls").</summary>
    public required string Title { get; init; }

    /// <summary>The items, in order.</summary>
    public IReadOnlyList<DrawItem> Items { get; init; } = [];

    /// <summary>The origin added to absolute points (already applied to <see cref="Items"/>).</summary>
    public DrawPoint Origin { get; init; }

    /// <summary>The call's default layer, or null.</summary>
    public string? Layer { get; init; }

    /// <summary>Checkpoint before drawing: as asked, or null = automatic (see <see cref="WantsCheckpoint"/>).</summary>
    public bool? AutoCheckpoint { get; init; }

    /// <summary>True when a checkpoint should be created first.</summary>
    public bool WantsCheckpoint => AutoCheckpoint ?? Items.Count >= DrawEntitiesTool.AutoCheckpointMinItems;

    /// <summary>Notes about the arguments that did not stop the call (ignored fields, ...).</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>The layers the items use (distinct, in first-use order).</summary>
    public IReadOnlyList<string> Layers =>
        [.. Items.Select(i => i.Layer).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Reads and checks the arguments. Lengths and coordinates in feet-inches are converted with <paramref name="units"/>
    /// (plain numbers are drawing units). On success <paramref name="request"/> is set and <paramref name="errors"/> is
    /// empty; otherwise <paramref name="errors"/> lists every problem as "$.items[3].to (line): what is wrong; the fix".
    /// </summary>
    public static bool TryParse(JsonObject? arguments, DrawingUnits units, out DrawEntitiesRequest? request, out IReadOnlyList<string> errors)
    {
        ArgumentNullException.ThrowIfNull(units);
        request = null;
        var problems = new List<string>();
        var warnings = new List<string>();
        if (arguments is null)
        {
            errors = ["$: arguments are missing; send {\"title\": \"...\", \"items\": [{\"type\": \"line\", \"from\": \"0,0\", \"to\": \"10',0\"}]}."];
            return false;
        }

        foreach (var (name, _) in arguments)
        {
            if (name is not ("title" or "items" or "origin" or "layer" or "autoCheckpoint"))
            {
                problems.Add($"$: unknown property '{name}'. Allowed: title, items, origin, layer, autoCheckpoint.");
            }
        }

        var title = ReadTitle(arguments["title"], problems);
        bool? autoCheckpoint = null;
        if (arguments["autoCheckpoint"] is { } flagNode)
        {
            if (CopilotJson.TryGetBool(flagNode, out var flag))
            {
                autoCheckpoint = flag;
            }
            else
            {
                problems.Add("$.autoCheckpoint: must be true or false.");
            }
        }

        var reader = new Reader(units, default, problems);
        var origin = default(DrawPoint);
        if (arguments["origin"] is { } originNode)
        {
            origin = reader.Point(originNode, "$.origin", null) ?? default;
        }

        var callLayer = arguments["layer"] is { } layerNode ? ReadName(layerNode, "$.layer", "layer", problems) : null;
        var items = new List<DrawItem>();
        if (arguments["items"] is not JsonArray array)
        {
            problems.Add($"$.items: required; an array of 1-{DrawEntitiesTool.MaxItems} objects such as {{\"type\": \"line\", \"from\": \"0,0\", \"to\": \"10',0\"}}.");
        }
        else if (array.Count is < 1 or > DrawEntitiesTool.MaxItems)
        {
            problems.Add($"$.items: needs 1-{DrawEntitiesTool.MaxItems} items, got {array.Count}. Split bigger jobs into several calls.");
        }
        else
        {
            var itemReader = new Reader(units, origin, problems);
            var totalPoints = 0;
            for (var i = 0; i < array.Count; i++)
            {
                if (ReadItem(array[i], i, itemReader, callLayer, problems, warnings) is { } item)
                {
                    items.Add(item);
                    totalPoints += item.Points.Count;
                }
            }

            if (totalPoints > DrawEntitiesTool.MaxTotalPoints)
            {
                problems.Add($"$.items: {totalPoints} points in one call; at most {DrawEntitiesTool.MaxTotalPoints}. Split the work into several calls.");
            }
        }

        if (problems.Count > MaxReportedErrors)
        {
            var more = problems.Count - MaxReportedErrors;
            problems.RemoveRange(MaxReportedErrors, more);
            problems.Add($"... and {more} more problems; fix these first.");
        }

        errors = problems;
        if (problems.Count > 0 || title is null)
        {
            return false;
        }

        if (warnings.Count > MaxReportedWarnings)
        {
            var more = warnings.Count - MaxReportedWarnings;
            warnings.RemoveRange(MaxReportedWarnings, more);
            warnings.Add($"... and {more} more notes.");
        }

        request = new DrawEntitiesRequest
        {
            Title = title,
            Items = items,
            Origin = origin,
            Layer = callLayer,
            AutoCheckpoint = autoCheckpoint,
            Warnings = warnings,
        };
        return true;
    }

    /// <summary>
    /// Parses a length: a JSON number or numeric text in drawing units ("150", "4.5", "4-1/2"), or feet-inch text
    /// ("12'6", "10'-6\"", "9\"", "12ft 6in") converted with <paramref name="units"/>. Returns null and sets
    /// <paramref name="error"/> when it cannot be read.
    /// </summary>
    public static double? ParseLength(JsonNode? node, DrawingUnits units, out string? error)
    {
        ArgumentNullException.ThrowIfNull(units);
        error = null;
        if (CopilotJson.TryGetDouble(node, out var number))
        {
            return Finite(number, out error);
        }

        if (CopilotJson.TryGetString(node) is not { } text)
        {
            error = $"must be a number or text such as \"9\" or \"4'6\", got {CopilotJson.KindName(node)}";
            return null;
        }

        return ParseLengthText(text, units, out error);
    }

    /// <summary>Parses length text (see <see cref="ParseLength"/>).</summary>
    public static double? ParseLengthText(string text, DrawingUnits units, out string? error)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(units);
        error = null;
        var value = text.Trim();
        if (value.Length == 0)
        {
            error = "is empty";
            return null;
        }

        var hasMarks = value.Any(c => c is '\'' or '"' or '′' or '″' || char.IsLetter(c));
        if (!FeetInches.TryParse(value, out var parsed))
        {
            if (!hasMarks && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var plain))
            {
                return Finite(plain, out error);
            }

            error = $"'{Shorten(value)}' is not a length; write a number in drawing units (\"150\") or feet-inches without spaces (\"12'6\", \"10'-6\\\"\", \"4-1/2\\\"\")";
            return null;
        }

        if (!hasMarks)
        {
            return Finite(parsed, out error); // plain number or fraction: drawing units
        }

        if (units.InchesPerUnit is not { } perUnit || perUnit <= 0)
        {
            error = $"'{Shorten(value)}' is in feet-inches but this drawing has no unit size (INSUNITS 0 and LUNITS {units.LUnits.ToString(CultureInfo.InvariantCulture)}); write plain numbers in drawing units";
            return null;
        }

        return Finite(parsed / perUnit, out error);
    }

    /// <summary>
    /// Parses an angle in degrees: a number or text like "90", "-45", "90d", "90°", "90deg". Null (with
    /// <paramref name="error"/>) when it cannot be read.
    /// </summary>
    public static double? ParseAngle(JsonNode? node, out string? error)
    {
        error = null;
        if (CopilotJson.TryGetDouble(node, out var number))
        {
            return Finite(number, out error);
        }

        if (CopilotJson.TryGetString(node) is not { } text)
        {
            error = $"must be a number of degrees, got {CopilotJson.KindName(node)}";
            return null;
        }

        var value = text.Trim();
        foreach (var suffix in new[] { "degrees", "deg", "°", "d" })
        {
            if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                value = value[..^suffix.Length].TrimEnd();
                break;
            }
        }

        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var degrees))
        {
            return Finite(degrees, out error);
        }

        error = $"'{Shorten(text)}' is not an angle; write degrees as a number (90, -45)";
        return null;
    }

    /// <summary>
    /// Single-line text justification: (horizontal mode, vertical mode) as AutoCAD's TextHorizontalMode /
    /// TextVerticalMode values, or null when <paramref name="text"/> is not a justification. Accepts left, center, right,
    /// middle, tl, tc, tr, ml, mc, mr, bl, bc, br and long forms ("middle center", "top-left"), any case.
    /// </summary>
    public static (int Horizontal, int Vertical)? ParseTextJustify(string? text) => NormalizeJustify(text) switch
    {
        "l" or "left" or "baseleft" => (0, 0),
        "c" or "center" or "centre" or "basecenter" or "basecentre" => (1, 0),
        "r" or "right" or "baseright" => (2, 0),
        "m" or "middle" or "mid" => (4, 0),
        "tl" or "topleft" => (0, 3),
        "tc" or "topcenter" or "topcentre" => (1, 3),
        "tr" or "topright" => (2, 3),
        "ml" or "middleleft" => (0, 2),
        "mc" or "middlecenter" or "middlecentre" => (1, 2),
        "mr" or "middleright" => (2, 2),
        "bl" or "bottomleft" => (0, 1),
        "bc" or "bottomcenter" or "bottomcentre" => (1, 1),
        "br" or "bottomright" => (2, 1),
        _ => null,
    };

    /// <summary>
    /// MText attachment (AutoCAD AttachmentPoint: 1 top left, 2 top center, 3 top right, 4-6 middle, 7-9 bottom), or
    /// null. "left" / "center" / "right" mean the top row, "middle" the centre.
    /// </summary>
    public static int? ParseMTextAttachment(string? text) => NormalizeJustify(text) switch
    {
        "tl" or "topleft" or "l" or "left" or "baseleft" => 1,
        "tc" or "topcenter" or "topcentre" or "c" or "center" or "centre" or "basecenter" or "basecentre" => 2,
        "tr" or "topright" or "r" or "right" or "baseright" => 3,
        "ml" or "middleleft" => 4,
        "mc" or "middlecenter" or "middlecentre" or "m" or "middle" or "mid" => 5,
        "mr" or "middleright" => 6,
        "bl" or "bottomleft" => 7,
        "bc" or "bottomcenter" or "bottomcentre" => 8,
        "br" or "bottomright" => 9,
        _ => null,
    };

    /// <summary>
    /// A colour: ACI 1-255 (number or text), 0 / "byblock", 256 / "bylayer", the names red, yellow, green, cyan, blue,
    /// magenta, white, or a true colour "r,g,b" / "#RRGGBB". Null (with <paramref name="error"/>) otherwise.
    /// </summary>
    public static DrawColor? ParseColor(JsonNode? node, out string? error)
    {
        error = null;
        if (CopilotJson.TryGetDouble(node, out var number))
        {
            return ColorFromIndex(number, out error);
        }

        if (CopilotJson.TryGetString(node) is not { } raw)
        {
            error = $"must be a colour number 1-255 or text such as \"bylayer\" or \"255,128,0\", got {CopilotJson.KindName(node)}";
            return null;
        }

        var text = raw.Trim().ToLowerInvariant();
        switch (text)
        {
            case "bylayer":
                return new DrawColor(DrawColorKind.ByLayer);
            case "byblock":
                return new DrawColor(DrawColorKind.ByBlock);
            case "red":
                return new DrawColor(DrawColorKind.Index, 1);
            case "yellow":
                return new DrawColor(DrawColorKind.Index, 2);
            case "green":
                return new DrawColor(DrawColorKind.Index, 3);
            case "cyan":
                return new DrawColor(DrawColorKind.Index, 4);
            case "blue":
                return new DrawColor(DrawColorKind.Index, 5);
            case "magenta":
                return new DrawColor(DrawColorKind.Index, 6);
            case "white" or "black":
                return new DrawColor(DrawColorKind.Index, 7);
        }

        if (double.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
        {
            return ColorFromIndex(index, out error);
        }

        if (Rgb.TryParse(text, out var rgb))
        {
            return new DrawColor(DrawColorKind.TrueColor, 0, rgb);
        }

        error = $"'{Shorten(raw)}' is not a colour; use 1-255 (1 red, 2 yellow, 3 green, 4 cyan, 5 blue, 6 magenta, 7 white, 8 grey), \"bylayer\", \"byblock\" or \"r,g,b\"";
        return null;
    }

    /// <summary>
    /// Why <paramref name="name"/> cannot be an AutoCAD layer, style, linetype or block name (empty, too long, or one of
    /// &lt; &gt; / \ " : ; ? * | , = `), or null when it can.
    /// </summary>
    public static string? NameProblem(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length == 0)
        {
            return "is empty";
        }

        if (name.Length > 255)
        {
            return "is longer than 255 characters";
        }

        foreach (var c in name)
        {
            if (c is '<' or '>' or '/' or '\\' or '"' or ':' or ';' or '?' or '*' or '|' or ',' or '=' or '`' || char.IsControl(c))
            {
                return $"contains '{(char.IsControl(c) ? "a control character" : c.ToString())}', which AutoCAD does not allow in names";
            }
        }

        return null;
    }

    /// <summary>
    /// The arc through three points, counter-clockwise: (centre, radius, start angle, end angle in degrees), or null when
    /// the points are (nearly) on one line or two of them coincide.
    /// </summary>
    public static (DrawPoint Center, double Radius, double StartAngle, double EndAngle)? ArcThrough(DrawPoint start, DrawPoint mid, DrawPoint end)
    {
        var ax = start.X;
        var ay = start.Y;
        var bx = mid.X;
        var by = mid.Y;
        var cx = end.X;
        var cy = end.Y;
        var d = 2 * ((ax * (by - cy)) + (bx * (cy - ay)) + (cx * (ay - by)));
        var scale = Math.Max(1, Math.Max(start.DistanceTo(mid), Math.Max(mid.DistanceTo(end), start.DistanceTo(end))));
        if (Math.Abs(d) < 1e-9 * scale * scale)
        {
            return null;
        }

        var a2 = (ax * ax) + (ay * ay);
        var b2 = (bx * bx) + (by * by);
        var c2 = (cx * cx) + (cy * cy);
        var ux = ((a2 * (by - cy)) + (b2 * (cy - ay)) + (c2 * (ay - by))) / d;
        var uy = ((a2 * (cx - bx)) + (b2 * (ax - cx)) + (c2 * (bx - ax))) / d;
        var center = new DrawPoint(ux, uy);
        var radius = center.DistanceTo(start);
        var startAngle = AngleOf(center, start);
        var midAngle = AngleOf(center, mid);
        var endAngle = AngleOf(center, end);
        var counterClockwise = Sweep(startAngle, midAngle) < Sweep(startAngle, endAngle);
        return counterClockwise ? (center, radius, startAngle, endAngle) : (center, radius, endAngle, startAngle);
    }

    /// <summary>The default linear-dimension rotation: 0 (horizontal) when from-to is at least as wide as tall, else 90.</summary>
    public static double DefaultDimensionRotation(DrawPoint from, DrawPoint to) =>
        Math.Abs(to.X - from.X) >= Math.Abs(to.Y - from.Y) ? 0 : 90;

    /// <summary>Signed area of a polygon (positive when counter-clockwise).</summary>
    public static double SignedArea(IReadOnlyList<DrawPoint> polygon)
    {
        ArgumentNullException.ThrowIfNull(polygon);
        var sum = 0.0;
        for (var i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % polygon.Count];
            sum += (a.X * b.Y) - (b.X * a.Y);
        }

        return sum / 2;
    }

    private static double AngleOf(DrawPoint center, DrawPoint point) => Normalize360(Math.Atan2(point.Y - center.Y, point.X - center.X) * 180 / Math.PI);

    private static double Sweep(double from, double to) => Normalize360(to - from);

    private static double Normalize360(double degrees)
    {
        var value = degrees % 360;
        return value < 0 ? value + 360 : value;
    }

    private static string NormalizeJustify(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        foreach (var c in text.Trim().ToLowerInvariant())
        {
            if (char.IsLetter(c))
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    private static DrawColor? ColorFromIndex(double number, out string? error)
    {
        error = null;
        if (Math.Abs(number - Math.Round(number)) > 1e-9 || number is < 0 or > 256)
        {
            error = $"{number.ToString(CultureInfo.InvariantCulture)} is not a colour number; use 1-255 (0 = byblock, 256 = bylayer)";
            return null;
        }

        return (int)Math.Round(number) switch
        {
            0 => new DrawColor(DrawColorKind.ByBlock),
            256 => new DrawColor(DrawColorKind.ByLayer),
            var aci => new DrawColor(DrawColorKind.Index, (short)aci),
        };
    }

    private static double? Finite(double value, out string? error)
    {
        error = null;
        if (!double.IsFinite(value) || Math.Abs(value) > MaxCoordinate)
        {
            error = "is not a finite number of a sensible size";
            return null;
        }

        return value;
    }

    private static string Shorten(string text) => text.Length <= 40 ? text : text[..40] + "...";

    private static string? ReadTitle(JsonNode? node, List<string> problems)
    {
        var raw = CopilotJson.TryGetString(node);
        if (raw is null)
        {
            problems.Add("$.title: required; a short name for this batch such as \"Outer walls\".");
            return null;
        }

        var title = raw.Trim();
        if (title.Length == 0 || title.Length > DraftingLimits.MaxTitleLength || RunCommandsRequest.HasControlCharacters(title))
        {
            problems.Add($"$.title: one line of 1-{DraftingLimits.MaxTitleLength} characters.");
            return null;
        }

        return title;
    }

    private static string? ReadName(JsonNode node, string path, string what, List<string> problems)
    {
        if (CopilotJson.TryGetString(node) is not { } raw)
        {
            problems.Add($"{path}: the {what} name must be text, got {CopilotJson.KindName(node)}.");
            return null;
        }

        var name = raw.Trim();
        if (NameProblem(name) is { } problem)
        {
            problems.Add($"{path}: the {what} name '{Shorten(name)}' {problem}.");
            return null;
        }

        return name;
    }

    private static DrawItem? ReadItem(JsonNode? node, int index, Reader reader, string? callLayer, List<string> problems, List<string> warnings)
    {
        var path = string.Create(CultureInfo.InvariantCulture, $"$.items[{index}]");
        if (node is not JsonObject item)
        {
            problems.Add($"{path}: must be an object such as {{\"type\": \"line\", \"from\": \"0,0\", \"to\": \"10',0\"}}.");
            return null;
        }

        var typeName = CopilotJson.TryGetString(item["type"])?.Trim().ToLowerInvariant();
        DrawKind? parsedKind = typeName switch
        {
            "line" => DrawKind.Line,
            "polyline" or "pline" or "lwpolyline" => DrawKind.Polyline,
            "rectangle" or "rectang" or "rect" => DrawKind.Rectangle,
            "circle" => DrawKind.Circle,
            "arc" => DrawKind.Arc,
            "text" or "dbtext" => DrawKind.Text,
            "mtext" => DrawKind.MText,
            "dimension" or "linear_dimension" or "dimlinear" => DrawKind.Dimension,
            "aligned_dimension" or "dimaligned" => DrawKind.AlignedDimension,
            "hatch" => DrawKind.Hatch,
            "insert" or "block" => DrawKind.Insert,
            _ => null,
        };
        if (parsedKind is not { } kind)
        {
            problems.Add($"{path}.type: {(typeName is null ? "required" : $"'{Shorten(typeName)}' is not a type")}; use one of {string.Join(", ", DrawEntitiesTool.Types)}.");
            return null;
        }

        var label = $"{path} ({typeName})";
        var before = problems.Count;
        var used = FieldsOf[kind];
        var ignored = item.Select(p => p.Key).Where(k => !CommonFields.Contains(k) && !used.Contains(k, StringComparer.Ordinal)).ToList();
        if (ignored.Count > 0)
        {
            warnings.Add($"items[{index.ToString(CultureInfo.InvariantCulture)}] ({typeName}): ignored {string.Join(", ", ignored)} (not used by {typeName}; it takes {string.Join(", ", used)}).");
        }

        var layer = item["layer"] is { } layerNode ? ReadName(layerNode, label + ".layer", "layer", problems) : callLayer;
        DrawColor? color = null;
        if (item["color"] is { } colorNode)
        {
            color = ParseColor(colorNode, out var colorError);
            if (colorError is not null)
            {
                problems.Add($"{label}.color: {colorError}.");
            }
        }

        string? linetype = null;
        if (item["linetype"] is { } linetypeNode)
        {
            linetype = ReadName(linetypeNode, label + ".linetype", "linetype", problems);
            if (linetype is not null && linetype.Equals("bylayer", StringComparison.OrdinalIgnoreCase))
            {
                linetype = "ByLayer";
            }
            else if (linetype is not null && linetype.Equals("byblock", StringComparison.OrdinalIgnoreCase))
            {
                linetype = "ByBlock";
            }
        }

        var draft = new DrawItem { Index = index, Kind = kind, TypeName = typeName!, Layer = layer, Color = color, Linetype = linetype };
        var result = kind switch
        {
            DrawKind.Line => ReadLine(draft, item, label, reader, problems),
            DrawKind.Polyline => ReadPolyline(draft, item, label, reader, problems),
            DrawKind.Rectangle => ReadRectangle(draft, item, label, reader, problems),
            DrawKind.Circle => ReadCircle(draft, item, label, reader, problems),
            DrawKind.Arc => ReadArc(draft, item, label, reader, problems),
            DrawKind.Text or DrawKind.MText => ReadText(draft, item, label, reader, problems),
            DrawKind.Dimension or DrawKind.AlignedDimension => ReadDimension(draft, item, label, reader, problems),
            DrawKind.Hatch => ReadHatch(draft, item, label, reader, problems),
            _ => ReadInsert(draft, item, label, reader, problems),
        };
        return problems.Count > before ? null : result;
    }

    private static DrawItem? ReadLine(DrawItem draft, JsonObject item, string label, Reader reader, List<string> problems)
    {
        var from = reader.RequiredPoint(item, "from", label, null);
        var to = reader.RequiredPoint(item, "to", label, from, earlierFailed: from is null);
        if (from is not { } a || to is not { } b)
        {
            return null;
        }

        if (a.DistanceTo(b) < 1e-9)
        {
            problems.Add($"{label}: from and to are the same point; a line needs two different points.");
            return null;
        }

        return draft with { Points = [a, b] };
    }

    private static DrawItem? ReadPolyline(DrawItem draft, JsonObject item, string label, Reader reader, List<string> problems)
    {
        var points = reader.PointList(item, "points", label, 2);
        var closed = reader.Flag(item, "closed", label) ?? false;
        var width = reader.OptionalLength(item, "width", label, minimum: 0, allowZero: true) ?? 0;
        if (points is null)
        {
            return null;
        }

        if (closed && points.Count < 3)
        {
            problems.Add($"{label}: a closed polyline needs at least 3 points.");
            return null;
        }

        return draft with { Points = points, Closed = closed, Width = width };
    }

    private static DrawItem? ReadRectangle(DrawItem draft, JsonObject item, string label, Reader reader, List<string> problems)
    {
        var first = reader.RequiredPoint(item, "corner1", label, null);
        var second = reader.RequiredPoint(item, "corner2", label, first, earlierFailed: first is null);
        var width = reader.OptionalLength(item, "width", label, minimum: 0, allowZero: true) ?? 0;
        if (first is not { } a || second is not { } b)
        {
            return null;
        }

        if (Math.Abs(a.X - b.X) < 1e-9 || Math.Abs(a.Y - b.Y) < 1e-9)
        {
            problems.Add($"{label}: corner1 and corner2 must differ in both X and Y (they are opposite corners); for a single line use type line.");
            return null;
        }

        return draft with { Points = [a, new DrawPoint(b.X, a.Y), b, new DrawPoint(a.X, b.Y)], Closed = true, Width = width };
    }

    private static DrawItem? ReadCircle(DrawItem draft, JsonObject item, string label, Reader reader, List<string> problems)
    {
        var center = reader.RequiredPoint(item, "center", label, null);
        var radius = reader.RequiredLength(item, "radius", label);
        return center is { } c && radius is { } r ? draft with { Center = c, Radius = r } : null;
    }

    private static DrawItem? ReadArc(DrawItem draft, JsonObject item, string label, Reader reader, List<string> problems)
    {
        var threePoint = item.ContainsKey("start") || item.ContainsKey("mid") || item.ContainsKey("end");
        var centred = item.ContainsKey("center") || item.ContainsKey("radius") || item.ContainsKey("startAngle") || item.ContainsKey("endAngle");
        if (threePoint && centred)
        {
            problems.Add($"{label}: give either center, radius, startAngle and endAngle, or start, mid and end (three points on the arc), not both.");
            return null;
        }

        if (threePoint)
        {
            var start = reader.RequiredPoint(item, "start", label, null);
            var mid = reader.RequiredPoint(item, "mid", label, start, earlierFailed: start is null);
            var end = reader.RequiredPoint(item, "end", label, mid, earlierFailed: mid is null);
            if (start is not { } s || mid is not { } m || end is not { } e)
            {
                return null;
            }

            if (ArcThrough(s, m, e) is not { } arc)
            {
                problems.Add($"{label}: start, mid and end are on one line (or two of them are the same point), so no arc passes through them.");
                return null;
            }

            return draft with { Center = arc.Center, Radius = arc.Radius, StartAngle = arc.StartAngle, EndAngle = arc.EndAngle };
        }

        var center = reader.RequiredPoint(item, "center", label, null);
        var radius = reader.RequiredLength(item, "radius", label);
        var startAngle = reader.RequiredAngle(item, "startAngle", label);
        var endAngle = reader.RequiredAngle(item, "endAngle", label);
        if (center is not { } c || radius is not { } r || startAngle is not { } a0 || endAngle is not { } a1)
        {
            return null;
        }

        if (Math.Abs(Sweep(a0, a1)) < 1e-9)
        {
            problems.Add($"{label}: startAngle and endAngle are the same direction; for a full circle use type circle.");
            return null;
        }

        return draft with { Center = c, Radius = r, StartAngle = Normalize360(a0), EndAngle = Normalize360(a1) };
    }

    private static DrawItem? ReadText(DrawItem draft, JsonObject item, string label, Reader reader, List<string> problems)
    {
        var multi = draft.Kind == DrawKind.MText;
        var at = reader.RequiredPoint(item, "at", label, null);
        var height = reader.OptionalLength(item, "height", label, minimum: 0, allowZero: false);
        var rotation = reader.OptionalAngle(item, "rotation", label) ?? 0;
        var width = multi ? reader.OptionalLength(item, "width", label, minimum: 0, allowZero: true) ?? 0 : 0;
        string? style = item["style"] is { } styleNode ? ReadName(styleNode, label + ".style", "text style", problems) : null;
        string? text = null;
        var raw = CopilotJson.TryGetString(item["text"]);
        if (raw is null)
        {
            problems.Add($"{label}.text: required; the words to write{(multi ? " (\\P or a line break starts a new line)" : string.Empty)}.");
        }
        else if (raw.Trim().Length == 0)
        {
            problems.Add($"{label}.text: is empty; give the words to write.");
        }
        else if (multi)
        {
            text = raw.Trim().Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Replace("\n", "\\P", StringComparison.Ordinal).Replace('\t', ' ');
            if (text.Length > DrawEntitiesTool.MaxMTextLength || text.Any(char.IsControl))
            {
                problems.Add($"{label}.text: at most {DrawEntitiesTool.MaxMTextLength} characters without control characters.");
            }
        }
        else
        {
            text = raw.Trim();
            if (text.Contains('\n', StringComparison.Ordinal) || text.Contains('\r', StringComparison.Ordinal))
            {
                problems.Add($"{label}.text: single-line text cannot have line breaks; use type mtext, or one text item per line.");
            }
            else if (text.Length > DrawEntitiesTool.MaxTextLength || RunCommandsRequest.HasControlCharacters(text))
            {
                problems.Add($"{label}.text: one line of at most {DrawEntitiesTool.MaxTextLength} characters without control characters.");
            }
        }

        var justifyText = CopilotJson.TryGetString(item["justify"]);
        var modes = (Horizontal: 0, Vertical: 0);
        var attachment = 1;
        if (item["justify"] is not null)
        {
            if (justifyText is null)
            {
                problems.Add($"{label}.justify: must be text such as \"mc\".");
            }
            else if (multi)
            {
                if (ParseMTextAttachment(justifyText) is { } a)
                {
                    attachment = a;
                }
                else
                {
                    problems.Add($"{label}.justify: '{Shorten(justifyText)}' is not a justification; use tl, tc, tr, ml, mc, mr, bl, bc or br.");
                }
            }
            else if (ParseTextJustify(justifyText) is { } m)
            {
                modes = m;
            }
            else
            {
                problems.Add($"{label}.justify: '{Shorten(justifyText)}' is not a justification; use left, center, right, middle, tl, tc, tr, ml, mc, mr, bl, bc or br.");
            }
        }

        if (at is not { } point || text is null)
        {
            return null;
        }

        return draft with
        {
            At = point,
            Text = text,
            Height = height,
            Rotation = rotation,
            Width = width,
            Style = style,
            HorizontalMode = modes.Horizontal,
            VerticalMode = modes.Vertical,
            Attachment = attachment,
        };
    }

    private static DrawItem? ReadDimension(DrawItem draft, JsonObject item, string label, Reader reader, List<string> problems)
    {
        var from = reader.RequiredPoint(item, "from", label, null);
        var to = reader.RequiredPoint(item, "to", label, from, earlierFailed: from is null);
        var dimLine = reader.RequiredPoint(item, "dimLine", label, to, earlierFailed: to is null);
        double? rotation = draft.Kind == DrawKind.Dimension ? reader.OptionalAngle(item, "rotation", label) : null;
        string? text = null;
        if (item["text"] is { } textNode)
        {
            var raw = CopilotJson.TryGetString(textNode);
            if (raw is null || raw.Length > DrawEntitiesTool.MaxDimensionTextLength || RunCommandsRequest.HasControlCharacters(raw))
            {
                problems.Add($"{label}.text: one line of at most {DrawEntitiesTool.MaxDimensionTextLength} characters (\"<>\" = the measured value).");
            }
            else if (raw.Trim().Length > 0)
            {
                text = raw.Trim();
            }
        }

        if (from is not { } a || to is not { } b || dimLine is not { } d)
        {
            return null;
        }

        if (a.DistanceTo(b) < 1e-9)
        {
            problems.Add($"{label}: from and to are the same point; a dimension measures between two different points.");
            return null;
        }

        return draft with { Points = [a, b], DimLine = d, Rotation = rotation ?? DefaultDimensionRotation(a, b), Text = text };
    }

    private static DrawItem? ReadHatch(DrawItem draft, JsonObject item, string label, Reader reader, List<string> problems)
    {
        var points = reader.PointList(item, "points", label, 3);
        var scale = reader.OptionalNumber(item, "scale", label, positive: true) ?? 1;
        var angle = reader.OptionalAngle(item, "angle", label) ?? 0;
        var pattern = "SOLID";
        if (item["pattern"] is { } patternNode)
        {
            var raw = CopilotJson.TryGetString(patternNode)?.Trim();
            if (raw is null || raw.Length is 0 or > 64 || !raw.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '$'))
            {
                problems.Add($"{label}.pattern: a pattern name such as SOLID, ANSI31, AR-CONC or EARTH.");
            }
            else
            {
                pattern = raw.ToUpperInvariant();
            }
        }

        if (points is null)
        {
            return null;
        }

        var boundary = points.ToList();
        if (boundary.Count > 3 && boundary[0].DistanceTo(boundary[^1]) < 1e-9)
        {
            boundary.RemoveAt(boundary.Count - 1); // the first point repeated at the end
        }

        if (boundary.Count < 3 || Math.Abs(SignedArea(boundary)) < 1e-9)
        {
            problems.Add($"{label}.points: the boundary encloses no area; give 3 or more corners of a closed shape.");
            return null;
        }

        return draft with { Points = boundary, Pattern = pattern, Scale = scale, Angle = angle };
    }

    private static DrawItem? ReadInsert(DrawItem draft, JsonObject item, string label, Reader reader, List<string> problems)
    {
        string? name = null;
        if (item["name"] is not { } nameNode)
        {
            problems.Add($"{label}.name: required; the name of a block defined in the drawing (insert_symbol_library loads the services symbols).");
        }
        else
        {
            name = ReadName(nameNode, label + ".name", "block", problems); // also refuses anonymous / layout names (*...)
        }

        var at = reader.RequiredPoint(item, "at", label, null);
        var scale = reader.OptionalNumber(item, "scale", label, positive: false) ?? 1;
        var rotation = reader.OptionalAngle(item, "rotation", label) ?? 0;
        if (Math.Abs(scale) < 1e-9)
        {
            problems.Add($"{label}.scale: must not be 0 (1 = the block's own size).");
        }

        var attributes = new List<DrawAttribute>();
        if (item["attributes"] is { } attributesNode)
        {
            if (attributesNode is not JsonArray list)
            {
                problems.Add($"{label}.attributes: must be an array of {{\"tag\": \"ID\", \"value\": \"SB1\"}}.");
            }
            else
            {
                for (var i = 0; i < list.Count; i++)
                {
                    var attributePath = string.Create(CultureInfo.InvariantCulture, $"{label}.attributes[{i}]");
                    var tag = CopilotJson.TryGetString(list[i]?["tag"])?.Trim();
                    var value = CopilotJson.TryGetString(list[i]?["value"]);
                    if (list[i] is not JsonObject || tag is null || tag.Length == 0 || value is null)
                    {
                        problems.Add($"{attributePath}: needs tag and value text, e.g. {{\"tag\": \"ID\", \"value\": \"SB1\"}}.");
                    }
                    else if (tag.Any(char.IsWhiteSpace) || NameProblem(tag) is not null)
                    {
                        problems.Add($"{attributePath}.tag: '{Shorten(tag)}' is not an attribute tag (no spaces or special characters).");
                    }
                    else if (value.Length > DrawEntitiesTool.MaxTextLength || RunCommandsRequest.HasControlCharacters(value))
                    {
                        problems.Add($"{attributePath}.value: one line of at most {DrawEntitiesTool.MaxTextLength} characters.");
                    }
                    else if (attributes.Any(a => a.Tag.Equals(tag, StringComparison.OrdinalIgnoreCase)))
                    {
                        problems.Add($"{attributePath}.tag: {tag} is given twice.");
                    }
                    else
                    {
                        attributes.Add(new DrawAttribute(tag.ToUpperInvariant(), value));
                    }
                }
            }
        }

        if (name is null || at is not { } point)
        {
            return null;
        }

        return draft with { BlockName = name, At = point, Scale = scale, Rotation = rotation, Attributes = attributes };
    }

    // Reads values of one call: points (absolute + origin, or relative to the previous point of the same item), lengths
    // and angles, adding "$.items[3].to (line): ..." problems.
    private sealed class Reader(DrawingUnits units, DrawPoint origin, List<string> problems)
    {
        // earlierFailed: the point before this one in the item could not be read (its error is already reported), so a
        // relative point here is not reported again.
        public DrawPoint? RequiredPoint(JsonObject item, string name, string label, DrawPoint? previous, bool earlierFailed = false)
        {
            if (item[name] is not { } node)
            {
                problems.Add($"{label}.{name}: required; a point such as \"12'6,30'\" or [150, 360].");
                return null;
            }

            return Point(node, $"{label}.{name}", previous, earlierFailed);
        }

        public IReadOnlyList<DrawPoint>? PointList(JsonObject item, string name, string label, int minimum)
        {
            if (item[name] is not JsonArray array)
            {
                problems.Add($"{label}.{name}: required; an array of {minimum} or more points such as [\"0,0\", \"@10',0\", \"@0,8'\"].");
                return null;
            }

            if (array.Count < minimum || array.Count > DrawEntitiesTool.MaxPoints)
            {
                problems.Add($"{label}.{name}: needs {minimum}-{DrawEntitiesTool.MaxPoints} points, got {array.Count}.");
                return null;
            }

            var points = new List<DrawPoint>(array.Count);
            DrawPoint? previous = null;
            var ok = true;
            for (var i = 0; i < array.Count; i++)
            {
                var point = Point(array[i], string.Create(CultureInfo.InvariantCulture, $"{label}.{name}[{i}]"), previous, earlierFailed: !ok);
                if (point is { } p)
                {
                    points.Add(p);
                    previous = p;
                }
                else
                {
                    ok = false;
                    previous = null;
                }
            }

            return ok ? points : null;
        }

        public DrawPoint? Point(JsonNode? node, string path, DrawPoint? previous, bool earlierFailed = false)
        {
            if (node is JsonArray pair)
            {
                if (pair.Count != 2)
                {
                    problems.Add($"{path}: [x, y] needs exactly two values, got {pair.Count}.");
                    return null;
                }

                var x = ParseLength(pair[0], units, out var xError);
                var y = ParseLength(pair[1], units, out var yError);
                if (x is null || y is null)
                {
                    problems.Add($"{path}: {(x is null ? "x " + xError : "y " + yError)}.");
                    return null;
                }

                return new DrawPoint(x.Value + origin.X, y.Value + origin.Y);
            }

            if (CopilotJson.TryGetString(node) is not { } raw)
            {
                problems.Add($"{path}: must be \"x,y\" text such as \"12'6,30'\" or [x, y], got {CopilotJson.KindName(node)}.");
                return null;
            }

            var text = raw.Trim();
            var relative = text.StartsWith('@');
            if (relative)
            {
                text = text[1..].TrimStart();
                if (previous is null)
                {
                    if (earlierFailed)
                    {
                        return null;
                    }

                    problems.Add($"{path}: '{Shorten(raw)}' is relative (@) but there is no earlier point in this item to start from; give an absolute \"x,y\".");
                    return null;
                }
            }

            double dx;
            double dy;
            var polar = text.IndexOf('<', StringComparison.Ordinal);
            if (polar >= 0)
            {
                var distance = ParseLengthText(text[..polar], units, out var distanceError);
                var angle = ParseAngle(JsonValue.Create(text[(polar + 1)..]), out var angleError);
                if (distance is null || angle is null)
                {
                    problems.Add($"{path}: '{Shorten(raw)}' is not a polar point ({(distance is null ? "distance " + distanceError : "angle " + angleError)}); write \"@distance<angle\" such as \"@12'<90\".");
                    return null;
                }

                var radians = angle.Value * Math.PI / 180;
                dx = distance.Value * Math.Cos(radians);
                dy = distance.Value * Math.Sin(radians);
                if (Math.Abs(dx) < 1e-12)
                {
                    dx = 0;
                }

                if (Math.Abs(dy) < 1e-12)
                {
                    dy = 0;
                }
            }
            else
            {
                var parts = text.Split(',');
                if (parts.Length != 2)
                {
                    var hint = parts.Length == 3 ? " (2D points only: leave out z)" : string.Empty;
                    problems.Add($"{path}: '{Shorten(raw)}' is not a point{hint}; write \"x,y\" without spaces such as \"12'6,30'\", \"@10',0\" or \"@12'<90\".");
                    return null;
                }

                var x = ParseLengthText(parts[0], units, out var xError);
                var y = ParseLengthText(parts[1], units, out var yError);
                if (x is null || y is null)
                {
                    problems.Add($"{path}: '{Shorten(raw)}': {(x is null ? "x " + xError : "y " + yError)}.");
                    return null;
                }

                dx = x.Value;
                dy = y.Value;
            }

            var basePoint = relative ? previous!.Value : origin;
            return basePoint.Offset(dx, dy);
        }

        public double? RequiredLength(JsonObject item, string name, string label)
        {
            if (!item.ContainsKey(name))
            {
                problems.Add($"{label}.{name}: required; a length such as 18 or \"1'6\".");
                return null;
            }

            return OptionalLength(item, name, label, minimum: 0, allowZero: false);
        }

        public double? OptionalLength(JsonObject item, string name, string label, double minimum, bool allowZero)
        {
            if (item[name] is not { } node)
            {
                return null;
            }

            var value = ParseLength(node, units, out var error);
            if (value is null)
            {
                problems.Add($"{label}.{name}: {error}.");
                return null;
            }

            if (value < minimum || (!allowZero && value <= 0))
            {
                problems.Add($"{label}.{name}: must be {(allowZero ? "0 or more" : "more than 0")}, got {value.Value.ToString(CultureInfo.InvariantCulture)}.");
                return null;
            }

            return value;
        }

        public double? RequiredAngle(JsonObject item, string name, string label)
        {
            if (!item.ContainsKey(name))
            {
                problems.Add($"{label}.{name}: required; degrees counter-clockwise from +X (0 = east, 90 = north).");
                return null;
            }

            return OptionalAngle(item, name, label);
        }

        public double? OptionalAngle(JsonObject item, string name, string label)
        {
            if (item[name] is not { } node)
            {
                return null;
            }

            var value = ParseAngle(node, out var error);
            if (value is null)
            {
                problems.Add($"{label}.{name}: {error}.");
            }

            return value;
        }

        public double? OptionalNumber(JsonObject item, string name, string label, bool positive)
        {
            if (item[name] is not { } node)
            {
                return null;
            }

            double? value = CopilotJson.TryGetDouble(node, out var number) ? number
                : CopilotJson.TryGetString(node) is { } text && double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed
                : null;
            if (value is not { } v || !double.IsFinite(v) || Math.Abs(v) > 1e6 || (positive && v <= 0))
            {
                problems.Add($"{label}.{name}: must be a {(positive ? "positive " : string.Empty)}number such as 1 or 24.");
                return null;
            }

            return v;
        }

        public bool? Flag(JsonObject item, string name, string label)
        {
            if (item[name] is not { } node)
            {
                return null;
            }

            if (CopilotJson.TryGetBool(node, out var value))
            {
                return value;
            }

            problems.Add($"{label}.{name}: must be true or false.");
            return null;
        }
    }
}
