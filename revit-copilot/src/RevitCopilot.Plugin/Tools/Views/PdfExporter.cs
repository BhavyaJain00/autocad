using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core.Presentation;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.Plugin.Tools.Views;

/// <summary>
/// export_pdf: sheets or views to PDF with Revit's own PDF exporter (Document.Export with PDFExportOptions) into
/// Documents\RevitCopilot Exports, one combined file by default; never overwrites (adds _2, _3 ...). API context, outside
/// any transaction.
/// </summary>
internal static class PdfExporter
{
    /// <summary>Paper words accepted besides "sheet" (= the sheet's own size).</summary>
    public static readonly string[] Papers = ["sheet", "A4", "A3", "A2", "A1", "A0", "ARCH_A", "ARCH_B", "ARCH_C", "ARCH_D", "ARCH_E", "ARCH_E1", "ANSI_A", "ANSI_B", "ANSI_C", "ANSI_D", "ANSI_E"];

    /// <summary>The export folder (created when missing).</summary>
    /// <exception cref="ToolException">The folder cannot be created.</exception>
    public static string Folder()
    {
        try
        {
            return Directory.CreateDirectory(ExportFiles.Folder).FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new ToolException("Could not prepare the export folder " + ExportFiles.Folder + ": " + ex.Message);
        }
    }

    /// <summary>A file name (no extension) in <paramref name="folder"/> that does not exist yet: name, name_2, name_3 ...</summary>
    public static string FreeName(string folder, string baseName, ISet<string> reserved)
    {
        var name = baseName;
        for (var n = 2; File.Exists(Path.Combine(folder, name + ".pdf")) || reserved.Contains(name); n++)
        {
            name = baseName + "_" + n.ToString(CultureInfo.InvariantCulture);
        }

        reserved.Add(name);
        return name;
    }

    /// <summary>A safe base name from the AI's file name, or "&lt;model&gt;_&lt;yyyy-MM-dd&gt;".</summary>
    public static string BaseName(string? fileName, string modelTitle)
    {
        var name = fileName?.Trim();
        if (!string.IsNullOrEmpty(name) && name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        if (!string.IsNullOrWhiteSpace(name))
        {
            return ExportFiles.SafeBaseName(Path.GetFileName(name), null);
        }

        var model = Path.GetFileNameWithoutExtension(modelTitle);
        return ExportFiles.SafeBaseName(model, null) + "_" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    /// <summary>Exports <paramref name="views"/>; returns {file(s), folder, pages, items}.</summary>
    /// <exception cref="ToolException">Revit could not export, or no file appeared.</exception>
    public static JsonObject Export(Document doc, IReadOnlyList<View> views, string folder, string baseName, bool combine, string? paper, string? zoom, string? color)
    {
        if (doc.IsModifiable)
        {
            throw new ToolException("Revit is in the middle of a change; export the PDF again in a moment.");
        }

        var options = new PDFExportOptions
        {
            Combine = true,
            HideCropBoundaries = true,
            HideScopeBoxes = true,
            HideReferencePlane = true,
            HideUnreferencedViewTags = true,
            StopOnError = false,
        };
        try
        {
            options.SetExportInBackground(false);
        }
        catch (Exception ex) when (ViewLookup.IsRevitError(ex))
        {
            // Older behaviour: foreground export anyway.
        }

        options.ColorDepth = (color ?? "color").Trim().ToLowerInvariant() switch
        {
            "grayscale" or "grey" or "gray" => ColorDepthType.GrayScale,
            "black_white" or "bw" or "black" => ColorDepthType.BlackLine,
            _ => ColorDepthType.Color,
        };
        var paperWord = (paper ?? "sheet").Trim().ToUpperInvariant().Replace(' ', '_').Replace('-', '_');
        if (paperWord != "SHEET")
        {
            var name = paperWord.StartsWith('A') && paperWord.Length == 2 ? "ISO_" + paperWord : paperWord;
            if (!Enum.TryParse<ExportPaperFormat>(name, ignoreCase: true, out var format))
            {
                throw new ToolException($"paper must be one of {string.Join(", ", Papers)} (\"sheet\" = each sheet's own size).");
            }

            options.PaperFormat = format;
            options.PaperPlacement = PaperPlacementType.Center;
            options.PaperOrientation = PageOrientationType.Auto;
            if (string.Equals(zoom, "100", StringComparison.Ordinal) || string.Equals(zoom, "100%", StringComparison.Ordinal))
            {
                options.ZoomType = ZoomType.Zoom;
                options.ZoomPercentage = 100;
            }
            else
            {
                options.ZoomType = ZoomType.FitToPage;
            }
        }

        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<string>();
        var batches = new List<(string Stem, IReadOnlyList<View> Batch)>();
        if (combine)
        {
            batches.Add((baseName, views));
        }
        else
        {
            batches.AddRange(views.Select(v => (baseName + " - " + ExportFiles.SafeBaseName(Label(v), null), (IReadOnlyList<View>)new[] { v })));
        }

        var failed = new List<string>();
        var pages = 0;
        foreach (var (stem, batch) in batches)
        {
            var name = FreeName(folder, stem, reserved);
            options.FileName = name;
            bool ok;
            try
            {
                IList<ElementId> ids = batch.Select(v => v.Id).ToList();
                ok = doc.Export(folder, ids, options);
            }
            catch (Exception ex) when (ViewLookup.IsRevitError(ex))
            {
                throw new ToolException($"Revit could not export the PDF: {ex.Message.Trim()} (is a PDF with that name open in a viewer?)", ex);
            }

            var path = Path.Combine(folder, name + ".pdf");
            if (File.Exists(path))
            {
                files.Add(path);
                pages += batch.Count;
            }

            if (!ok || !File.Exists(path))
            {
                failed.Add(string.Join(", ", batch.Select(Label)));
            }
        }

        if (files.Count == 0)
        {
            throw new ToolException($"Revit finished but no PDF appeared in {folder}. Check that the sheets have views on them, then try again.");
        }

        var result = new JsonObject
        {
            ["file"] = files[0],
            ["folder"] = folder,
            ["files"] = ViewText.Strings(files),
            ["combined"] = combine,
            ["batches"] = batches.Count,
            ["pages"] = pages,
            ["items"] = ViewText.Strings(views.Select(Label)),
        };

        if (failed.Count > 0)
        {
            result["failed"] = ViewText.Strings(failed);
        }

        return result;
    }

    /// <summary>"A-101 GROUND FLOOR PLAN" for sheets, the view name otherwise.</summary>
    public static string Label(View view) => view is ViewSheet sheet ? sheet.SheetNumber + " " + sheet.Name : view.Name;
}
