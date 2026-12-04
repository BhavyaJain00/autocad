using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;
using RevitCopilot.Plugin.Tools.Views;

namespace RevitCopilot.Plugin.Tools;

/// <summary>
/// Views and sheets tools: create_views, set_active_view, set_view_properties, add_dimensions, tag_elements,
/// create_sheets, plan_drawing_set, create_drawing_set, export_pdf. The Revit work lives in Tools/Views
/// (<see cref="ViewFactory"/>, <see cref="ViewSettings"/>, <see cref="Dimensioner"/>, <see cref="Tagger"/>,
/// <see cref="SheetMaker"/>, <see cref="DrawingSet"/>, <see cref="PdfExporter"/>); every write is one undo step.
/// </summary>
public sealed partial class ToolRegistry
{
    static partial void AddViewTools(List<ToolSpec> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        tools.Add(new ToolSpec(ViewToolDefinitions.CreateViews(), CreateViewsAsync));
        tools.Add(new ToolSpec(ViewToolDefinitions.SetActiveView(), SetActiveViewAsync));
        tools.Add(new ToolSpec(ViewToolDefinitions.SetViewProperties(), SetViewPropertiesAsync));
        tools.Add(new ToolSpec(ViewToolDefinitions.AddDimensions(), AddDimensionsAsync));
        tools.Add(new ToolSpec(ViewToolDefinitions.TagElements(), TagElementsAsync));
        tools.Add(new ToolSpec(ViewToolDefinitions.CreateSheets(), CreateSheetsAsync));
        tools.Add(new ToolSpec(ViewToolDefinitions.PlanDrawingSet(), PlanDrawingSetAsync));
        tools.Add(new ToolSpec(ViewToolDefinitions.CreateDrawingSet(), CreateDrawingSetAsync));
        tools.Add(new ToolSpec(ViewToolDefinitions.ExportPdf(), ExportPdfAsync));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // create_views
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<ToolResult> CreateViewsAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var args = new ToolArguments(arguments);
        var title = args.GetStringOrNull("title") ?? "Create views";
        var items = args.GetObjectList("items");
        var outcome = await context.WriteAsync(
            title,
            scope =>
            {
                var factory = new ViewFactory(scope);
                for (var i = 0; i < items.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    factory.CreateItem(items[i], $"items[{i}]");
                }

                var sheets = ViewLookup.SheetsByView(scope.Document);
                var views = new JsonArray([.. factory.Made.Select(m => (JsonNode)ViewLookup.Describe(m.View, sheets))]);
                return (Scope: scope, Views: views, Names: factory.Made.Select(m => m.View.Name).ToList(), Created: factory.Created.Select(id => id.Value).ToList(), factory.Notes);
            },
            cancellationToken).ConfigureAwait(false);

        var data = new JsonObject { ["views"] = outcome.Views };
        AddNotes(data, outcome.Notes);
        var message = string.Create(CultureInfo.InvariantCulture, $"Created {outcome.Names.Count} view(s): {string.Join(", ", outcome.Names)}.") +
            NotesText(outcome.Notes) + " Next: add_dimensions / tag_elements, then create_sheets.";
        context.Log(message);
        return Result(message, data, outcome.Created, [], outcome.Scope, outcome.Notes);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // set_active_view
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<ToolResult> SetActiveViewAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var args = new ToolArguments(arguments);
        var outcome = await context.InvokeAsync(
            app =>
            {
                var doc = RevitDispatcher.RequireDocument(app);
                var view = ViewLookup.FindView(doc, args.Node("view"));
                var uiDocument = app.ActiveUIDocument;
                if (uiDocument is null || !uiDocument.Document.Equals(doc))
                {
                    throw new ToolException("This chat's model is not the active model in Revit, so its views cannot be opened. Ask the user to switch to it.");
                }

                if (uiDocument.ActiveView?.Id == view.Id)
                {
                    return (Id: view.Id, Name: view.Name, How: "already");
                }

                try
                {
                    uiDocument.ActiveView = view;
                    return (Id: view.Id, Name: view.Name, How: "switched");
                }
                catch (Exception ex) when (ViewLookup.IsRevitError(ex))
                {
                    try
                    {
                        uiDocument.RequestViewChange(view);
                    }
                    catch (Exception ex2) when (ViewLookup.IsRevitError(ex2))
                    {
                        throw new ToolException($"Revit could not open '{view.Name}': {ex2.Message.Trim()}");
                    }

                    return (Id: view.Id, Name: view.Name, How: "requested");
                }
            },
            cancellationToken).ConfigureAwait(false);

        var shown = outcome.How != "requested";
        if (!shown)
        {
            try
            {
                await context.Dispatcher.NextIdleAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                shown = await context.InvokeAsync(app => app.ActiveUIDocument?.ActiveView?.Id == outcome.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                shown = false;
            }
        }

        var message = outcome.How switch
        {
            "already" => $"'{outcome.Name}' is already the active view.",
            _ when shown => $"Opened '{outcome.Name}'.",
            _ => $"Asked Revit to open '{outcome.Name}'; it switches as soon as Revit is idle.",
        };
        return ToolResult.Ok(message, new JsonObject { ["view"] = outcome.Name, ["id"] = RevitIds.Text(outcome.Id), ["active"] = shown });
    }

    // ---------------------------------------------------------------------------------------------------------------
    // set_view_properties
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<ToolResult> SetViewPropertiesAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var args = new ToolArguments(arguments);
        var label = CopilotNodeText(args.Node("view"));
        var outcome = await context.WriteAsync(
            "Set view properties of " + label,
            scope =>
            {
                var view = ViewLookup.FindView(scope.Document, args.Node("view"));
                var changed = new List<string>();
                var notes = new List<string>();
                ViewSettings.Apply(view, args, changed, notes);
                var data = ViewLookup.Describe(view, ViewLookup.SheetsByView(scope.Document));
                if (view.ViewType is not (ViewType.Schedule or ViewType.DrawingSheet))
                {
                    data["detailLevel"] = view.DetailLevel.ToString().ToLowerInvariant();
                    if (ViewSettings.DescribeViewRange(view) is { } range)
                    {
                        data["viewRange"] = range;
                    }

                    try
                    {
                        data["cropActive"] = view.CropBoxActive;
                    }
                    catch (Exception ex) when (ViewLookup.IsRevitError(ex))
                    {
                        // Views without a crop box.
                    }
                }

                return (Scope: scope, Data: data, Changed: changed, Notes: notes, Id: view.Id.Value, Name: view.Name);
            },
            cancellationToken).ConfigureAwait(false);

        AddNotes(outcome.Data, outcome.Notes);
        outcome.Data["changed"] = ViewText.Strings(outcome.Changed);
        var message = outcome.Changed.Count == 0
            ? $"Nothing changed in '{outcome.Name}'." + NotesText(outcome.Notes)
            : $"'{outcome.Name}': {string.Join(", ", outcome.Changed)}." + NotesText(outcome.Notes);
        context.Log(message);
        return Result(message, outcome.Data, [], [outcome.Id], outcome.Scope, outcome.Notes);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // add_dimensions
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<ToolResult> AddDimensionsAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var args = new ToolArguments(arguments);
        var title = args.GetStringOrNull("title") ?? "Add dimensions";
        var items = args.GetObjectList("items");
        var outcome = await context.WriteAsync(
            title,
            scope =>
            {
                var view = ViewLookup.ViewOrActive(scope.Application, scope.Document, args.Node("view"));
                var created = new List<ElementId>();
                var results = new JsonArray();
                for (var i = 0; i < items.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    results.Add(Dimensioner.Add(view, items[i], $"items[{i}]", created));
                    scope.Checkpoint();
                }

                return (Scope: scope, View: view.Name, Results: results, Created: created.Select(id => id.Value).ToList());
            },
            cancellationToken).ConfigureAwait(false);

        var summary = string.Join("; ", outcome.Results.OfType<JsonObject>().Select(r => $"{r["kind"]}: {string.Join(" + ", r["segments"]!.AsArray().Select(s => s!.GetValue<string>()))}"));
        var message = $"Added {outcome.Results.Count} dimension string(s) in '{outcome.View}': {summary}. Check the values against the plan.";
        context.Log(message);
        return Result(message, new JsonObject { ["view"] = outcome.View, ["dimensions"] = outcome.Results }, outcome.Created, [], outcome.Scope, []);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // tag_elements
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<ToolResult> TagElementsAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var args = new ToolArguments(arguments);
        if (!args.Has("categories") && !args.Has("ids"))
        {
            throw new ToolException("Give categories (e.g. [\"rooms\", \"doors\", \"windows\"]) or ids to tag.");
        }

        var outcome = await context.WriteAsync(
            "Tag elements",
            scope =>
            {
                var doc = scope.Document;
                var view = ViewLookup.ViewOrActive(scope.Application, doc, args.Node("view"));
                var notes = new List<string>();
                HashSet<ElementId>? ids = args.Has("ids") ? [.. args.GetLongList("ids").Select(id => new ElementId(id))] : null;
                List<Category> categories;
                if (args.Has("categories"))
                {
                    var unknown = new List<string>();
                    categories = ViewLookup.FindCategories(doc, args.GetStringList("categories"), unknown);
                    if (unknown.Count > 0)
                    {
                        notes.Add("Unknown categories (ignored): " + string.Join(", ", unknown) + ".");
                    }
                }
                else
                {
                    categories = [.. ids!.Select(id => doc.GetElement(id)?.Category).OfType<Category>().GroupBy(c => c.Id).Select(g => g.First())];
                }

                if (categories.Count == 0)
                {
                    throw new ToolException("Nothing to tag: no known categories (use rooms, doors, windows, walls, furniture ...) or the ids do not exist.");
                }

                var created = new List<ElementId>();
                var outcomes = Tagger.Tag(view, categories, ids, args.GetBool("untagged_only", fallback: true), args.GetBool("leader"), created);
                return (Scope: scope, View: view.Name, Outcomes: outcomes, Created: created.Select(id => id.Value).ToList(), Notes: notes);
            },
            cancellationToken).ConfigureAwait(false);

        var data = new JsonObject
        {
            ["view"] = outcome.View,
            ["categories"] = new JsonArray([.. outcome.Outcomes.Select(o => (JsonNode)o.ToJson())]),
        };
        AddNotes(data, outcome.Notes);
        var parts = outcome.Outcomes.Select(o => $"{o.Category} {o.Tagged}" + (o.AlreadyTagged > 0 ? $" (+{o.AlreadyTagged} already tagged)" : string.Empty) + (o.Problem is not null ? $" - {o.Problem}" : string.Empty));
        var message = $"Tagged in '{outcome.View}': {string.Join("; ", parts)}." + NotesText(outcome.Notes);
        context.Log(message);
        return Result(message, data, outcome.Created, [], outcome.Scope, outcome.Notes);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // create_sheets
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<ToolResult> CreateSheetsAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var args = new ToolArguments(arguments);
        var title = args.GetStringOrNull("title") ?? "Create sheets";
        var specs = args.GetObjectList("sheets");
        var outcome = await context.WriteAsync(
            title,
            scope =>
            {
                var doc = scope.Document;
                var maker = new SheetMaker(scope);
                var notes = new List<string>();
                var sheets = new JsonArray();
                var warnedNoTitleBlock = false;
                for (var i = 0; i < specs.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var spec = specs[i];
                    var titleBlock = ViewLookup.TitleBlock(doc, spec.Node("title_block"), null);
                    if (titleBlock is null && !spec.Has("title_block") && !warnedNoTitleBlock)
                    {
                        notes.Add("No title block is loaded, so the sheets have none (load one with load_family, e.g. search \"Titleblocks\").");
                        warnedNoTitleBlock = true;
                    }

                    var entries = new List<SheetEntry>();
                    var v = 0;
                    foreach (var entry in spec.GetObjectList("views"))
                    {
                        var what = $"sheets[{i}].views[{v++}]";
                        var view = ViewLookup.FindView(doc, entry.Node("view"), what + ".view");
                        var at = entry.Has("at") ? RevitUnits.ParsePoint(entry.Node("at"), what + ".at") : null;
                        entries.Add(new SheetEntry(view, at is null ? null : new XYZ(at.X, at.Y, 0)));
                    }

                    var (sheet, existed) = maker.Sheet(spec.GetString("number"), spec.GetString("name"), titleBlock);
                    if (!existed)
                    {
                        scope.Checkpoint();
                    }

                    var placed = maker.Place(sheet, entries);
                    var area = maker.DrawingArea(sheet);
                    sheets.Add(new JsonObject
                    {
                        ["number"] = sheet.SheetNumber,
                        ["name"] = sheet.Name,
                        ["id"] = RevitIds.Text(sheet.Id),
                        ["existed"] = existed,
                        ["titleBlock"] = existed ? null : titleBlock is null ? "none" : ViewLookup.SymbolName(titleBlock),
                        ["size"] = area.Size,
                        ["drawingArea"] = $"{SheetMaker.SheetPoint(new XYZ(area.X0, area.Y0, 0) - area.Origin)} to {SheetMaker.SheetPoint(new XYZ(area.X1, area.Y1, 0) - area.Origin)} (inches)",
                        ["views"] = placed,
                    });
                }

                notes.AddRange(maker.Notes);
                return (Scope: scope, Sheets: sheets, Created: maker.Created.Select(id => id.Value).ToList(), Modified: maker.Modified.Select(id => id.Value).ToList(), Notes: notes);
            },
            cancellationToken).ConfigureAwait(false);

        var data = new JsonObject { ["sheets"] = outcome.Sheets };
        AddNotes(data, outcome.Notes);
        var names = outcome.Sheets.OfType<JsonObject>().Select(s => $"{s["number"]} {s["name"]} ({s["views"]!.AsArray().Count} views)");
        var message = $"Sheets: {string.Join(", ", names)}." + NotesText(outcome.Notes) + " Check with capture_view on a sheet; export_pdf when the user wants the PDF.";
        context.Log(message);
        return Result(message, data, outcome.Created, outcome.Modified, outcome.Scope, outcome.Notes);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // plan_drawing_set / create_drawing_set
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<ToolResult> PlanDrawingSetAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var args = new ToolArguments(arguments);
        var paper = args.GetStringOrNull("paper");
        int? scale = args.Has("scale") ? ViewText.ParseScale(args.Node("scale"), "scale") : null;
        var front = args.GetStringOrNull("front");
        var data = await context.ReadAsync(
            doc =>
            {
                var plan = DrawingSet.Plan(doc, paper, scale, front);
                var json = DrawingSet.ToJson(doc, plan);
                var titleBlock = ViewLookup.TitleBlock(doc, null, paper);
                json["titleBlock"] = titleBlock is null ? "none loaded (load_family search \"Titleblocks\")" : ViewLookup.SymbolName(titleBlock);
                return json;
            },
            cancellationToken).ConfigureAwait(false);

        var drawings = data["drawings"]!.AsArray().Count;
        var missing = data["missingViews"]!.GetValue<int>();
        var message = $"Planned {drawings} drawings ({missing} views to make). Show the user the table (data.markdown) and the assumptions, then call create_drawing_set (include = keys to make only some).";
        return ToolResult.Ok(message, data);
    }

