using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Interaction;
using RevitCopilot.Plugin.Revit;
using RevitCopilot.Plugin.Tools.Inspect;

namespace RevitCopilot.Plugin.Tools;

/// <summary>
/// Tools that involve the user's hands in Revit (Plugin/Interaction, <see cref="RevitDrawingInteraction"/>):
/// <list type="bullet">
/// <item>pick_point: asks the user to click one or more points in the active view (prompt in Revit's status bar and the panel).</item>
/// <item>get_selection: the elements the user selected (or selected last), with summaries.</item>
/// <item>select_elements: selects (highlights) elements by id so the user sees what the AI means.</item>
/// </list>
/// pick_point and select_elements have risk Write only so that they take a turn in Revit (one main thread) and run in the
/// chat's model once it is active; they never change the model (except the work plane a view without one gets for
/// picking, see <see cref="RevitDrawingInteraction"/>). Compile-verified only: nothing here has run inside Revit yet.
/// </summary>
public sealed partial class ToolRegistry
{
    /// <summary>Name of the point-picking tool.</summary>
    public const string PickPointTool = "pick_point";

    /// <summary>Name of the selection-reading tool.</summary>
    public const string GetSelectionTool = RevitToolNames.GetSelection;

    /// <summary>Name of the selecting / highlighting tool.</summary>
    public const string SelectElementsTool = "select_elements";

    private const int InteractionMaxElements = 500;

    private const int InteractionDefaultSummaries = 100;

    /// <summary>The interaction tools' definitions (pure; also used by tests).</summary>
    public static IReadOnlyList<ToolDefinition> InteractionDefinitions() =>
    [
        new()
        {
            Name = PickPointTool,
            Title = "Ask the user to click a point",
            Risk = ToolRisk.Write,
            Description =
                "Ask the USER to click one or more points in Revit's active view (of the chat's model) and wait for the clicks. " +
                "The prompt shows in Revit's status bar and the AI Copilot panel (\"Click where the kitchen should go\"). Use it " +
                "when a position is easier to show than to describe: where a room, door, stair or text should go, the corner to " +
                "start from. The user can use snaps (wall ends, midpoints, intersections). With count > 1 the user clicks up to " +
                "count points and presses Esc when done; Esc before the first click cancels. A view without a work plane gets one " +
                "at its level (a small undo step). Returns points in project coordinates, feet: {status, points:[{x, y, z?, " +
                "ftIn: \"(12'-6\", 30'-0\")\"}]}. Cancelled or timed out: ask in chat instead; do not call it again at once.",
            InputSchema = Schema.Object(
                Schema.Req("prompt", Schema.String("What the user should click, as a short instruction ('Click the corner where the kitchen starts').", minLength: 1, maxLength: 160)),
                Schema.Opt("count", Schema.Integer("Most points to collect (default 1). With more than 1 the user presses Esc when done.", 1, PickRequest.MaxPointsLimit)),
                Schema.Opt("timeoutSeconds", Schema.Integer("How long to wait for the clicks (default 120).", 5, PickRequest.MaxTimeoutSeconds))),
        },
        new()
        {
            Name = GetSelectionTool,
            Title = "Get the user's selection",
            Risk = ToolRisk.Read,
            Description =
                "The elements the user has selected in Revit (in the chat's model), or, when nothing is selected, the last " +
                "selection they made in it. Use it when the user says 'these', 'this wall', 'the selected doors'. Returns {source: " +
                "current|last|none, count, byCategory, byLevel, elements:[{id, category, type, level, key sizes in feet with " +
                "feet-inches, e.g. wall start/end/length/thickness, door width/height/sill, room name/number/area}]}. Use get_element " +
                "on an id for all parameters. A message from the panel may already list the selection as '[selected in Revit: ...]'.",
            InputSchema = Schema.Object(
                Schema.Opt("which", Schema.String("current = only what is selected now; last = the last selection; auto (default) = current, else last.", ["auto", "current", "last"])),
                Schema.Opt("limit", Schema.Integer($"Most elements to describe (default {InteractionDefaultSummaries}).", 1, InteractionMaxElements))),
        },
        new()
        {
            Name = SelectElementsTool,
            Title = "Select elements for the user",
            Risk = ToolRisk.Write,
            Description =
                "Select (highlight) elements by id in Revit, replacing the user's selection, so the user sees what you mean ('these " +
                "are the walls I will move'). It does not change the model. zoom = true also zooms the active view to them when " +
                "they are visible in it. Pass an empty list to clear the selection.",
            InputSchema = Schema.Object(
                Schema.Req("ids", Schema.ElementIds("Element ids from list_elements, get_selection or earlier results.", 0, InteractionMaxElements)),
                Schema.Opt("zoom", Schema.Boolean("Zoom the active view to the selected elements (default false)."))),
        },
    ];

