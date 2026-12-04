using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;

namespace RevitCopilot.Plugin.Tools.Edit;

/// <summary>
/// The body of delete_elements: describes the elements (and what depends on them) before deleting, deletes them in one
/// <c>Document.Delete</c>, and reports everything Revit deleted, grouped by category. Ids that do not exist or that Revit
/// does not allow to delete are skipped and reported. API context only, inside one write.
/// </summary>
internal static class Deleter
{
    /// <summary>Most ids per call.</summary>
    public const int MaxIds = 500;

    private const int MaxListedIds = 60;

    /// <summary>What was deleted.</summary>
    /// <param name="Deleted">Every id Revit deleted (the requested ones and their dependents).</param>
    /// <param name="Data">The result data.</param>
    /// <param name="Message">One-line summary.</param>
    /// <param name="Notes">Skipped ids.</param>
    public sealed record Outcome(IReadOnlyList<long> Deleted, JsonObject Data, string Message, IReadOnlyList<string> Notes);

    /// <summary>Deletes the elements of <paramref name="ids"/> (pinned ones only with <paramref name="includePinned"/>).</summary>
    /// <exception cref="ToolException">None of them can be deleted.</exception>
    public static Outcome Run(WriteScope scope, JsonArray ids, bool includePinned = false)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(ids);
        var document = scope.Document;
        var requested = new List<Element>();
        var notes = new List<string>();
        var missing = new List<string>();
        var refused = new List<string>();
        var pinned = new List<string>();
        var seen = new HashSet<long>();
        for (var i = 0; i < ids.Count; i++)
        {
            if (!RevitIds.TryParse(ids[i], out var id))
            {
                throw new ToolException($"ids[{i}]: '{ids[i]?.ToJsonString()}' is not an element id (numbers like 312456).");
            }

            if (!seen.Add(id.Value))
            {
                continue;
            }

            var element = document.GetElement(id);
            if (element is null)
            {
                missing.Add(RevitIds.Text(id));
            }
            else if (!DocumentValidation.CanDeleteElement(document, id))
            {
                refused.Add(EditSupport.Describe(element));
            }
            else if (element.Pinned && !includePinned)
            {
                // Document.Delete deletes pinned elements without a warning: refuse them as modify_elements does.
                pinned.Add(EditSupport.Describe(element));
            }
            else
            {
                requested.Add(element);
            }
        }

        if (missing.Count > 0)
        {
            notes.Add($"Skipped id(s) that do not exist (already deleted or undone?): {string.Join(", ", missing)}.");
        }

        if (refused.Count > 0)
        {
            notes.Add($"Revit does not allow deleting {string.Join(", ", refused)} (e.g. the last level, the active view, or an element Revit needs).");
        }

        if (pinned.Count > 0)
        {
            notes.Add($"Not deleted: {string.Join(", ", pinned)} {(pinned.Count == 1 ? "is" : "are")} pinned in Revit. Ask the user whether to delete {(pinned.Count == 1 ? "it" : "them")} anyway (then call again with includePinned: true); do not unpin yourself.");
        }

        if (requested.Count == 0)
        {
            throw new ToolException("Nothing was deleted: " + string.Join(" ", notes));
        }

        // Describe now: after the delete the elements (and their dependents) are gone.
        var known = new Dictionary<long, (string Category, string Label)>();
        foreach (var element in requested)
        {
            known[element.Id.Value] = (EditSupport.CategoryName(element), EditSupport.Describe(element));
        }

        foreach (var element in requested)
        {
            try
            {
                foreach (var dependentId in element.GetDependentElements(null))
                {
                    if (!known.ContainsKey(dependentId.Value) && document.GetElement(dependentId) is { } dependent)
                    {
                        known[dependentId.Value] = (EditSupport.CategoryName(dependent), EditSupport.Describe(dependent));
                    }
                }
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // Dependents are only for the report.
            }
        }

        // Everything read from the requested elements is read now: once deleted, touching them throws.
        var described = requested.Select(EditSupport.Summary).ToList();
        var labels = requested.Select(e => known[e.Id.Value].Label).ToList();
        var requestedIds = requested.Select(e => e.Id.Value).ToHashSet();
        var toDelete = EditSupport.Ids(requested);
        ICollection<ElementId> deleted;
        try
        {
            deleted = document.Delete(toDelete) ?? [];
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            throw new ToolException($"Revit refused to delete these elements: {ex.Message} Nothing was deleted.");
        }

        var deletedIds = deleted.Select(id => id.Value).ToList();
        var also = deletedIds.Where(id => !requestedIds.Contains(id)).ToList();
        var byCategory = new JsonObject();
        foreach (var group in also
            .Select(id => known.TryGetValue(id, out var info) ? info.Category : "other (internal)")
            .GroupBy(c => c)
            .OrderByDescending(g => g.Count()))
        {
            byCategory[group.Key] = group.Count();
        }

        var visibleAlso = also.Where(known.ContainsKey).Select(id => known[id].Label).ToList();
        var data = new JsonObject
        {
            ["deleted"] = new JsonArray([.. described.Select(d => (JsonNode)d)]),
            ["alsoDeletedCount"] = also.Count,
            ["alsoDeletedByCategory"] = byCategory,
            ["alsoDeleted"] = new JsonArray([.. visibleAlso.Take(MaxListedIds).Select(l => (JsonNode)l)]),
        };
        var message = string.Create(CultureInfo.InvariantCulture, $"Deleted {labels.Count} element(s): {string.Join(", ", labels.Take(8))}{(labels.Count > 8 ? ", ..." : string.Empty)}.");
        if (visibleAlso.Count > 0)
        {
            var groups = byCategory.Where(p => !p.Key.StartsWith("other", StringComparison.Ordinal)).Select(p => $"{p.Value} {p.Key}");
            message += $" Revit also deleted what depended on them: {string.Join(", ", groups)}.";
        }

        return new Outcome(deletedIds, data, message, notes);
    }
}