    private static async Task<ToolResult> CreateDrawingSetAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var args = new ToolArguments(arguments);
        var title = args.GetStringOrNull("title") ?? "Create drawing set";
        var paper = args.GetStringOrNull("paper");
        int? scale = args.Has("scale") ? ViewText.ParseScale(args.Node("scale"), "scale") : null;
        var front = args.GetStringOrNull("front");
        var include = args.Has("include") ? args.GetStringList("include") : null;
        var outcome = await context.WriteAsync(
            title,
            scope =>
            {
                var doc = scope.Document;
                var plan = DrawingSet.Plan(doc, paper, scale, front);
                var titleBlock = ViewLookup.TitleBlock(doc, args.Node("title_block"), paper);
                var created = new List<ElementId>();
                var modified = new List<ElementId>();
                var notes = new List<string>(plan.Assumptions);
                if (titleBlock is null)
                {
                    notes.Add("No title block is loaded, so the sheets have none (load one with load_family, e.g. search \"Titleblocks\").");
                }

                var data = DrawingSet.Create(scope, plan, include, titleBlock, created, modified, notes);
                data["titleBlock"] = titleBlock is null ? "none" : ViewLookup.SymbolName(titleBlock);
                return (Scope: scope, Data: data, Created: created.Select(id => id.Value).ToList(), Modified: modified.Select(id => id.Value).ToList(), Notes: notes);
            },
            cancellationToken).ConfigureAwait(false);

