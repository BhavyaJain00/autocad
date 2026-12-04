using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitCopilot.Core.Diagnostics;
using RevitCopilot.Plugin.QuickAsk;
using RevitCopilot.Plugin.Revit;
using Color = System.Windows.Media.Color;
using FormattedText = System.Windows.Media.FormattedText;
using Point = System.Windows.Point;

namespace RevitCopilot.Plugin.Commands;

/// <summary>
/// Ribbon "Quick Ask": opens the Quick Ask box over the active view (next to the cursor when it is in the view, else
/// under the floating AI button). Users can give it a Revit keyboard shortcut (View > User Interface > Keyboard
/// Shortcuts) besides Quick Ask's own Ctrl+Shift+Space. The request goes to the chat of the active model; the side
/// panel stays as it is. Available when a model is open.
/// </summary>
[Transaction(TransactionMode.ReadOnly)]
[Regeneration(RegenerationOption.Manual)]
public sealed class QuickAskCommand : IExternalCommand
{
    /// <inheritdoc />
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            if (QuickAskService.OpenFromCommand(commandData.Application, out var problem))
            {
                return Result.Succeeded;
            }

            TaskDialog.Show("AI Copilot", "Quick Ask: " + problem);
            return Result.Cancelled;
        }
        catch (Exception ex)
        {
            CopilotLog.Error("Quick Ask command failed", ex);
            message = ex.Message;
            return Result.Failed;
        }
    }
}

/// <summary>Ribbon "AI Button": shows the floating AI button over the active view when hidden, hides it when shown.</summary>
[Transaction(TransactionMode.ReadOnly)]
[Regeneration(RegenerationOption.Manual)]
public sealed class ToggleAiButtonCommand : IExternalCommand
{
    /// <inheritdoc />
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        try
        {
            var shown = QuickAskService.ToggleButton();
            CopilotLog.Info($"Quick Ask: floating AI button {(shown ? "shown" : "hidden")} from the ribbon.");
            if (!QuickAskService.IsRunning)
            {
                TaskDialog.Show("AI Copilot", "Quick Ask is not running, so the AI button cannot show now (see AI Copilot tab > Status and the log). The setting was saved.");
            }

            return Result.Succeeded;
        }
        catch (Exception ex)
        {
            CopilotLog.Error("AI Button command failed", ex);
            message = ex.Message;
            return Result.Failed;
        }
    }
}

/// <summary>
/// The Quick Ask buttons of the "AI Copilot" ribbon panel (added after "AI Copilot" by <see cref="HostServices"/>) and
/// the AI Button's on / off look, kept in step with the setting (ribbon, the button's menu, the panel's Settings).
/// </summary>
internal static class QuickAskRibbon
{
    /// <summary>Internal name of the Quick Ask button (Revit keys keyboard shortcuts on the command, not the text).</summary>
    public const string AskButtonName = "RevitCopilot.QuickAsk";

    /// <summary>Internal name of the AI Button toggle.</summary>
    public const string ToggleButtonName = "RevitCopilot.AiButton";

    private static RibbonButton? _toggle;

    /// <summary>The two push buttons (OnStartup, while the ribbon is built).</summary>
    public static void AddButtons(string assemblyPath, string availabilityClass, List<PushButtonData> buttons)
    {
        var shortcut = QuickAskOptions.Shared.Shortcut;
        buttons.Add(new PushButtonData(AskButtonName, "Quick Ask", assemblyPath, typeof(QuickAskCommand).FullName)
        {
            ToolTip = $"Ask the AI right here, over the view ({shortcut}).",
            LongDescription = "Opens a small box over the active view: type or speak what you want (Pick point adds a point, the selection goes along). "
                + "The request runs in the chat of this model without opening the panel; a bubble next to the AI button shows the progress, with Undo when it is done. "
                + "You can also give this button a Revit keyboard shortcut (View > User Interface > Keyboard Shortcuts).",
            Image = QuickAskIcons.Ask(16),
            LargeImage = QuickAskIcons.Ask(32),

            // No availability class: Revit enables it only while a model is open.
        });

        var shown = QuickAskOptions.Shared.ShowButton;
        buttons.Add(new PushButtonData(ToggleButtonName, "AI Button", assemblyPath, typeof(ToggleAiButtonCommand).FullName)
        {
            ToolTip = ToggleToolTip(shown),
            LongDescription = $"The round AI button sits in the top-right corner of the active view. Click it (or press {shortcut}) to ask the AI right there. "
                + "Hiding it keeps the shortcut and the Quick Ask button working.",
            Image = QuickAskIcons.Button(16, shown),
            LargeImage = QuickAskIcons.Button(32, shown),
            AvailabilityClassName = availabilityClass,
        });
    }

