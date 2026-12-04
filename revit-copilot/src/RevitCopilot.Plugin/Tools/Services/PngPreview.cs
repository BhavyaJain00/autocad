using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace RevitCopilot.Plugin.Tools.Services;

/// <summary>
/// A smaller copy of a PNG for the chat preview (WPF imaging on a short-lived STA thread, so neither Revit's thread nor
/// the thread pool is involved). No Revit types.
/// </summary>
internal static class PngPreview
{
    /// <summary>Widest preview (pixels).</summary>
    public const int MaxWidth = 1600;

    /// <summary>Largest preview attached to a result (bytes).</summary>
    public const int MaxBytes = 3 * 1024 * 1024;

    /// <summary>
    /// <paramref name="png"/> itself when it is at most <see cref="MaxWidth"/> wide and <see cref="MaxBytes"/> long,
    /// otherwise a copy scaled to <see cref="MaxWidth"/>; null when it cannot be read or stays too large.
    /// </summary>
    public static byte[]? Create(byte[] png, int width)
    {
        ArgumentNullException.ThrowIfNull(png);
        if (width <= MaxWidth && png.Length <= MaxBytes)
        {
            return png;
        }

        byte[]? result = null;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = Scale(png, MaxWidth);
            }
            catch (Exception ex)
            {
                // Never let a decoding problem escape this thread (it would end Revit): no preview instead.
                error = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        })
        {
            IsBackground = true,
            Name = "AI Copilot PNG preview",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(30)) || error is not null || result is null)
        {
            return null;
        }

        return result.Length <= MaxBytes ? result : null;
    }

    private static byte[] Scale(byte[] png, int maxWidth)
    {
        using var input = new MemoryStream(png, writable: false);
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapSource frame = decoder.Frames[0];
        if (frame.PixelWidth > maxWidth)
        {
            var factor = maxWidth / (double)frame.PixelWidth;
            frame = new TransformedBitmap(frame, new ScaleTransform(factor, factor));
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(frame));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }
}