        AddNotes(outcome.Data, outcome.Notes);
        var views = outcome.Data["createdViews"]!.AsArray().Count;
        var sheets = outcome.Data["sheets"]!.AsArray().OfType<JsonObject>().Select(s => $"{s["number"]} {s["name"]}").ToList();
        var skipped = outcome.Data["skipped"]!.AsArray().OfType<JsonObject>().Select(s => $"{s["key"]} ({s["reason"]})").ToList();
        var message = $"Created {views} view(s) and filled {sheets.Count} sheet(s): {string.Join(", ", sheets)}." +
            (skipped.Count > 0 ? " Skipped: " + string.Join("; ", skipped) + "." : string.Empty) +
            NotesText(outcome.Notes) + " Next: add_dimensions in the plans / layouts, then export_pdf.";
        context.Log(message);
        return Result(message, outcome.Data, outcome.Created, outcome.Modified, outcome.Scope, outcome.Notes);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // export_pdf
    // ---------------------------------------------------------------------------------------------------------------

    private static async Task<ToolResult> ExportPdfAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        var args = new ToolArguments(arguments);
        var folder = PdfExporter.Folder();
        cancellationToken.ThrowIfCancellationRequested();
        var data = await context.InvokeAsync(
            app =>
            {
                var doc = RevitDispatcher.RequireDocument(app);
                List<View> views;
                if (args.Has("views"))
                {
                    var i = 0;
                    views = [.. args.GetArray("views").Select(node => ViewLookup.FindView(doc, node, $"views[{i++}]"))];
                }
                else if (args.Has("sheets"))
                {
                    var i = 0;
                    views = [.. args.GetArray("sheets").Select(node => (View)ViewLookup.FindSheet(doc, node, $"sheets[{i++}]"))];
                }
                else
                {
                    views = [.. ViewLookup.Sheets(doc)];
                    if (views.Count == 0)
                    {
                        throw new ToolException("The model has no sheets yet: create them (create_sheets or create_drawing_set), or pass views to export views directly.");
                    }
                }

                views = [.. views.GroupBy(v => v.Id).Select(g => g.First())];
                var unprintable = views.Where(v => !v.CanBePrinted).Select(v => v.Name).ToList();
                if (unprintable.Count > 0)
                {
                    throw new ToolException("These views cannot be printed: " + string.Join(", ", unprintable) + ".");
                }

                var baseName = PdfExporter.BaseName(args.GetStringOrNull("file_name"), doc.Title);
                return PdfExporter.Export(doc, views, folder, baseName, args.GetBool("combine", fallback: true), args.GetStringOrNull("paper"), args.GetStringOrNull("zoom"), args.GetStringOrNull("color"));
            },
            cancellationToken).ConfigureAwait(false);

