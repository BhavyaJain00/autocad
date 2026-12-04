using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitCopilot.Core.Json;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;

namespace RevitCopilot.Plugin.Tools.Edit;

/// <summary>
/// Shared helpers of the Edit and Recovery tools: the chat's model (resolved explicitly from the chat's drawing id, which
/// is captured on the calling thread), one-undo-step writes on it, element and type lookups by name or id, and short
/// element descriptions for results.
/// </summary>
internal static class EditSupport
{
    /// <summary>
    /// The chat's model for the current call: the drawing <paramref name="drawingId"/> (captured from
    /// <see cref="RevitDispatcher.ExpectedDrawingId"/> before posting) or, when null, the active one. API context only.
    /// </summary>
    /// <exception cref="ToolException">The chat's model was closed, or no model is open.</exception>
    public static Document Resolve(UIApplication app, string? drawingId)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (drawingId is not null)
        {
            return DrawingDirectory.Find(app, drawingId)
                ?? throw new ToolException("The Revit model this chat works on was closed, so nothing was done. Tell the user; they can reopen it and start a new chat tab on it.");
        }

        return RevitDispatcher.RequireDocument(app);
    }

    /// <summary>Reads the chat's model in the API context.</summary>
    public static Task<T> ReadAsync<T>(ToolContext context, Func<UIApplication, Document, T> read, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var drawingId = RevitDispatcher.ExpectedDrawingId;
        return context.InvokeAsync(app => read(app, Resolve(app, drawingId)), cancellationToken);
    }

    /// <summary>
    /// Changes the chat's model as ONE undo step "AI Copilot: <paramref name="title"/>" (all or nothing; Watch-mode pause
    /// set from the panel). Revit API errors inside <paramref name="write"/> roll everything back.
    /// </summary>
    public static Task<T> WriteAsync<T>(ToolContext context, string title, Func<WriteScope, T> write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var drawingId = RevitDispatcher.ExpectedDrawingId;
        return context.InvokeAsync(
            app => RevitDispatcher.RunWrite(
                app,
                Resolve(app, drawingId),
                title,
                scope =>
                {
                    scope.StepPause = ToolContext.StepPause;
                    return write(scope);
                },
                cancellationToken),
            cancellationToken);
    }

    /// <summary>The title argument, or <paramref name="fallback"/>.</summary>
    public static string Title(JsonObject arguments, string fallback)
    {
        var text = CopilotJson.TryGetString(arguments["title"]);
        return string.IsNullOrWhiteSpace(text) ? fallback : text.Trim();
    }

    /// <summary>Parses and checks element ids (duplicates dropped). API context.</summary>
    /// <exception cref="ToolException">An id is not a number or no element has it.</exception>
    public static List<Element> Elements(Document document, JsonNode? node, string what)
    {
        if (node is not JsonArray array || array.Count == 0)
        {
            throw new ToolException($"{what}: give at least one element id (numbers like 312456 from list_elements or earlier results).");
        }

        var result = new List<Element>();
        var seen = new HashSet<long>();
        var missing = new List<string>();
        for (var i = 0; i < array.Count; i++)
        {
            if (!RevitIds.TryParse(array[i], out var id))
            {
                throw new ToolException($"{what}[{i}]: '{array[i]?.ToJsonString()}' is not an element id. Ids are numbers like 312456.");
            }

            if (!seen.Add(id.Value))
            {
                continue;
            }

            if (document.GetElement(id) is { } element)
            {
                result.Add(element);
            }
            else
            {
                missing.Add(RevitIds.Text(id));
            }
        }

        if (missing.Count > 0)
        {
            throw new ToolException($"{what}: no element with id {string.Join(", ", missing)} exists in this model (deleted or undone?). Use list_elements to find current ids. Nothing was changed.");
        }

        return result;
    }

    /// <summary>Ids as a list for the Revit API.</summary>
    public static List<ElementId> Ids(IEnumerable<Element> elements) => [.. elements.Select(e => e.Id)];

    /// <summary>The category name of an element ("Walls"), or its class name.</summary>
    public static string CategoryName(Element element)
    {
        try
        {
            return element.Category?.Name ?? element.GetType().Name;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return element.GetType().Name;
        }
    }

    /// <summary>"Family: Type" for a type (just the name when it has no family name).</summary>
    public static string TypeLabel(ElementType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var family = SafeFamilyName(type);
        return string.IsNullOrEmpty(family) ? type.Name : family + ": " + type.Name;
    }

    /// <summary>The type label of an element ("Basic Wall: Generic - 9\""), or null when it has no type.</summary>
    public static string? TypeLabelOf(Element element)
    {
        if (element is ElementType own)
        {
            return TypeLabel(own);
        }

        var typeId = element.GetTypeId();
        return typeId != ElementId.InvalidElementId && element.Document.GetElement(typeId) is ElementType type ? TypeLabel(type) : null;
    }

    /// <summary>A short description: "Walls 'Basic Wall: Generic - 9\"' (312456)".</summary>
    public static string Describe(Element element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var type = TypeLabelOf(element);
        var name = type ?? element.Name;
        return string.IsNullOrWhiteSpace(name)
            ? $"{CategoryName(element)} ({RevitIds.Text(element.Id)})"
            : $"{CategoryName(element)} '{name}' ({RevitIds.Text(element.Id)})";
    }

    /// <summary>A compact JSON summary for results: {id, category, type?, name?}.</summary>
    public static JsonObject Summary(Element element)
    {
        var node = new JsonObject
        {
            ["id"] = RevitIds.Text(element.Id),
            ["category"] = CategoryName(element),
        };
        if (TypeLabelOf(element) is { } type)
        {
            node["type"] = type;
        }
        else if (!string.IsNullOrWhiteSpace(element.Name))
        {
            node["name"] = element.Name;
        }

        return node;
    }

    /// <summary>True when <paramref name="text"/> names <paramref name="element"/>: its name, or "Family: Type" for types (case-insensitive).</summary>
    public static bool NameMatches(Element element, string text)
    {
        var wanted = Normalize(text);
        if (wanted.Length == 0)
        {
            return false;
        }

        if (string.Equals(Normalize(element.Name), wanted, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return element is ElementType type && string.Equals(Normalize(TypeLabel(type)), wanted, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Finds one element among <paramref name="candidates"/> by id (number or digits) or by name (see
    /// <see cref="NameMatches"/>); a unique "contains" match is accepted when there is no exact one. Null when not found.
    /// </summary>
    public static T? FindByNameOrId<T>(IEnumerable<T> candidates, JsonNode? node)
        where T : Element
    {
        var list = candidates as IList<T> ?? [.. candidates];
        if (RevitIds.TryParse(node, out var id))
        {
            var byId = list.FirstOrDefault(c => c.Id == id);
            if (byId is not null)
            {
                return byId;
            }
        }

        var text = CopilotJson.TryGetString(node);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var exact = list.FirstOrDefault(c => NameMatches(c, text));
        if (exact is not null)
        {
            return exact;
        }

        var wanted = Normalize(text);
        var partial = list.Where(c => Normalize(c is ElementType t ? TypeLabel(t) : c.Name).Contains(wanted, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        return partial.Count == 1 ? partial[0] : null;
    }

    /// <summary>A material by name (case-insensitive; a unique partial match counts), or null.</summary>
    public static Material? FindMaterial(Document document, string name) =>
        FindByNameOrId(new FilteredElementCollector(document).OfClass(typeof(Material)).Cast<Material>(), JsonValue.Create(name));

    /// <summary>Up to <paramref name="max"/> labels for an error message ("A, B, C ... (12 more)").</summary>
    public static string ListForMessage(IEnumerable<string> labels, int max = 12)
    {
        var all = labels.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (all.Count == 0)
        {
            return "none";
        }

        var shown = string.Join(", ", all.Take(max).Select(l => "'" + l + "'"));
        return all.Count > max ? shown + string.Create(CultureInfo.InvariantCulture, $" ... ({all.Count - max} more)") : shown;
    }

    /// <summary>The ids of elements as longs (results).</summary>
    public static List<long> Longs(IEnumerable<ElementId> ids) => [.. ids.Select(id => id.Value)];

    /// <summary>Text of a node for messages.</summary>
    public static string Show(JsonNode? node) => CopilotJson.TryGetString(node) ?? node?.ToJsonString() ?? "null";

    private static string Normalize(string? text) =>
        string.Join(' ', (text ?? string.Empty).Replace(" : ", ": ", StringComparison.Ordinal).Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static string? SafeFamilyName(ElementType type)
    {
        try
        {
            return type.FamilyName;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }
}
