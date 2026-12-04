using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using RevitCopilot.Core;
using RevitCopilot.Core.Presentation;
using RevitCopilot.Core.Tools;

namespace RevitCopilot.Plugin.Tools.Services;

/// <summary>
/// export_view_png: Document.ExportImage of one view into a private temporary folder, then moved to
/// Documents\RevitCopilot Exports\&lt;name&gt;_&lt;yyyyMMdd-HHmmss&gt;.png (never overwriting), with a preview image for the chat.
/// </summary>
internal static class ViewPngExporter
{
    /// <summary>export_view_png.</summary>
    public static async Task<ToolResult> ExportAsync(ToolContext context, JsonObject arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var args = new ToolArguments(arguments);
        var width = (int)Math.Clamp(args.GetLong("width_px", ServicesDefinitions.DefaultExportWidth), ServicesDefinitions.MinExportWidth, ServicesDefinitions.MaxExportWidth);
        var fileName = args.GetStringOrNull("file_name");
        string folder;
        string temp;
        try
        {
            folder = Directory.CreateDirectory(ExportFiles.Folder).FullName;
            temp = Directory.CreateDirectory(Path.Combine(AppPaths.Root, "tmp", "png-" + Guid.NewGuid().ToString("N"))).FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ToolException("Could not prepare the export folder " + ExportFiles.Folder + ": " + ex.Message);
        }

        try
        {
            var view = args.Node("view");
            var (viewName, viewLabel, viewId, exported) = await context.ReadAsync(document => Export(document, view, temp, width), cancellationToken).ConfigureAwait(false);
            var baseName = ExportFiles.SafeBaseName(fileName, viewName);
            string file;
            try
            {
                file = ExportFiles.NewPath(folder, baseName, DateTimeOffset.Now, File.Exists);
                File.Move(exported, file, overwrite: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ToolException($"The picture could not be saved in {folder}: {ex.Message}");
            }

            var bytes = await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
            ToolImage.TryReadPngSize(bytes, out var pixelWidth, out var pixelHeight);
            var preview = PngPreview.Create(bytes, pixelWidth);
            var data = new JsonObject
            {
                ["file"] = file,
                ["folder"] = folder,
                ["view"] = viewLabel,
                ["viewId"] = viewId,
                ["widthPx"] = pixelWidth,
                ["heightPx"] = pixelHeight,
                ["bytes"] = bytes.Length,
            };
            var message = string.Create(CultureInfo.InvariantCulture, $"Saved {viewLabel} as {file} ({pixelWidth} x {pixelHeight} px).");
            if (preview is null)
            {
                message += " (No preview: the picture is too large to show here.)";
            }

            context.Log(message);
            var result = ToolResult.Ok(message, data);
            return preview is null ? result : result with { Images = [ToolImage.FromPng(preview)] };
        }
        finally
        {
            try
            {
                Directory.Delete(temp, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                context.Warn("Could not delete the temporary export folder " + temp, ex);
            }
        }
    }

    private static (string Name, string Label, string Id, string File) Export(Document document, JsonNode? viewNode, string folder, int width)
    {
        var view = ServiceViews.Resolve(document, viewNode);
        if (view.IsTemplate || view is ViewSchedule || view.ViewType is ViewType.Schedule or ViewType.ProjectBrowser or ViewType.SystemBrowser or ViewType.Internal or ViewType.Undefined)
        {
            throw new ToolException($"{ServiceViews.Describe(view)} cannot be exported as a picture; pass a plan, elevation, section, 3D view or sheet.");
        }

        var options = new ImageExportOptions
        {
            ExportRange = ExportRange.SetOfViews,
            FilePath = Path.Combine(folder, "export"),
            HLRandWFViewsFileType = ImageFileType.PNG,
            ShadowViewsFileType = ImageFileType.PNG,
            ImageResolution = ImageResolution.DPI_150,
            ZoomType = ZoomFitType.FitToPage,
            FitDirection = FitDirectionType.Horizontal,
            PixelSize = width,
        };
        options.SetViewsAndSheets([view.Id]);
        try
        {
            document.ExportImage(options);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            throw new ToolException($"Revit could not export {ServiceViews.Describe(view)} as a picture: {ex.Message}");
        }

        var png = Directory.EnumerateFiles(folder, "*.png").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            ?? throw new ToolException($"Revit exported no picture of {ServiceViews.Describe(view)} (an empty view or a view that cannot be printed?).");
        return (view.Name, ServiceViews.Describe(view), RevitIds.Text(view.Id), png);
    }
}