        var pages = data["pages"]!.GetValue<int>();
        var fileCount = data["files"]!.AsArray().Count;
        var message = data["combined"]!.GetValue<bool>()
            ? $"Saved a {pages}-page PDF: {data["file"]}. Tell the user where it is."
            : $"Saved {fileCount} of {data["batches"]!.GetValue<int>()} PDFs ({pages} pages) in {data["folder"]}. Tell the user where they are.";
        if (data["failed"] is JsonArray failed)
        {
            message += " Revit reported problems with: " + string.Join(", ", failed.Select(f => f!.GetValue<string>())) + ".";
        }

        context.Log(message);
        return ToolResult.Ok(message, data);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // helpers
    // ---------------------------------------------------------------------------------------------------------------

    private static ToolResult Result(string message, JsonObject data, IReadOnlyList<long> created, IReadOnlyList<long> modified, WriteScope scope, IReadOnlyList<string> notes) =>
        ToolResult.Ok(message, data) with
        {
            CreatedIds = [.. created.Distinct()],
            ModifiedIds = [.. modified.Distinct()],
            Warnings = [.. scope.Warnings, .. notes],
        };

    private static void AddNotes(JsonObject data, IReadOnlyList<string> notes)
    {
        if (notes.Count > 0)
        {
            data["notes"] = ViewText.Strings(notes);
        }
    }

    private static string NotesText(IReadOnlyList<string> notes) =>
        notes.Count == 0 ? string.Empty : " Notes: " + string.Join(" ", notes.Take(8)) + (notes.Count > 8 ? $" (+{notes.Count - 8} more in data.notes)" : string.Empty);

    private static string CopilotNodeText(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node?.ToJsonString() ?? "view";
}
