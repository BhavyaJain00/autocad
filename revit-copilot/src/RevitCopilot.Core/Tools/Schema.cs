using System.Text.Json.Nodes;

namespace RevitCopilot.Core.Tools;

/// <summary>One property of an object schema built with <see cref="Schema.Object(SchemaProperty[])"/>.</summary>
/// <param name="Name">Property name (snake_case).</param>
/// <param name="Definition">Property schema.</param>
/// <param name="Required">Whether the property must be present.</param>
public sealed record SchemaProperty(string Name, JsonObject Definition, bool Required);

/// <summary>
/// Small builder for strict JSON Schemas (only keywords <see cref="JsonSchemaValidator"/> understands).
/// Every call returns a NEW JsonObject, so results can be embedded freely.
/// <example>
/// <code>
/// InputSchema = Schema.Object(
///     Schema.Req("level", Schema.String("Level name, e.g. 'Level 1'.")),
///     Schema.Req("start", Schema.Point2D("Start point (project length units).")),
///     Schema.Opt("height", Schema.Length("Unconnected height.", minimum: 0)))
/// </code>
/// </example>
/// </summary>
public static class Schema
{
    /// <summary>A required property.</summary>
    public static SchemaProperty Req(string name, JsonObject definition) => new(name, definition, Required: true);

    /// <summary>An optional property.</summary>
    public static SchemaProperty Opt(string name, JsonObject definition) => new(name, definition, Required: false);

    /// <summary>Object schema with "additionalProperties": false.</summary>
    public static JsonObject Object(params SchemaProperty[] properties) => Object(description: null, properties);

    /// <summary>Object schema with a description and "additionalProperties": false.</summary>
    public static JsonObject Object(string? description, params SchemaProperty[] properties)
    {
        var props = new JsonObject();
        var required = new JsonArray();
        foreach (var property in properties)
        {
            props[property.Name] = property.Definition.Parent is null ? property.Definition : property.Definition.DeepClone();
            if (property.Required)
            {
                required.Add(property.Name);
            }
        }

        var schema = new JsonObject { ["type"] = "object" };
        AddDescription(schema, description);
        schema["properties"] = props;
        if (required.Count > 0)
        {
            schema["required"] = required;
        }

        schema["additionalProperties"] = false;
        return schema;
    }

    /// <summary>String schema, optionally restricted to <paramref name="enumValues"/>.</summary>
    public static JsonObject String(string description, IEnumerable<string>? enumValues = null, int? minLength = null, int? maxLength = null, string? pattern = null)
    {
        var schema = Typed("string", description);
        if (enumValues is not null)
        {
            var values = new JsonArray();
            foreach (var value in enumValues)
            {
                values.Add(value);
            }

            schema["enum"] = values;
        }

        if (minLength is not null)
        {
            schema["minLength"] = minLength;
        }

        if (maxLength is not null)
        {
            schema["maxLength"] = maxLength;
        }

        if (pattern is not null)
        {
            schema["pattern"] = pattern;
        }

        return schema;
    }

    /// <summary>Number schema with optional inclusive bounds.</summary>
    public static JsonObject Number(string description, double? minimum = null, double? maximum = null)
    {
        var schema = Typed("number", description);
        if (minimum is not null)
        {
            schema["minimum"] = minimum;
        }

        if (maximum is not null)
        {
            schema["maximum"] = maximum;
        }

        return schema;
    }

    /// <summary>Integer schema with optional inclusive bounds.</summary>
    public static JsonObject Integer(string description, long? minimum = null, long? maximum = null)
    {
        var schema = Typed("integer", description);
        if (minimum is not null)
        {
            schema["minimum"] = minimum;
        }

        if (maximum is not null)
        {
            schema["maximum"] = maximum;
        }

        return schema;
    }

    /// <summary>Boolean schema.</summary>
    public static JsonObject Boolean(string description) => Typed("boolean", description);

    /// <summary>
    /// A length as text with units or a number of inches: "12'6" / "12'-6\"" (feet-inches), "9" or 9 (inches), "3.5m",
    /// "350cm", "3500mm", "12.5ft". The add-in reads it with RevitUnits.ParseLength (result in feet).
    /// </summary>
    public static JsonObject Length(string description)
    {
        var schema = new JsonObject { ["type"] = new JsonArray("string", "number") };
        AddDescription(schema, description + " Length: \"12'6\" (feet-inches), \"9\" or 9 (inches), \"3.5m\", \"3500mm\".");
        return schema;
    }

    /// <summary>A point "x,y" or "x,y,z" with lengths as in <see cref="Length(string)"/> (x east, y north, z up), or [x, y, z?].</summary>
    public static JsonObject Point(string description)
    {
        var schema = new JsonObject { ["type"] = new JsonArray("string", "array") };
        AddDescription(schema, description + " Point \"x,y\" or \"x,y,z\", e.g. \"12'6,30'\" (feet-inches) or \"3500mm,0\".");
        return schema;
    }

    /// <summary>A Revit element id (number, or decimal text "312456").</summary>
    public static JsonObject ElementId(string description)
    {
        var schema = new JsonObject { ["type"] = new JsonArray("integer", "string") };
        AddDescription(schema, description + " Element id, e.g. 312456.");
        return schema;
    }

    /// <summary>An array of Revit element ids.</summary>
    public static JsonObject ElementIds(string description, int minItems = 1, int? maxItems = null) =>
        Array(description, ElementId("Element id."), minItems, maxItems);

    /// <summary>A type, level or view given by name (case-insensitive, "Family: Type" for family types) or id.</summary>
    public static JsonObject NameOrId(string description)
    {
        var schema = new JsonObject { ["type"] = new JsonArray("string", "integer") };
        AddDescription(schema, description + " Name (case-insensitive) or element id.");
        return schema;
    }

    /// <summary>Array schema.</summary>
    public static JsonObject Array(string description, JsonObject items, int? minItems = null, int? maxItems = null)
    {
        var schema = Typed("array", description);
        schema["items"] = items.Parent is null ? items : items.DeepClone();
        if (minItems is not null)
        {
            schema["minItems"] = minItems;
        }

        if (maxItems is not null)
        {
            schema["maxItems"] = maxItems;
        }

        return schema;
    }

    private static JsonObject Typed(string type, string description)
    {
        var schema = new JsonObject { ["type"] = type };
        AddDescription(schema, description);
        return schema;
    }

    private static void AddDescription(JsonObject schema, string? description)
    {
        if (!string.IsNullOrWhiteSpace(description))
        {
            schema["description"] = description;
        }
    }
}
