using System.IO;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.Plugin.Tools.Inspect;

/// <summary>
/// capture_view's picture: <see cref="Document.ExportImage"/> of one view or sheet (it need not be the active view) as a
/// PNG, fitted so its longer side has the requested pixels, into a fresh folder %TEMP%\RevitCopilot\capture-&lt;id&gt;\
/// that is deleted afterwards. Plus the facts the AI needs to read the picture (view kind, scale, level, crop extents in
/// model coordinates). API context only; no transaction (an export changes nothing).
/// </summary>
public static class ViewCapture
{
    /// <summary>Default size of the longer side, pixels.</summary>
    public const int DefaultSize = 1200;

    /// <summary>Smallest size of the longer side, pixels.</summary>
    public const int MinSize = 400;

    /// <summary>Largest size of the longer side, pixels.</summary>
    public const int MaxSize = 2000;

    /// <summary>Exports <paramref name="view"/> as an image whose longer side is <paramref name="size"/> pixels.</summary>
    /// <exception cref="ToolException">The view cannot be exported (template, schedule ...) or Revit refused.</exception>
    public static ToolImage Export(Document document, View view, int size)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(view);
        if (view.IsTemplate)
        {
            throw new ToolException($"'{view.Name}' is a view template; templates cannot be pictured. Name a real view (list_views).");
        }

        if (view.ViewType is ViewType.Schedule or ViewType.ColumnSchedule or ViewType.PanelSchedule or ViewType.ProjectBrowser or ViewType.SystemBrowser or ViewType.Internal or ViewType.Undefined or ViewType.Report or ViewType.CostReport or ViewType.LoadsReport)
        {
            throw new ToolException($"'{view.Name}' is a {InspectLookup.KindLabel(view)}, which cannot be pictured. Read schedules with list_elements / get_element, or picture the sheet they are placed on.");
        }

