using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using RevitCopilot.Core.Drafting;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.Plugin.Tools.Views;

/// <summary>
/// Pure text helpers of the views and sheets tools: drawing scales ("1/4\" = 1'-0\"" &lt;-&gt; 48), view names (Revit's
/// forbidden characters, unique names), floor names ("Level 1" -&gt; "GROUND FLOOR") and small JSON helpers. No Revit API.
/// </summary>
public static class ViewText
{
    /// <summary>Characters Revit refuses in view and sheet names.</summary>
    private const string InvalidNameChars = "\\:{}[]|;<>?`~";

    /// <summary>The scales offered in descriptions and error messages.</summary>
    public const string ScaleExamples = "\"1/4\\\" = 1'-0\\\"\" (48), \"1/8\\\"\" (96), \"3/16\\\"\" (64), \"1/2\\\"\" (24), \"1/16\\\"\" (192), \"1:100\", or a number like 48";

    /// <summary>Standard imperial scales (ratio), largest drawing first: 1/2", 3/8", 1/4", 3/16", 1/8", 3/32", 1/16", 1/32".</summary>
    public static IReadOnlyList<int> ImperialRatios { get; } = [24, 32, 48, 64, 96, 128, 192, 384];

    /// <summary>
    /// Reads a drawing scale: a number (the ratio, 48), "1:100", "1/4\" = 1'-0\"", "1/4\"", "1/8", "3/16 inch", "1\" = 10'-0\"".
    /// </summary>
    /// <returns>The ratio (model / paper), or null when the text is not a scale.</returns>
    public static int? TryParseScale(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var t = text.Trim();
        if (t.StartsWith("scale", StringComparison.OrdinalIgnoreCase))
        {
            t = t[5..].Trim().TrimStart(':').Trim();
        }

        t = t.Replace("inches", "\"", StringComparison.OrdinalIgnoreCase)
            .Replace("inch", "\"", StringComparison.OrdinalIgnoreCase)
            .Replace("in.", "\"", StringComparison.OrdinalIgnoreCase)
            .Replace("”", "\"", StringComparison.Ordinal)
            .Replace("’", "'", StringComparison.Ordinal)
            .Trim();

        double ratio;
        var colon = t.IndexOf(':', StringComparison.Ordinal);
        if (colon > 0)
        {
            if (!double.TryParse(t[..colon].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var a) ||
                !double.TryParse(t[(colon + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var b) || a <= 0)
            {
                return null;
            }

            ratio = b / a;
        }
        else
        {
            var equals = t.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0)
            {
                if (!FeetInches.TryParse(t[..equals].Trim(), out var paper) || !FeetInches.TryParse(t[(equals + 1)..].Trim(), out var model) || paper <= 0)
                {
                    return null;
                }

                ratio = model / paper;
            }
            else if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var plain))
            {
                ratio = plain;
            }
            else if (FeetInches.TryParse(t, out var inches) && inches > 0)
            {
                ratio = 12.0 / inches;
            }
            else
            {
                return null;
            }
        }

        if (double.IsNaN(ratio) || ratio < 1 || ratio > 24000)
        {
            return null;
        }