    static partial void AddInteractionTools(List<ToolSpec> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        foreach (var definition in InteractionDefinitions())
        {
            tools.Add(new ToolSpec(definition, definition.Name switch
            {
                PickPointTool => InteractionPickPointAsync,
                GetSelectionTool => InteractionGetSelectionAsync,
                _ => InteractionSelectElementsAsync,
            }));
        }
    }

    private static async Task<ToolResult> InteractionPickPointAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var args = new ToolArguments(arguments);
        var request = new PickRequest
        {
            Prompt = args.GetStringOrNull("prompt") ?? string.Empty,
            MaxPoints = (int)Math.Clamp(args.GetLong("count", 1), 1, PickRequest.MaxPointsLimit),
            Timeout = TimeSpan.FromSeconds(Math.Clamp(args.GetLong("timeoutSeconds", 120), 5, PickRequest.MaxTimeoutSeconds)),
            Source = PickSource.Ai,
        };
        if (RevitDrawingInteraction.Current is not { } interaction)
        {
            return ToolResult.Fail("Clicking points is not available in this Revit session (the AI Copilot add-in could not start it). Ask the user in chat where it should go instead.");
        }

        // The chat's model, captured on this thread: dispatcher items do not carry the caller's async-local values.
        var drawingId = RevitDispatcher.ExpectedDrawingId;
        context.Log($"Asking the user to click: {request.Prompt}");
        var result = await interaction.PickInTurnAsync(request, drawingId, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        switch (result.Status)
        {
            case PickStatus.Picked:
                var points = new JsonArray();
                foreach (var point in result.Points)
                {
                    points.Add(RevitUnits.Point(new XYZ(point.X, point.Y, point.Z)));
                }

                return ToolResult.Ok(
                    result.Message + " " + InteractionText.PointTokens(result.Points),
                    new JsonObject { ["status"] = "picked", ["model"] = result.DrawingTitle, ["points"] = points });
            case PickStatus.TimedOut:
                return ToolResult.Fail(result.Message + " The user did not click: ask in chat where it should go instead.");
            case PickStatus.Cancelled:
                return ToolResult.Fail(result.Message + " Ask the user in chat instead; do not ask for a click again right away.");
            default:
                return ToolResult.Fail(result.Message);
        }
    }

    private static Task<ToolResult> InteractionGetSelectionAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var args = new ToolArguments(arguments);
        var which = (args.GetStringOrNull("which") ?? "auto").Trim().ToLowerInvariant();
        if (which is not ("auto" or "current" or "last"))
        {
            which = "auto";
        }