        size = Math.Clamp(size, MinSize, MaxSize);
        var folder = Path.Combine(Path.GetTempPath(), "RevitCopilot", "capture-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(folder);
        try
        {
            var options = new ImageExportOptions
            {
                ExportRange = ExportRange.SetOfViews,
                FilePath = Path.Combine(folder, "view"),
                ZoomType = ZoomFitType.FitToPage,
                FitDirection = IsTall(view) ? FitDirectionType.Vertical : FitDirectionType.Horizontal,
                PixelSize = size,
                ImageResolution = ImageResolution.DPI_150,
                HLRandWFViewsFileType = ImageFileType.PNG,
                ShadowViewsFileType = ImageFileType.PNG,
                ShouldCreateWebSite = false,
            };
            options.SetViewsAndSheets([view.Id]);
            document.ExportImage(options);
            var file = FindOutput(folder, document, view)
                ?? throw new ToolException($"Revit exported nothing for '{view.Name}'. Try another view, or open the view once in Revit and try again.");
            var bytes = File.ReadAllBytes(file);
            if (ToolImage.TryReadPngSize(bytes, out _, out _))
            {
                return ToolImage.FromPng(bytes);
            }

            if (bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8)
            {
                return ToolImage.FromBytes(bytes, ToolImage.JpegMimeType);
            }

            throw new ToolException($"Revit exported '{view.Name}' in a format that cannot be shown ({Path.GetExtension(file)}).");
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            CopilotLog.Warn($"capture_view: ExportImage refused view {view.Id.Value}", ex);
            throw new ToolException($"Revit could not picture '{view.Name}': {ex.Message} Try another view (a floor plan, elevation, section, 3D view or sheet).");
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            CopilotLog.Warn($"capture_view: ExportImage rejected the options for view {view.Id.Value}", ex);
            throw new ToolException($"Revit could not picture '{view.Name}': {ex.Message}");
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            CopilotLog.Warn($"capture_view: ExportImage failed for view {view.Id.Value}", ex);
            throw new ToolException($"Revit could not picture '{view.Name}' ({ex.GetType().Name}): {ex.Message}");
        }
        catch (IOException ex)
        {
            throw new ToolException($"The picture of '{view.Name}' could not be read from the temporary folder: {ex.Message}");
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                CopilotLog.Warn("capture_view: could not delete " + folder, ex);
            }
        }
    }

    /// <summary>
    /// What the picture shows: {id, name, kind, scale, level, detailLevel, crop, sheet number for sheets}. Plans (and 3D):
    /// crop {active, min, max, width, depth} in model coordinates; elevations / sections / details: crop {active, left, right,
    /// width, height, viewDepth, bottom, top} measured along the view's own axes.
    /// </summary>
    public static JsonObject Facts(View view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var json = new JsonObject
        {
            ["id"] = RevitIds.Text(view.Id),
            ["name"] = view.Name,
            ["kind"] = InspectLookup.KindKey(view.ViewType),
        };
        if (view is ViewSheet sheet)
        {
            json["sheetNumber"] = sheet.SheetNumber;
        }
        else
        {
            try
            {
                json["scale"] = "1:" + view.Scale.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                // No scale.
            }
        }

        if (view.GenLevel is { } level)
        {
            json["level"] = level.Name;
        }

        try
        {
            json["detailLevel"] = view.DetailLevel.ToString();
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            // No detail level (sheets, drafting views of some kinds).
        }

        if (view is not ViewSheet && Crop(view) is { } crop)
        {
            json["crop"] = crop;
        }

        return json;
    }

    private static JsonObject? Crop(View view)
    {
        try
        {
            if (!view.CropBoxActive || view.CropBox is not { } box)
            {
                return new JsonObject { ["active"] = false, ["note"] = "No crop region: the picture fits everything visible in the view." };
            }

            if (view.ViewType is ViewType.Elevation or ViewType.Section or ViewType.Detail)
            {
                // The crop box is in the view's own axes: X right on screen, Y up, Z towards the user. Model-axis spans
                // would mix the clip depth into the width (east/west elevations) or both (skewed sections).
                var transform = box.Transform;
                var left = transform.OfPoint(new XYZ(box.Min.X, box.Min.Y, box.Max.Z));
                var right = transform.OfPoint(new XYZ(box.Max.X, box.Min.Y, box.Max.Z));
                var (low, high) = ElementSummary.ModelExtents(box);
                return new JsonObject
                {
                    ["active"] = true,
                    ["left"] = RevitUnits.Point(left),
                    ["right"] = RevitUnits.Point(right),
                    ["width"] = RevitUnits.Length(box.Max.X - box.Min.X),
                    ["height"] = RevitUnits.Length(box.Max.Y - box.Min.Y),
                    ["viewDepth"] = RevitUnits.Length(box.Max.Z - box.Min.Z),
                    ["bottom"] = RevitUnits.Length(low.Z),
                    ["top"] = RevitUnits.Length(high.Z),
                };
            }

            var (min, max) = ElementSummary.ModelExtents(box);
            var json = new JsonObject
            {
                ["active"] = true,
                ["min"] = RevitUnits.Point(new XYZ(min.X, min.Y, 0)),
                ["max"] = RevitUnits.Point(new XYZ(max.X, max.Y, 0)),
                ["width"] = RevitUnits.Length(max.X - min.X),
                ["depth"] = RevitUnits.Length(max.Y - min.Y),
            };
            if (view.ViewType is ViewType.ThreeD)
            {
                json["bottom"] = RevitUnits.Length(min.Z);
                json["top"] = RevitUnits.Length(max.Z);
            }

            return json;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }

    // A crop region taller than wide is fitted vertically, so the longer side gets the requested pixels.
    private static bool IsTall(View view)
    {
        try
        {
            if (view is not ViewSheet && view.CropBoxActive && view.CropBox is { } box)
            {
                return box.Max.Y - box.Min.Y > box.Max.X - box.Min.X;
            }

            // No crop region (and sheets): the view's extent on paper.
            var outline = view.Outline;
            var width = outline.Max.U - outline.Min.U;
            var height = outline.Max.V - outline.Min.V;
            if (width > 1e-9 || height > 1e-9)
            {
                return height > width;
            }
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            // Sheets and some views have no crop box.
        }

        return false;
    }

    private static string? FindOutput(string folder, Document document, View view)
    {
        try
        {
            var expected = ImageExportOptions.GetFileName(document, view.Id);
            if (!string.IsNullOrWhiteSpace(expected))
            {
                foreach (var candidate in new[] { expected, Path.Combine(folder, expected), expected + ".png", Path.Combine(folder, expected + ".png") })
                {
                    if (Path.IsPathRooted(candidate) && File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or ArgumentException or NotSupportedException)
        {
            CopilotLog.Info("capture_view: the export file name is unknown: " + ex.Message);
        }

        return new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories)
            .Where(f => f.Extension.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg")
            .OrderByDescending(f => f.Length)
            .Select(f => f.FullName)
            .FirstOrDefault();
    }
}
