using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;

namespace RevitCopilot.Plugin.Tools.Inspect;

/// <summary>
/// Finds views and levels the AI names: "active", an element id, a name (case-insensitive) or "Floor Plan: Level 1"
/// (view type + name, as the Project Browser shows it); sheets also by number ("A101"). API context only.
/// </summary>
public static class InspectLookup
{
    /// <summary>
    /// The chat's model: the drawing <paramref name="drawingId"/> (read from <see cref="RevitDispatcher.ExpectedDrawingId"/>
    /// on the calling thread, before posting: dispatcher items do not carry the caller's async-local values) or, when
    /// null, the active model. API context only.
    /// </summary>
    /// <exception cref="ToolException">The chat's model was closed, or no model is open.</exception>
    public static Document ChatDocument(UIApplication app, string? drawingId)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (drawingId is not null)
        {
            return DrawingDirectory.Find(app, drawingId)
                ?? throw new ToolException("The Revit model this chat works on was closed. Tell the user; they can reopen it and start a new chat tab on it.");
        }

        return RevitDispatcher.RequireDocument(app);
    }

    /// <summary>
    /// The view named by <paramref name="spec"/> in <paramref name="document"/>; null or "active" = the model's active view.
    /// </summary>
    /// <exception cref="DrawingNotActiveException">"active" was asked while another model is the active one.</exception>
    /// <exception cref="ToolException">No such view.</exception>
    public static View FindView(UIApplication app, Document document, JsonNode? spec, bool allowTemplates = false)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(document);
        string? text = null;
        if (spec is JsonValue value && value.TryGetValue<string>(out var s))
        {
            text = s.Trim();
        }

        if (spec is null || (text is not null && (text.Length == 0 || string.Equals(text, "active", StringComparison.OrdinalIgnoreCase))))
        {
            return ActiveView(app, document);
        }

        // A number that is the id of something else may still be a sheet number ("101") or a view name ("1"): keep the
        // id problem and say it only when no name matches either.
        string? idProblem = null;
        if (RevitIds.TryParse(spec, out var id) && document.GetElement(id) is { } byId)
        {
            if (byId is View found && (allowTemplates || !found.IsTemplate))
            {
                return found;
            }

            idProblem = $"Element {id.Value} is not a view{(byId is View ? " (it is a view template)" : string.Empty)}. Call list_views for view names and ids.";
        }

        text ??= spec.ToJsonString();
        var views = new FilteredElementCollector(document).OfClass(typeof(View)).Cast<View>()
            .Where(v => allowTemplates || !v.IsTemplate)
            .ToList();

        // "Floor Plan: Level 1" (type label as in the Project Browser) or "Sheet: A101".
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon > 0)
        {
            var kind = Normalize(text[..colon]);
            var name = text[(colon + 1)..].Trim();
            if (kind == "sheet" && views.OfType<ViewSheet>().FirstOrDefault(v =>
                    string.Equals(v.SheetNumber, name, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(v.SheetNumber + " - " + v.Name, name, StringComparison.OrdinalIgnoreCase)) is { } numbered)
            {
                return numbered;
            }

            var typed = views.Where(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase) && Normalize(KindLabel(v)) == kind).ToList();
            if (typed.Count >= 1)
            {
                return typed[0];
            }
        }

        var exact = views.Where(v => string.Equals(v.Name, text, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1)
        {
            return exact[0];
        }

        if (exact.Count > 1)
        {
            // "Level 1" is both a floor plan and a ceiling plan: the floor plan is meant unless said otherwise.
            return exact.OrderBy(v => Preference(v.ViewType)).First();
        }

        var sheet = views.OfType<ViewSheet>().FirstOrDefault(v =>
            string.Equals(v.SheetNumber, text, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(v.SheetNumber + " - " + v.Name, text, StringComparison.OrdinalIgnoreCase));
        if (sheet is not null)
        {
            return sheet;
        }

        var partial = views.Where(v => v.Name.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
        if (partial.Count == 1)
        {
            return partial[0];
        }

        if (idProblem is not null)
        {
            throw new ToolException(idProblem);
        }

        var examples = (partial.Count > 1 ? partial : views.Where(v => v is not ViewSheet && v.ViewType != ViewType.ProjectBrowser && v.ViewType != ViewType.SystemBrowser))
            .Take(12)
            .Select(v => $"\"{KindLabel(v)}: {v.Name}\"");
        throw new ToolException(partial.Count > 1
            ? $"'{text}' matches {partial.Count} views; name one exactly, e.g. {string.Join(", ", examples)}."
            : $"No view named '{text}'. Views: {string.Join(", ", examples)}. Call list_views for all names and ids.");
    }

    /// <summary>The active view of <paramref name="document"/> (the view on screen when it is the active model).</summary>
    /// <exception cref="DrawingNotActiveException">Another model is active (the pipe handler then switches models).</exception>
    public static View ActiveView(UIApplication app, Document document)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(document);
        if (app.ActiveUIDocument is { } active && active.Document.Equals(document))
        {
            return active.ActiveView ?? throw new ToolException("Revit has no active view right now. Ask the user to open a view (for example a floor plan), or name a view.");
        }

        throw new DrawingNotActiveException(
            $"'{DrawingDirectory.Title(document)}' (this chat's model) is not the active model in Revit, so it has no view on screen. Name a view (list_views), or ask the user to switch to that model.");
    }

    /// <summary>The level named by <paramref name="spec"/> (name, case-insensitive, or id).</summary>
    /// <exception cref="ToolException">No such level (the message lists the levels).</exception>
    public static Level FindLevel(Document document, JsonNode? spec)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (RevitIds.TryParse(spec, out var id) && document.GetElement(id) is Level byId)
        {
            return byId;
        }

        var text = (spec is JsonValue value && value.TryGetValue<string>(out var s) ? s : spec?.ToJsonString() ?? string.Empty).Trim();
        var levels = Levels(document);
        var match = levels.FirstOrDefault(l => string.Equals(l.Name, text, StringComparison.OrdinalIgnoreCase))
            ?? levels.SingleOrDefaultSafe(l => l.Name.Contains(text, StringComparison.OrdinalIgnoreCase));
        return match ?? throw new ToolException(levels.Count == 0
            ? "This model has no levels."
            : $"No level named '{text}'. Levels: {string.Join(", ", levels.Select(l => $"\"{l.Name}\" ({RevitUnits.FeetInchText(l.Elevation)})"))}.");
    }

    /// <summary>All levels sorted by elevation.</summary>
    public static IReadOnlyList<Level> Levels(Document document) =>
        [.. new FilteredElementCollector(document).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>The Project Browser label of a view's kind ("Floor Plan", "Ceiling Plan", "3D View", "Sheet" ...).</summary>
    public static string KindLabel(View view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return view.ViewType switch
        {
            ViewType.FloorPlan => "Floor Plan",
            ViewType.CeilingPlan => "Ceiling Plan",
            ViewType.EngineeringPlan => "Structural Plan",
            ViewType.AreaPlan => "Area Plan",
            ViewType.Elevation => "Elevation",
            ViewType.Section => "Section",
            ViewType.Detail => "Detail View",
            ViewType.ThreeD => "3D View",
            ViewType.DraftingView => "Drafting View",
            ViewType.Legend => "Legend",
            ViewType.Schedule or ViewType.ColumnSchedule or ViewType.PanelSchedule => "Schedule",
            ViewType.DrawingSheet => "Sheet",
            ViewType.Walkthrough => "Walkthrough",
            ViewType.Rendering => "Rendering",
            _ => view.ViewType.ToString(),
        };
    }

    /// <summary>The snake_case kind used by list_views ("floor_plan", "3d", "sheet" ...).</summary>
    public static string KindKey(ViewType type) => type switch
    {
        ViewType.FloorPlan => "floor_plan",
        ViewType.CeilingPlan => "ceiling_plan",
        ViewType.EngineeringPlan => "structural_plan",
        ViewType.AreaPlan => "area_plan",
        ViewType.Elevation => "elevation",
        ViewType.Section => "section",
        ViewType.Detail => "detail",
        ViewType.ThreeD => "3d",
        ViewType.DraftingView => "drafting",
        ViewType.Legend => "legend",
        ViewType.Schedule or ViewType.ColumnSchedule or ViewType.PanelSchedule => "schedule",
        ViewType.DrawingSheet => "sheet",
        ViewType.Walkthrough => "walkthrough",
        ViewType.Rendering => "rendering",
        _ => "other",
    };

    private static int Preference(ViewType type) => type switch
    {
        ViewType.FloorPlan => 0,
        ViewType.DrawingSheet => 1,
        ViewType.ThreeD => 2,
        ViewType.Elevation => 3,
        ViewType.Section => 4,
        ViewType.CeilingPlan => 5,
        _ => 9,
    };

    private static string Normalize(string text) =>
        new string([.. text.Where(char.IsLetterOrDigit)]).ToLowerInvariant();

    private static T? SingleOrDefaultSafe<T>(this IEnumerable<T> items, Func<T, bool> predicate)
        where T : class
    {
        T? found = null;
        foreach (var item in items)
        {
            if (!predicate(item))
            {
                continue;
            }

            if (found is not null)
            {
                return null;
            }

            found = item;
        }

        return found;
    }
}