    /// <summary>Finds the AI Button on the ribbon so its look can follow the setting. Main thread.</summary>
    public static void Attach(UIApplication app)
    {
        try
        {
            foreach (var panel in app.GetRibbonPanels(RevitApp.RibbonTabName))
            {
                foreach (var item in panel.GetItems())
                {
                    if (item is RibbonButton button && string.Equals(item.Name, ToggleButtonName, StringComparison.Ordinal))
                    {
                        _toggle = button;
                    }
                }
            }

            Update();
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Quick Ask: the AI Button on the ribbon was not found", ex);
        }
    }

    /// <summary>Shows on the ribbon whether the floating button is on. Main thread.</summary>
    public static void Update()
    {
        if (_toggle is not { } toggle)
        {
            return;
        }

        try
        {
            var shown = QuickAskOptions.Shared.ShowButton;
            toggle.ToolTip = ToggleToolTip(shown);
            toggle.Image = QuickAskIcons.Button(16, shown);
            toggle.LargeImage = QuickAskIcons.Button(32, shown);
        }
        catch (Exception ex)
        {
            CopilotLog.Warn("Quick Ask: could not update the AI Button on the ribbon", ex);
            _toggle = null;
        }
    }

    private static string ToggleToolTip(bool shown) => shown
        ? "The floating AI button is shown over the view. Click to hide it."
        : "The floating AI button is hidden. Click to show it over the view again.";
}

/// <summary>Draws the Quick Ask ribbon icons in code (no image files): a round AI button, greyed when it is off.</summary>
internal static class QuickAskIcons
{
    /// <summary>Quick Ask: a round button with a speech tail and a spark.</summary>
    public static BitmapSource Ask(int size) => Render(size, dc =>
    {
        var fill = Gradient(on: true);
        var radius = size * 0.4;
        var center = new Point(size * 0.46, size * 0.46);
        var bubble = new StreamGeometry();
        using (var g = bubble.Open())
        {
            g.BeginFigure(new Point(center.X - (radius * 0.45), center.Y + (radius * 0.85)), true, true);
            g.LineTo(new Point(size * 0.12, size * 0.96), true, false);
            g.LineTo(new Point(center.X - (radius * 0.9), center.Y + (radius * 0.35)), true, false);
        }

        bubble.Freeze();
        dc.DrawGeometry(fill, null, bubble);
        dc.DrawEllipse(fill, null, center, radius, radius);
        Spark(dc, new Point(center.X, center.Y), size * 0.2, Brushes.White);
        Spark(dc, new Point(size * 0.86, size * 0.16), size * 0.1, new SolidColorBrush(Color.FromRgb(0x5B, 0x5B, 0xF0)));
    });

    /// <summary>AI Button: the round "AI" button; greyed and struck through when <paramref name="on"/> is false.</summary>
    public static BitmapSource Button(int size, bool on) => Render(size, dc =>
    {
        var radius = (size / 2.0) - 1;
        var center = new Point(size / 2.0, size / 2.0);
        dc.DrawEllipse(Gradient(on), null, center, radius, radius);
        var text = new FormattedText(
            "AI",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
            size * 0.42,
            Brushes.White,
            1.0);
        dc.DrawText(text, new Point((size - text.Width) / 2, ((size - text.Height) / 2) + (size * 0.02)));
        if (!on)
        {
            var pen = new Pen(new SolidColorBrush(Color.FromRgb(0xD0, 0x3B, 0x3B)), Math.Max(1.5, size * 0.09));
            pen.Freeze();
            dc.DrawLine(pen, new Point(size * 0.18, size * 0.82), new Point(size * 0.82, size * 0.18));
        }
    });

    private static Brush Gradient(bool on)
    {
        var brush = on
            ? new LinearGradientBrush(Color.FromRgb(0x5B, 0x5B, 0xF0), Color.FromRgb(0x2E, 0x8B, 0xE6), 45)
            : new LinearGradientBrush(Color.FromRgb(0x9A, 0x9A, 0xA6), Color.FromRgb(0x7A, 0x7F, 0x8A), 45);
        brush.Freeze();
        return brush;
    }

    private static void Spark(DrawingContext dc, Point center, double spark, Brush brush)
    {
        var star = new StreamGeometry();
        using (var g = star.Open())
        {
            g.BeginFigure(new Point(center.X, center.Y - spark), true, true);
            g.LineTo(new Point(center.X + (spark * 0.3), center.Y - (spark * 0.3)), true, false);
            g.LineTo(new Point(center.X + spark, center.Y), true, false);
            g.LineTo(new Point(center.X + (spark * 0.3), center.Y + (spark * 0.3)), true, false);
            g.LineTo(new Point(center.X, center.Y + spark), true, false);
            g.LineTo(new Point(center.X - (spark * 0.3), center.Y + (spark * 0.3)), true, false);
            g.LineTo(new Point(center.X - spark, center.Y), true, false);
            g.LineTo(new Point(center.X - (spark * 0.3), center.Y - (spark * 0.3)), true, false);
        }

        star.Freeze();
        dc.DrawGeometry(brush, null, star);
    }

    private static BitmapSource Render(int size, Action<DrawingContext> draw)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            draw(dc);
        }

        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}
