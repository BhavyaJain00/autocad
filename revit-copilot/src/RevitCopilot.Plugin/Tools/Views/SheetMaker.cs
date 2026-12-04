using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Tools;
using RevitCopilot.Plugin.Revit;

namespace RevitCopilot.Plugin.Tools.Views;

/// <summary>A view to put on a sheet.</summary>
/// <param name="View">The view (a schedule becomes a schedule instance, anything else a viewport).</param>
/// <param name="At">The centre on the sheet (feet, from the sheet's lower-left), or null for the auto layout.</param>
internal sealed record SheetEntry(View View, XYZ? At);

/// <summary>
/// Makes sheets with a title block and places views on them (create_sheets, create_drawing_set): viewports for drawings,
/// schedule instances for schedules, auto layout in rows inside the title block's drawing area (right-hand title strip
/// kept free), views scaled down a standard step when they do not fit. Inside a write only.
/// </summary>
internal sealed class SheetMaker
{
    /// <summary>Gap between drawings on a sheet (feet): 3/4".</summary>
    public const double Gap = 0.75 / 12;

    /// <summary>Room under a viewport for its title (feet): 5/8".</summary>
    public const double LabelRoom = 0.625 / 12;

    private readonly WriteScope _scope;

    /// <summary>Creates the maker for one write.</summary>
    public SheetMaker(WriteScope scope)
    {
        _scope = scope;
    }

    /// <summary>Notes for the AI (skipped views, scale changes, overflows).</summary>
    public List<string> Notes { get; } = [];

    /// <summary>Ids of sheets, viewports and schedule instances created.</summary>
    public List<ElementId> Created { get; } = [];

    /// <summary>Ids of views whose scale was changed to fit, and of existing sheets that were renamed.</summary>
    public List<ElementId> Modified { get; } = [];

    private Document Doc => _scope.Document;

