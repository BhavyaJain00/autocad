using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Tools.Accuracy;

namespace RevitCopilot.Plugin.Tools.Services;

/// <summary>
/// Finds the view a services / presentation tool works on: an id, a view name ("GROUND FLOOR", "{3D}"), "Type: Name"
/// ("Floor Plan: GROUND FLOOR", "Ceiling Plan: GROUND FLOOR"), a sheet number ("A-101"), or by default the model's
/// active view. API context only.
/// </summary>
internal static class ServiceViews
{
    /// <summary>The view <paramref name="node"/> names, or the active view when it is null.</summary>
    /// <exception cref="ToolException">No such view, several views with that name, or no active view.</exception>
    public static View Resolve(Document document, JsonNode? node, string what = "view")
    {
        ArgumentNullException.ThrowIfNull(document);
        if (node is null)
        {
            View? active = null;
            try
            {
                active = document.ActiveView;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
            }

            return active ?? throw new ToolException($"This model has no active view in Revit; pass {what} (a view name such as \"GROUND FLOOR\" or \"{{3D}}\", or its id from list_views).");
        }

        if (RevitIds.TryParse(node, out var id))
        {
            if (document.GetElement(id) is View byId && !byId.IsTemplate)
            {
                return byId;
            }

            if (node is JsonValue number && number.TryGetValue<long>(out _))
            {
                throw new ToolException($"{what}: element {id.Value} is not a view of this model; use list_views for view names and ids.");
            }
        }

        var text = node is JsonValue value && value.TryGetValue<string>(out var s) ? s.Trim() : node.ToJsonString();
        var views = new FilteredElementCollector(document).OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate).ToList();
        var named = views.Where(v => string.Equals(v.Name, text, StringComparison.OrdinalIgnoreCase)).ToList();
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (named.Count == 0 && colon > 0)
        {
            var typeKey = ModelSnapshotReader.NameKey(text[..colon]);
            var name = text[(colon + 1)..].Trim();
            named = [.. views.Where(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase) &&
                (ModelSnapshotReader.NameKey(TypeLabel(v.ViewType)) == typeKey || ModelSnapshotReader.NameKey(v.ViewType.ToString()) == typeKey))];
        }

        if (named.Count == 0)
        {
            named = [.. views.OfType<ViewSheet>().Where(sheet => string.Equals(sheet.SheetNumber, text, StringComparison.OrdinalIgnoreCase)).Cast<View>()];
        }

        if (named.Count == 1)
        {
            return named[0];
        }

        if (named.Count > 1)
        {
            var floorPlans = named.Where(v => v.ViewType == ViewType.FloorPlan).ToList();
            if (floorPlans.Count == 1)
            {
                return floorPlans[0];
            }

            throw new ToolException($"Several views are named '{text}': {string.Join(", ", named.Take(8).Select(Describe))}. Pass the id, or \"Type: Name\" such as \"Ceiling Plan: {text}\".");
        }

        var close = views.Where(v => v.Name.Contains(text, StringComparison.OrdinalIgnoreCase)).Take(8).Select(Describe).ToList();
        throw new ToolException($"No view '{text}' in this model" +
            (close.Count > 0 ? $"; similar: {string.Join(", ", close)}." : "; use list_views for the view names."));
    }

    /// <summary>"Floor Plan: GROUND FLOOR (id 312456)".</summary>
    public static string Describe(View view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return $"{TypeLabel(view.ViewType)}: {view.Name} (id {RevitIds.Text(view.Id)})";
    }

    /// <summary>The view type as Revit's project browser shows it.</summary>
    public static string TypeLabel(ViewType type) => type switch
    {
        ViewType.FloorPlan => "Floor Plan",
        ViewType.CeilingPlan => "Ceiling Plan",
        ViewType.EngineeringPlan => "Structural Plan",
        ViewType.AreaPlan => "Area Plan",
        ViewType.ThreeD => "3D View",
        ViewType.Elevation => "Elevation",
        ViewType.Section => "Section",
        ViewType.Detail => "Detail View",
        ViewType.DraftingView => "Drafting View",
        ViewType.Legend => "Legend",
        ViewType.Schedule => "Schedule",
        ViewType.DrawingSheet => "Sheet",
        ViewType.Rendering => "Rendering",
        ViewType.Walkthrough => "Walkthrough",
        _ => type.ToString(),
    };

    /// <summary>The sheet <paramref name="view"/> is placed on, or null.</summary>
    public static ViewSheet? SheetOf(Document document, View view)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(view);
        var viewport = new FilteredElementCollector(document).OfClass(typeof(Viewport)).Cast<Viewport>().FirstOrDefault(v => v.ViewId == view.Id);
        return viewport is null ? null : document.GetElement(viewport.SheetId) as ViewSheet;
    }
}