        var limit = (int)Math.Clamp(args.GetLong("limit", InteractionDefaultSummaries), 1, InteractionMaxElements);
        var drawingId = RevitDispatcher.ExpectedDrawingId;
        return context.InvokeAsync(app => InteractionReadSelection(app, InspectLookup.ChatDocument(app, drawingId), which, limit), cancellationToken);
    }

    // API context.
    private static ToolResult InteractionReadSelection(UIApplication app, Document document, string which, int limit)
    {
        var title = DrawingDirectory.Title(document);
        var active = app.ActiveUIDocument;
        var isActive = active is not null && string.Equals(DrawingDirectory.IdOf(active.Document), DrawingDirectory.IdOf(document), StringComparison.Ordinal);
        string? note = null;
        List<ElementId> ids = [];
        var source = "none";
        if (which != "last")
        {
            if (isActive)
            {
                ids = [.. active!.Selection.GetElementIds()];
                source = ids.Count > 0 ? "current" : "none";
            }
            else
            {
                var other = active is null ? "no model" : $"'{DrawingDirectory.Title(active.Document)}'";
                note = $"The user is working in {other}, not in this chat's model '{title}', so nothing in '{title}' is selected right now.";
            }
        }

        if (ids.Count == 0 && which != "current")
        {
            ids = [.. RevitDrawingInteraction.Current?.LastSelection(document) ?? []];
            source = ids.Count > 0 ? "last" : "none";
        }

        if (ids.Count == 0)
        {
            var message = which == "current"
                ? $"Nothing is selected in '{title}' now. Ask the user to select the elements (click them in Revit), then call get_selection again."
                : $"Nothing is selected and there is no earlier selection in '{title}'. Ask the user to select the elements first.";
            return ToolResult.Ok(
                note is null ? message : note + " " + message,
                new JsonObject { ["source"] = "none", ["count"] = 0, ["model"] = title, ["elements"] = new JsonArray() });
        }

        var elements = new JsonArray();
        var byCategory = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var byLevel = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var found = 0;
        foreach (var id in ids)
        {
            if (document.GetElement(id) is not { } element)
            {
                continue;
            }

            found++;
            var category = InspectCategories.NameOf(element);
            byCategory[category] = byCategory.TryGetValue(category, out var c) ? c + 1 : 1;
            var level = ElementSummary.LevelOf(element)?.Name ?? "(no level)";
            byLevel[level] = byLevel.TryGetValue(level, out var l) ? l + 1 : 1;
            if (elements.Count < limit)
            {
                var summary = ElementSummary.Summarize(element);
                if (summary["level"] is null && level != "(no level)")
                {
                    summary["level"] = level;
                }

                elements.Add(summary);
            }
        }

        var data = new JsonObject
        {
            ["source"] = source,
            ["count"] = found,
            ["model"] = title,
            ["byCategory"] = InteractionCounts(byCategory),
            ["byLevel"] = InteractionCounts(byLevel),
            ["elements"] = elements,
        };
        if (found > elements.Count)
        {
            data["truncated"] = true;
        }

        if (note is not null)
        {
            data["note"] = note;
        }

        var what = source == "current" ? "selected now" : "in the user's last selection";
        var text = string.Create(
            CultureInfo.InvariantCulture,
            $"{found} element(s) {what} in '{title}'{(found > elements.Count ? $"; the first {elements.Count} are described" : string.Empty)}.");
        return ToolResult.Ok(note is null ? text : note + " " + text, data);
    }

    private static Task<ToolResult> InteractionSelectElementsAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var nodes = arguments["ids"] as JsonArray ?? new JsonArray();
        var zoom = new ToolArguments(arguments).GetBool("zoom");
        var drawingId = RevitDispatcher.ExpectedDrawingId;
        return context.InvokeAsync(
            app =>
            {
                var document = InspectLookup.ChatDocument(app, drawingId);
                var title = DrawingDirectory.Title(document);
                if (app.ActiveUIDocument is not { } uiDocument
                    || !string.Equals(DrawingDirectory.IdOf(uiDocument.Document), DrawingDirectory.IdOf(document), StringComparison.Ordinal))
                {
                    throw new DrawingNotActiveException($"'{title}' is not the active model in Revit, so its elements cannot be selected for the user now. Ask the user to switch to '{title}', then try again.");
                }

                var ids = new List<ElementId>();
                var seen = new HashSet<long>();
                var missing = new List<string>();
                foreach (var node in nodes)
                {
                    if (!RevitIds.TryParse(node, out var id))
                    {
                        missing.Add(node?.ToJsonString() ?? "null");
                    }
                    else if (document.GetElement(id) is null)
                    {
                        missing.Add(RevitIds.Text(id));
                    }
                    else if (seen.Add(id.Value))
                    {
                        ids.Add(id);
                    }
                }

                if (nodes.Count > 0 && ids.Count == 0)
                {
                    return ToolResult.Fail($"None of the ids exist in '{title}' ({string.Join(", ", missing.Take(10))}). Use list_elements or get_selection for current ids.");
                }

                try
                {
                    if (RevitDrawingInteraction.Current is { } interaction)
                    {
                        interaction.Select(uiDocument, ids);
                    }
                    else
                    {
                        uiDocument.Selection.SetElementIds(ids);
                    }
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException ex)
                {
                    context.Warn("SetElementIds failed", ex);
                    return ToolResult.Fail($"Revit did not change the selection: {ex.Message} Try again in a moment (the user may be in the middle of a command; Esc ends it).");
                }

                var warnings = new List<string>();
                if (missing.Count > 0)
                {
                    warnings.Add($"Not found (deleted or wrong id): {string.Join(", ", missing.Take(20))}");
                }

                var shown = false;
                if (zoom && ids.Count > 0)
                {
                    shown = InteractionZoomTo(context, uiDocument, ids, warnings);
                }

                var view = uiDocument.ActiveView?.Name;
                var message = ids.Count == 0
                    ? "Cleared the selection."
                    : string.Create(
                        CultureInfo.InvariantCulture,
                        $"Selected {ids.Count} element(s) for the user in '{title}'{(view is null ? string.Empty : $" (active view '{view}')")}{(shown ? "; zoomed to them" : string.Empty)}.");
                var data = new JsonObject
                {
                    ["selected"] = ids.Count,
                    ["ids"] = new JsonArray([.. ids.Select(id => (JsonNode)RevitIds.Text(id))]),
                    ["missing"] = new JsonArray([.. missing.Select(m => (JsonNode)m)]),
                    ["zoomed"] = shown,
                    ["view"] = view,
                };
                return ToolResult.Ok(message, data) with { Warnings = warnings };
            },
            cancellationToken);
    }

    // Zooms the active view to the elements it shows; never lets Revit search other views (that can open a dialog).
    private static bool InteractionZoomTo(ToolContext context, UIDocument uiDocument, List<ElementId> ids, List<string> warnings)
    {
        var view = uiDocument.ActiveView;
        if (view is null || view is ViewSheet || view.ViewType is ViewType.Schedule or ViewType.ColumnSchedule or ViewType.PanelSchedule or ViewType.ProjectBrowser or ViewType.SystemBrowser or ViewType.Internal or ViewType.Report)
        {
            warnings.Add("The active view cannot be zoomed to model elements; open a plan, elevation, section or 3D view to see them.");
            return false;
        }

        try
        {
            var visible = new FilteredElementCollector(uiDocument.Document, view.Id)
                .WherePasses(new ElementIdSetFilter(ids))
                .ToElementIds();
            if (visible.Count == 0)
            {
                warnings.Add($"None of them is visible in the active view '{view.Name}', so the view was not moved. Open a view that shows them (for example the floor plan of their level).");
                return false;
            }

            if (visible.Count < ids.Count)
            {
                warnings.Add(string.Create(CultureInfo.InvariantCulture, $"{ids.Count - visible.Count} of them are not visible in the active view '{view.Name}'; zoomed to the {visible.Count} that are."));
            }

            uiDocument.ShowElements(visible);
            return true;
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException or ArgumentException)
        {
            context.Warn("ShowElements failed", ex);
            warnings.Add("Revit could not zoom to them: " + ex.Message);
            return false;
        }
    }

    private static JsonObject InteractionCounts(SortedDictionary<string, int> counts)
    {
        var json = new JsonObject();
        foreach (var (key, value) in counts)
        {
            json[key] = value;
        }

        return json;
    }
}