    /// <summary>
    /// The sheet <paramref name="number"/>: the existing one (renamed to <paramref name="name"/> when
    /// <paramref name="rename"/>, reported in Modified and Notes), or a new one with <paramref name="titleBlock"/>
    /// (none = no title block).
    /// </summary>
    public (ViewSheet Sheet, bool Existed) Sheet(string number, string? name, FamilySymbol? titleBlock, bool rename = true)
    {
        var clean = ViewText.CleanName(number, "A-101");
        var existing = ViewLookup.Sheets(Doc).FirstOrDefault(s => string.Equals(s.SheetNumber, clean, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (rename && !string.IsNullOrWhiteSpace(name))
            {
                var oldName = existing.Name;
                var newName = ViewText.CleanName(name, oldName);
                if (!string.Equals(oldName, newName, StringComparison.Ordinal))
                {
                    existing.Name = newName;
                    if (!Modified.Contains(existing.Id))
                    {
                        Modified.Add(existing.Id);
                    }

                    Notes.Add($"Renamed sheet {existing.SheetNumber} from '{oldName}' to '{newName}'.");
                }
            }

            return (existing, true);
        }

        if (titleBlock is not null && !titleBlock.IsActive)
        {
            titleBlock.Activate();
        }

        var sheet = ViewSheet.Create(Doc, titleBlock?.Id ?? ElementId.InvalidElementId);
        try
        {
            sheet.SheetNumber = clean;
        }
        catch (Exception ex) when (ViewLookup.IsRevitError(ex))
        {
            throw new ToolException($"Revit refused the sheet number '{clean}': {ex.Message.Trim()}");
        }

        sheet.Name = ViewText.CleanName(name, "SHEET");
        Created.Add(sheet.Id);
        return (sheet, false);
    }

    /// <summary>The sheet's lower-left corner and drawing area (feet, sheet coordinates).</summary>
    public (XYZ Origin, double X0, double Y0, double X1, double Y1, string Size) DrawingArea(ViewSheet sheet)
    {
        _scope.Regenerate();
        var titleBlock = new FilteredElementCollector(Doc, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsNotElementType().FirstElement();
        var box = titleBlock?.get_BoundingBox(sheet);
        if (box is null || box.Max.X - box.Min.X < 0.5)
        {
            // No title block: a 36" x 24" area from the origin.
            return (XYZ.Zero, 0.5 / 12, 0.5 / 12, 35.5 / 12, 23.5 / 12, "36\" x 24\" (no title block)");
        }

        var width = box.Max.X - box.Min.X;
        var height = box.Max.Y - box.Min.Y;
        var margin = 0.6 / 12;
        var strip = width >= height ? Math.Clamp(width * 0.14, 3.0 / 12, 7.5 / 12) : 0;
        var bottomStrip = width >= height ? 0 : Math.Clamp(height * 0.12, 2.0 / 12, 5.0 / 12);
        var size = $"{ViewText.SheetInches(width).TrimEnd('"')}\" x {ViewText.SheetInches(height)}";
        return (box.Min, box.Min.X + margin, box.Min.Y + margin + bottomStrip, box.Max.X - margin - strip, box.Max.Y - margin, size);
    }

    /// <summary>
    /// Places <paramref name="entries"/> on <paramref name="sheet"/>; returns the placed items for the result. Views already
    /// on another sheet are skipped with a note (a view can be on one sheet only; schedules and legends on several, once
    /// per sheet).
    /// </summary>
    public JsonArray Place(ViewSheet sheet, IReadOnlyList<SheetEntry> entries)
    {
        var placedOn = ViewLookup.SheetsByView(Doc);
        var area = DrawingArea(sheet);
        if (OccupiedBottom(sheet) is { } bottom && bottom - LabelRoom - Gap > area.Y0 + (1.0 / 12))
        {
            // Keep what is already on the sheet: new views go below it.
            area = (area.Origin, area.X0, area.Y0, area.X1, bottom - LabelRoom - Gap, area.Size);
        }

        var items = new List<Placed>();
        foreach (var entry in entries)
        {
            var view = entry.View;
            if (view is ViewSheet)
            {
                Notes.Add($"'{view.Name}' is a sheet; sheets cannot be placed on sheets.");
                continue;
            }

            if (view.IsTemplate)
            {
                Notes.Add($"'{view.Name}' is a view template and cannot be placed.");
                continue;
            }

            if (view is ViewSchedule schedule)
            {
                if (schedule.IsTitleblockRevisionSchedule || schedule.IsInternalKeynoteSchedule)
                {
                    Notes.Add($"'{view.Name}' cannot be placed (a title block revision or internal schedule).");
                    continue;
                }

                if (placedOn.TryGetValue(schedule.Id, out var scheduleSheets) && scheduleSheets.Any(s => s.Id == sheet.Id))
                {
                    Notes.Add($"'{view.Name}' is already on sheet {sheet.SheetNumber}.");
                    continue;
                }

                var instance = ScheduleSheetInstance.Create(Doc, sheet.Id, schedule.Id, area.Origin);
                Created.Add(instance.Id);
                items.Add(new Placed(view, null, instance, entry.At));
                continue;
            }

            // Legends may go on many sheets (once per sheet); any other view on one sheet only.
            if (placedOn.TryGetValue(view.Id, out var sheets) && sheets.Count > 0 &&
                (view.ViewType != ViewType.Legend || sheets.Any(s => s.Id == sheet.Id)))
            {
                Notes.Add(sheets.Any(s => s.Id == sheet.Id)
                    ? $"'{view.Name}' is already on sheet {sheet.SheetNumber}."
                    : $"'{view.Name}' is already on sheet {sheets[0].SheetNumber}; a view can be on one sheet only (schedules and legends excepted), so it was skipped (make another view with create_views to show it twice).");
                continue;
            }

            if (!Viewport.CanAddViewToSheet(Doc, sheet.Id, view.Id))
            {
                Notes.Add($"Revit cannot place '{view.Name}' on {sheet.SheetNumber} (empty view, or a view that cannot go on sheets).");
                continue;
            }

            var viewport = Viewport.Create(Doc, sheet.Id, view.Id, new XYZ((area.X0 + area.X1) / 2, (area.Y0 + area.Y1) / 2, 0));
            Created.Add(viewport.Id);
            items.Add(new Placed(view, viewport, null, entry.At));
        }

        _scope.Regenerate();
        Arrange(sheet, items, area);
        _scope.Regenerate();
        var result = new JsonArray();
        foreach (var item in items)
        {
            var (min, max) = item.Bounds(sheet);
            var center = (min + max) / 2;
            var placed = new JsonObject
            {
                ["view"] = item.View.Name,
                ["viewId"] = RevitIds.Text(item.View.Id),
                ["id"] = RevitIds.Text(item.Viewport?.Id ?? item.Schedule!.Id),
                ["at"] = SheetPoint(center - area.Origin),
                ["size"] = $"{ViewText.SheetInches(max.X - min.X)} x {ViewText.SheetInches(max.Y - min.Y)}",
            };
            if (item.Viewport is not null && !(item.View is View3D { IsPerspective: true }))
            {
                placed["scale"] = ViewText.ScaleText(item.View.Scale);
            }

            result.Add(placed);
        }

        _scope.Checkpoint();
        return result;
    }

    // The lowest edge of the viewports and schedules already on the sheet, or null when it is empty.
    private double? OccupiedBottom(ViewSheet sheet)
    {
        double? bottom = null;
        foreach (var viewport in new FilteredElementCollector(Doc, sheet.Id).OfClass(typeof(Viewport)).Cast<Viewport>())
        {
            try
            {
                var min = viewport.GetBoxOutline().MinimumPoint.Y;
                bottom = bottom is null ? min : Math.Min(bottom.Value, min);
            }
            catch (Exception ex) when (ViewLookup.IsRevitError(ex))
            {
                // Ignore a viewport without an outline.
            }
        }

        foreach (var instance in new FilteredElementCollector(Doc, sheet.Id).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>())
        {
            if (!instance.IsTitleblockRevisionSchedule && instance.get_BoundingBox(sheet) is { } box)
            {
                bottom = bottom is null ? box.Min.Y : Math.Min(bottom.Value, box.Min.Y);
            }
        }

        return bottom;
    }

    /// <summary>Sheet point text "x,y" in inches from the sheet's lower-left.</summary>
    public static string SheetPoint(XYZ offsetFeet) =>
        string.Create(CultureInfo.InvariantCulture, $"{Math.Round(offsetFeet.X * 12, 2):0.##},{Math.Round(offsetFeet.Y * 12, 2):0.##}");

    // Auto layout: rows from the top-left of the drawing area; views scaled down a step (up to 3 times) until all fit.
    private void Arrange(ViewSheet sheet, List<Placed> items, (XYZ Origin, double X0, double Y0, double X1, double Y1, string Size) area)
    {
        foreach (var item in items.Where(i => i.At is not null))
        {
            item.MoveCenterTo(area.Origin + item.At!, sheet);
        }

        var auto = items.Where(i => i.At is null).ToList();
        if (auto.Count == 0)
        {
            return;
        }

        var width = area.X1 - area.X0;
        var height = area.Y1 - area.Y0;
        for (var attempt = 0; ; attempt++)
        {
            var sizes = auto.Select(i => i.Size(sheet)).ToList();
            var fits = Pack(sizes, width, height, out var positions);
            if (fits || attempt >= 3 || !ScaleDown(auto.Where(i => i.Viewport is not null).ToList()))
            {
                for (var k = 0; k < auto.Count; k++)
                {
                    var (w, h) = sizes[k];
                    var topLeft = new XYZ(area.X0 + positions[k].X, area.Y1 - positions[k].Y, 0);
                    auto[k].MoveTopLeftTo(topLeft, w, h, sheet);
                }

                if (!fits)
                {
                    Notes.Add($"Sheet {sheet.SheetNumber}: the drawings do not all fit in the title block's drawing area ({ViewText.SheetInches(width)} x {ViewText.SheetInches(height)}); some run past it. Use a larger title block, fewer views per sheet, or smaller scales.");
                }

                return;
            }
        }
    }

    // Scales each viewport's view down one standard step; false when none could be scaled.
    private bool ScaleDown(List<Placed> viewports)
    {
        var any = false;
        foreach (var item in viewports)
        {
            var view = item.View;
            if (view is View3D { IsPerspective: true } || view.ViewType is ViewType.Legend)
            {
                continue;
            }

            var from = view.Scale;
            if (ViewText.SmallerScale(from) is not { } smaller)
            {
                continue;
            }

            var notes = new List<string>();
            if (ViewSettings.SetScale(view, smaller, notes))
            {
                any = true;
                if (!Modified.Contains(view.Id))
                {
                    Modified.Add(view.Id);
                }

                Notes.Add($"'{view.Name}' scaled from {ViewText.ScaleText(from)} to {ViewText.ScaleText(smaller)} to fit the sheet.");
            }
        }

        if (any)
        {
            _scope.Regenerate();
        }

        return any;
    }

    /// <summary>
    /// Shelf packing: rows left to right from the top. Positions are offsets of each box's top-left corner from the area's
    /// top-left (x right, y down). True when everything fits in <paramref name="width"/> x <paramref name="height"/>.
    /// </summary>
    public static bool Pack(IReadOnlyList<(double W, double H)> sizes, double width, double height, out List<(double X, double Y)> positions)
    {
        positions = [];
        double x = 0, y = 0, rowHeight = 0;
        var fits = true;
        foreach (var (w, h) in sizes)
        {
            var boxHeight = h + LabelRoom;
            if (x > 0 && x + w > width + 1e-9)
            {
                y += rowHeight + Gap;
                x = 0;
                rowHeight = 0;
            }

            positions.Add((x, y));
            if (x + w > width + 1e-9 || y + boxHeight > height + 1e-9)
            {
                fits = false;
            }

            x += w + Gap;
            rowHeight = Math.Max(rowHeight, boxHeight);
        }

        return fits;
    }

    /// <summary>A viewport or schedule instance being arranged.</summary>
    private sealed record Placed(View View, Viewport? Viewport, ScheduleSheetInstance? Schedule, XYZ? At)
    {
        public (XYZ Min, XYZ Max) Bounds(ViewSheet sheet)
        {
            if (Viewport is not null)
            {
                var outline = Viewport.GetBoxOutline();
                return (outline.MinimumPoint, outline.MaximumPoint);
            }

            var box = Schedule!.get_BoundingBox(sheet);
            return box is null ? (Schedule.Point, Schedule.Point) : (box.Min, box.Max);
        }

        public (double W, double H) Size(ViewSheet sheet)
        {
            var (min, max) = Bounds(sheet);
            return (Math.Max(0, max.X - min.X), Math.Max(0, max.Y - min.Y));
        }

        public void MoveCenterTo(XYZ center, ViewSheet sheet)
        {
            if (Viewport is not null)
            {
                Viewport.SetBoxCenter(new XYZ(center.X, center.Y, 0));
                return;
            }

            var (min, max) = Bounds(sheet);
            var current = (min + max) / 2;
            Schedule!.Point = Schedule.Point + new XYZ(center.X - current.X, center.Y - current.Y, 0);
        }

        public void MoveTopLeftTo(XYZ topLeft, double width, double height, ViewSheet sheet) =>
            MoveCenterTo(new XYZ(topLeft.X + (width / 2), topLeft.Y - (height / 2), 0), sheet);
    }
}