        return (int)Math.Round(ratio);
    }

    /// <summary>Reads a scale argument (JSON number or text), or throws a <see cref="ToolException"/> with examples.</summary>
    public static int ParseScale(JsonNode? node, string what)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<double>(out var number) && number >= 1 && number <= 24000)
            {
                return (int)Math.Round(number);
            }

            if (value.TryGetValue<string>(out var text) && TryParseScale(text) is { } ratio)
            {
                return ratio;
            }
        }

        throw new ToolException($"{what}: '{node?.ToJsonString()}' is not a drawing scale. Use {ScaleExamples}.");
    }

    /// <summary>
    /// The scale as architects write it: 48 -&gt; "1/4\" = 1'-0\"", 96 -&gt; "1/8\" = 1'-0\"", 12 -&gt; "1\" = 1'-0\"", 100 -&gt; "1:100".
    /// </summary>
    public static string ScaleText(int ratio)
    {
        if (ratio <= 0)
        {
            return "-";
        }

        var inches = 12.0 / ratio;
        var sixtyFourths = inches * 64;
        if (Math.Abs(sixtyFourths - Math.Round(sixtyFourths)) < 1e-9 && inches < 12)
        {
            var text = FeetInches.FormatForInput(inches, 64).TrimEnd('"').Replace('-', ' ');
            return text + "\" = 1'-0\"";
        }

        return "1:" + ratio.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The next smaller standard imperial scale (larger ratio) than <paramref name="ratio"/>, or null.</summary>
    public static int? SmallerScale(int ratio)
    {
        foreach (var r in ImperialRatios)
        {
            if (r > ratio)
            {
                return r;
            }
        }

        return null;
    }

    /// <summary>A name Revit accepts for a view or sheet: forbidden characters become '-', spaces collapsed, at most 200 chars.</summary>
    public static string CleanName(string? name, string fallback = "View")
    {
        var builder = new StringBuilder();
        foreach (var ch in (name ?? string.Empty).Trim())
        {
            builder.Append(InvalidNameChars.Contains(ch, StringComparison.Ordinal) || char.IsControl(ch) ? '-' : ch);
        }

        var cleaned = string.Join(' ', builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (cleaned.Length > 200)
        {
            cleaned = cleaned[..200].TrimEnd();
        }

        return cleaned.Length == 0 ? fallback : cleaned;
    }

    /// <summary><paramref name="name"/>, or "name (2)", "name (3)" ... when <paramref name="taken"/> holds it (any case).</summary>
    public static string Unique(string name, ICollection<string> taken)
    {
        ArgumentNullException.ThrowIfNull(taken);
        if (!taken.Contains(name))
        {
            return name;
        }

        for (var n = 2; ; n++)
        {
            var candidate = string.Create(CultureInfo.InvariantCulture, $"{name} ({n})");
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>
    /// The floor name of a level for drawing titles: an explicit name ("Ground Floor", "Terrace", "Stilt") in capitals,
    /// otherwise by its order among the building levels: 0 -&gt; "GROUND FLOOR", 1 -&gt; "FIRST FLOOR", 2 -&gt; "SECOND FLOOR" ...;
    /// below ground "BASEMENT".
    /// </summary>
    /// <param name="levelName">The level's name ("Level 1").</param>
    /// <param name="floorIndex">0 for the ground level, 1 for the next one up ..., negative below ground.</param>
    public static string FloorName(string levelName, int floorIndex)
    {
        var upper = (levelName ?? string.Empty).Trim().ToUpperInvariant();
        foreach (var word in new[] { "GROUND", "FIRST", "SECOND", "THIRD", "FOURTH", "FIFTH", "TERRACE", "ROOF", "STILT", "BASEMENT", "MEZZANINE", "PLINTH", "PARAPET" })
        {
            if (upper.Contains(word, StringComparison.Ordinal))
            {
                return upper.Contains("FLOOR", StringComparison.Ordinal) || word is "TERRACE" or "ROOF" or "STILT" or "BASEMENT" or "MEZZANINE" or "PLINTH" or "PARAPET"
                    ? upper
                    : upper + " FLOOR";
            }
        }

        return floorIndex switch
        {
            < 0 => "BASEMENT",
            0 => "GROUND FLOOR",
            1 => "FIRST FLOOR",
            2 => "SECOND FLOOR",
            3 => "THIRD FLOOR",
            4 => "FOURTH FLOOR",
            5 => "FIFTH FLOOR",
            _ => upper,
        };
    }

    /// <summary>A JSON array of strings.</summary>
    public static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode)v)]);

    /// <summary>A JSON array of element ids as text.</summary>
    public static JsonArray Ids(IEnumerable<long> ids) => new([.. ids.Select(id => (JsonNode)id.ToString(CultureInfo.InvariantCulture))]);

    /// <summary>Inches (sheet) as short text: 10.5 -&gt; "10.5\"".</summary>
    public static string SheetInches(double feet) =>
        Math.Round(feet * 12, 2).ToString("0.##", CultureInfo.InvariantCulture) + "\"";
}
