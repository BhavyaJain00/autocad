using System.Windows;
using System.Windows.Media;

namespace AcadCopilot.Plugin.Resources;

/// <summary>The panel's color theme (follows AutoCAD's light / dark UI theme, system variable COLORTHEME).</summary>
public enum PanelTheme
{
    /// <summary>AutoCAD light theme (COLORTHEME = 1).</summary>
    Light,

    /// <summary>AutoCAD dark theme (COLORTHEME = 0, AutoCAD's default).</summary>
    Dark,
}

/// <summary>
/// Builds the color palette resource dictionaries. Every style uses these keys through DynamicResource, so swapping the
/// dictionary re-themes a whole view. "Accent" fills buttons; "AccentText" is the accent for text and icons on panel and
/// card backgrounds. "SegmentTrack" / "SegmentSelected" draw two-way switches. "Recording" is the red of the listening
/// mic (white "RecordingForeground" on it, "RecordingSoft" behind the "Listening..." strip, "RecordingText" for red text
/// on panel backgrounds).
/// <para>
/// <see cref="Create"/> is the classic palette in AutoCAD 2027's own tones (Themes\DarkTheme.xbel / LightTheme.xbel: the
/// blue-gray #3B4453 palette body in the dark theme, #F2F2F2 and the #0160BF accent in the light theme), used by the Quick
/// Ask button and box that float over the drawing. <see cref="CreatePane"/> is the AI Copilot side panel's own look: a
/// near-black (or white) browser-style side panel with soft rounded cards, a deep-blue glow rising behind the message box
/// and the AI Copilot brand gradient (sky blue, violet, amber) on its logo.
/// </para>
/// </summary>
public static class PanelThemes
{
    /// <summary>Creates the classic AutoCAD-toned palette for <paramref name="theme"/> (Quick Ask windows).</summary>
    public static ResourceDictionary Create(PanelTheme theme) => Build(theme == PanelTheme.Dark ? Dark : Light, theme);

    /// <summary>
    /// Creates the side panel's palette for <paramref name="theme"/>: every key of <see cref="Create"/> (so the shared
    /// templates work) plus the panel's own keys: "ComposerBackground" / "ComposerBorder" (the message box card),
    /// "ChipBackground" / "ChipHover" (suggestion pills), "MenuBackground" / "MenuHover" / "MenuBorder" (pop-up menus),
    /// "PaneGlow" (the glow behind the message box), "BrandBrush" (the logo gradient) and "SendDisabled".
    /// </summary>
    public static ResourceDictionary CreatePane(PanelTheme theme)
    {
        var dark = theme == PanelTheme.Dark;
        var dictionary = Build(dark ? PaneDark : PaneLight, theme);
        dictionary["PaneGlow"] = Glow(dark);
        dictionary["BrandBrush"] = Brand();
        return dictionary;
    }

    private static ResourceDictionary Build((string Key, Color Color)[] palette, PanelTheme theme)
    {
        var dictionary = new ResourceDictionary();
        foreach (var (key, color) in palette)
        {
            dictionary[key + "Color"] = color;
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            dictionary[key] = brush;
        }

        dictionary["IsDarkTheme"] = theme == PanelTheme.Dark;
        return dictionary;
    }

    // A soft glow rising from the bottom edge (behind the message box): deep indigo / blue in the dark theme, pale blue
    // in the light theme, fading out towards the middle of the panel.
    private static Brush Glow(bool dark)
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 1.08),
            GradientOrigin = new Point(0.5, 1.08),
            RadiusX = 0.95,
            RadiusY = 0.95,
            GradientStops = dark
                ?
                [
                    new GradientStop(Color.FromArgb(0x7A, 0x2B, 0x3F, 0xA6), 0.0),
                    new GradientStop(Color.FromArgb(0x40, 0x1F, 0x3B, 0x86), 0.38),
                    new GradientStop(Color.FromArgb(0x14, 0x18, 0x2C, 0x63), 0.68),
                    new GradientStop(Color.FromArgb(0x00, 0x13, 0x13, 0x14), 1.0),
                ]
                :
                [
                    new GradientStop(Color.FromArgb(0xB0, 0xC9, 0xDC, 0xFF), 0.0),
                    new GradientStop(Color.FromArgb(0x60, 0xDC, 0xE8, 0xFF), 0.4),
                    new GradientStop(Color.FromArgb(0x1C, 0xE8, 0xF0, 0xFF), 0.7),
                    new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.0),
                ],
        };
        brush.Freeze();
        return brush;
    }

    // AI Copilot's own brand gradient: sky blue -> violet -> amber, corner to corner.
    private static Brush Brand()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0.05, 0.1),
            EndPoint = new Point(0.95, 0.95),
            GradientStops =
            [
                new GradientStop(Color.FromRgb(0x38, 0xBD, 0xF8), 0.0),
                new GradientStop(Color.FromRgb(0x8B, 0x5C, 0xF6), 0.55),
                new GradientStop(Color.FromRgb(0xF5, 0x9E, 0x0B), 1.0),
            ],
        };
        brush.Freeze();
        return brush;
    }

    private static readonly (string Key, Color Color)[] Light =
    [
        ("PanelBackground", Rgb(0xF2, 0xF2, 0xF2)),
        ("HeaderBackground", Rgb(0xFA, 0xFA, 0xFA)),
        ("SurfaceBackground", Rgb(0xFF, 0xFF, 0xFF)),
        ("SurfaceAltBackground", Rgb(0xE6, 0xE7, 0xE9)),
        ("HoverBackground", Rgb(0xDD, 0xEE, 0xFA)),
        ("PressedBackground", Rgb(0xC3, 0xDC, 0xF4)),
        ("LineBrush", Rgb(0xD8, 0xD8, 0xD8)),
        ("StrongLineBrush", Rgb(0xAE, 0xAE, 0xAE)),
        ("TextPrimary", Rgb(0x19, 0x19, 0x19)),
        ("TextSecondary", Rgb(0x46, 0x4C, 0x54)),
        ("TextMuted", Rgb(0x6E, 0x75, 0x7E)),
        ("Accent", Rgb(0x01, 0x60, 0xBF)),
        ("AccentHover", Rgb(0x01, 0x50, 0x9F)),
        ("AccentForeground", Rgb(0xFF, 0xFF, 0xFF)),
        ("AccentText", Rgb(0x01, 0x60, 0xBF)),
        ("AccentSoft", Rgb(0xE4, 0xF0, 0xFC)),
        ("AccentSoftLine", Rgb(0x9C, 0xC6, 0xEE)),
        ("UserBubble", Rgb(0xDC, 0xEB, 0xFA)),
        ("UserBubbleText", Rgb(0x10, 0x2A, 0x46)),
        ("Success", Rgb(0x1C, 0x8A, 0x3C)),
        ("SuccessSoft", Rgb(0xE3, 0xF4, 0xE8)),
        ("Danger", Rgb(0xC4, 0x2B, 0x2B)),
        ("DangerSoft", Rgb(0xFC, 0xEB, 0xEB)),
        ("DangerLine", Rgb(0xED, 0xB5, 0xB5)),
        ("Warning", Rgb(0x9A, 0x5A, 0x00)),
        ("WarningSoft", Rgb(0xFF, 0xF3, 0xDE)),
        ("WarningLine", Rgb(0xED, 0xCB, 0x8E)),
        ("InputBackground", Rgb(0xFF, 0xFF, 0xFF)),
        ("CodeBackground", Rgb(0xF0, 0xF1, 0xF3)),
        ("ScrollThumb", Rgb(0xBA, 0xBA, 0xBA)),
        ("FocusBrush", Rgb(0x41, 0x95, 0xDB)),
        ("ShadowColorBrush", Rgb(0x10, 0x18, 0x28)),
        ("SegmentTrack", Rgb(0xE4, 0xE5, 0xE8)),
        ("SegmentSelected", Rgb(0xFF, 0xFF, 0xFF)),
        ("Recording", Rgb(0xD9, 0x30, 0x30)),
        ("RecordingForeground", Rgb(0xFF, 0xFF, 0xFF)),
        ("RecordingSoft", Rgb(0xFD, 0xEC, 0xEC)),
        ("RecordingText", Rgb(0xB4, 0x23, 0x23)),
    ];

    private static readonly (string Key, Color Color)[] Dark =
    [
        ("PanelBackground", Rgb(0x3B, 0x44, 0x53)),
        ("HeaderBackground", Rgb(0x35, 0x3D, 0x4B)),
        ("SurfaceBackground", Rgb(0x45, 0x4F, 0x61)),
        ("SurfaceAltBackground", Rgb(0x31, 0x38, 0x45)),
        ("HoverBackground", Rgb(0x4E, 0x5A, 0x6E)),
        ("PressedBackground", Rgb(0x58, 0x65, 0x7B)),
        ("LineBrush", Rgb(0x2E, 0x34, 0x40)),
        ("StrongLineBrush", Rgb(0x6E, 0x7A, 0x8E)),
        ("TextPrimary", Rgb(0xF2, 0xF4, 0xF7)),
        ("TextSecondary", Rgb(0xC5, 0xCD, 0xD8)),
        ("TextMuted", Rgb(0xA2, 0xAC, 0xBA)),
        ("Accent", Rgb(0x06, 0x96, 0xD7)),
        ("AccentHover", Rgb(0x1E, 0xA8, 0xE6)),
        ("AccentForeground", Rgb(0xFF, 0xFF, 0xFF)),
        ("AccentText", Rgb(0x7A, 0xB9, 0xFF)),
        ("AccentSoft", Rgb(0x3D, 0x57, 0x72)),
        ("AccentSoftLine", Rgb(0x4F, 0x86, 0xB3)),
        ("UserBubble", Rgb(0x41, 0x5E, 0x80)),
        ("UserBubbleText", Rgb(0xF3, 0xF7, 0xFC)),
        ("Success", Rgb(0x62, 0xC9, 0x80)),
        ("SuccessSoft", Rgb(0x36, 0x51, 0x45)),
        ("Danger", Rgb(0xF2, 0x84, 0x84)),
        ("DangerSoft", Rgb(0x52, 0x3C, 0x46)),
        ("DangerLine", Rgb(0x8C, 0x4E, 0x58)),
        ("Warning", Rgb(0xF2, 0xBA, 0x55)),
        ("WarningSoft", Rgb(0x50, 0x48, 0x3A)),
        ("WarningLine", Rgb(0x8E, 0x75, 0x44)),
        ("InputBackground", Rgb(0x32, 0x39, 0x46)),
        ("CodeBackground", Rgb(0x36, 0x3E, 0x4C)),
        ("ScrollThumb", Rgb(0x5E, 0x69, 0x7B)),
        ("FocusBrush", Rgb(0x38, 0xAB, 0xDF)),
        ("ShadowColorBrush", Rgb(0x00, 0x00, 0x00)),
        ("SegmentTrack", Rgb(0x2A, 0x30, 0x3A)),
        ("SegmentSelected", Rgb(0x4E, 0x5A, 0x6E)),
        ("Recording", Rgb(0xE5, 0x48, 0x4D)),
        ("RecordingForeground", Rgb(0xFF, 0xFF, 0xFF)),
        ("RecordingSoft", Rgb(0x55, 0x3C, 0x46)),
        ("RecordingText", Rgb(0xFF, 0x9B, 0x9B)),
    ];

    // The side panel, dark: near-black body, #1E1F20 cards, light-blue accent with dark text on it.
    private static readonly (string Key, Color Color)[] PaneDark =
    [
        ("PanelBackground", Rgb(0x13, 0x13, 0x14)),
        ("HeaderBackground", Rgb(0x13, 0x13, 0x14)),
        ("SurfaceBackground", Rgb(0x1E, 0x1F, 0x20)),
        ("SurfaceAltBackground", Rgb(0x28, 0x2A, 0x2C)),
        ("HoverBackground", Rgb(0x2B, 0x2C, 0x2F)),
        ("PressedBackground", Rgb(0x37, 0x39, 0x3C)),
        ("LineBrush", Rgb(0x2D, 0x2F, 0x32)),
        ("StrongLineBrush", Rgb(0x47, 0x4A, 0x4E)),
        ("TextPrimary", Rgb(0xE3, 0xE3, 0xE3)),
        ("TextSecondary", Rgb(0xC4, 0xC7, 0xC5)),
        ("TextMuted", Rgb(0x8E, 0x91, 0x8F)),
        ("Accent", Rgb(0xA8, 0xC7, 0xFA)),
        ("AccentHover", Rgb(0xC2, 0xD7, 0xFB)),
        ("AccentForeground", Rgb(0x06, 0x2E, 0x6F)),
        ("AccentText", Rgb(0xA8, 0xC7, 0xFA)),
        ("AccentSoft", Rgb(0x1F, 0x2B, 0x40)),
        ("AccentSoftLine", Rgb(0x35, 0x50, 0x7E)),
        ("UserBubble", Rgb(0x30, 0x31, 0x34)),
        ("UserBubbleText", Rgb(0xE8, 0xEA, 0xED)),
        ("Success", Rgb(0x6D, 0xD5, 0x8C)),
        ("SuccessSoft", Rgb(0x1B, 0x2E, 0x22)),
        ("Danger", Rgb(0xF2, 0xA0, 0x9B)),
        ("DangerSoft", Rgb(0x34, 0x1D, 0x1D)),
        ("DangerLine", Rgb(0x66, 0x33, 0x33)),
        ("Warning", Rgb(0xF6, 0xC5, 0x6A)),
        ("WarningSoft", Rgb(0x30, 0x29, 0x18)),
        ("WarningLine", Rgb(0x62, 0x50, 0x26)),
        ("InputBackground", Rgb(0x1E, 0x1F, 0x20)),
        ("CodeBackground", Rgb(0x28, 0x2A, 0x2C)),
        ("ScrollThumb", Rgb(0x3E, 0x40, 0x43)),
        ("FocusBrush", Rgb(0xA8, 0xC7, 0xFA)),
        ("ShadowColorBrush", Rgb(0x00, 0x00, 0x00)),
        ("SegmentTrack", Rgb(0x28, 0x2A, 0x2C)),
        ("SegmentSelected", Rgb(0x3A, 0x3C, 0x40)),
        ("Recording", Rgb(0xE5, 0x48, 0x4D)),
        ("RecordingForeground", Rgb(0xFF, 0xFF, 0xFF)),
        ("RecordingSoft", Rgb(0x35, 0x1E, 0x21)),
        ("RecordingText", Rgb(0xF2, 0xA0, 0x9B)),
        ("ComposerBackground", Rgb(0x1E, 0x1F, 0x20)),
        ("ComposerBorder", Rgb(0x33, 0x35, 0x38)),
        ("ChipBackground", Rgb(0x1E, 0x1F, 0x20)),
        ("ChipHover", Rgb(0x2B, 0x2D, 0x30)),
        ("MenuBackground", Rgb(0x1E, 0x1F, 0x20)),
        ("MenuHover", Rgb(0x2F, 0x31, 0x34)),
        ("MenuBorder", Rgb(0x33, 0x35, 0x38)),
        ("SendDisabled", Rgb(0x2B, 0x2C, 0x2F)),
    ];

    // The side panel, light: white body, #F0F4F9 cards, deep blue accent with white text on it.
    private static readonly (string Key, Color Color)[] PaneLight =
    [
        ("PanelBackground", Rgb(0xFF, 0xFF, 0xFF)),
        ("HeaderBackground", Rgb(0xFF, 0xFF, 0xFF)),
        ("SurfaceBackground", Rgb(0xF0, 0xF4, 0xF9)),
        ("SurfaceAltBackground", Rgb(0xE4, 0xE9, 0xF0)),
        ("HoverBackground", Rgb(0xE9, 0xEE, 0xF5)),
        ("PressedBackground", Rgb(0xDB, 0xE3, 0xEE)),
        ("LineBrush", Rgb(0xE0, 0xE4, 0xEA)),
        ("StrongLineBrush", Rgb(0xC0, 0xC5, 0xCC)),
        ("TextPrimary", Rgb(0x1F, 0x1F, 0x1F)),
        ("TextSecondary", Rgb(0x44, 0x47, 0x46)),
        ("TextMuted", Rgb(0x74, 0x77, 0x75)),
        ("Accent", Rgb(0x1A, 0x5F, 0xD6)),
        ("AccentHover", Rgb(0x14, 0x4C, 0xAE)),
        ("AccentForeground", Rgb(0xFF, 0xFF, 0xFF)),
        ("AccentText", Rgb(0x1A, 0x5F, 0xD6)),
        ("AccentSoft", Rgb(0xDD, 0xE8, 0xFC)),
        ("AccentSoftLine", Rgb(0xA9, 0xC5, 0xF5)),
        ("UserBubble", Rgb(0xE9, 0xEE, 0xF6)),
        ("UserBubbleText", Rgb(0x1F, 0x1F, 0x1F)),
        ("Success", Rgb(0x14, 0x7A, 0x34)),
        ("SuccessSoft", Rgb(0xE6, 0xF4, 0xEA)),
        ("Danger", Rgb(0xB3, 0x26, 0x1E)),
        ("DangerSoft", Rgb(0xFC, 0xEE, 0xEE)),
        ("DangerLine", Rgb(0xF0, 0xC2, 0xBF)),
        ("Warning", Rgb(0x8C, 0x5A, 0x00)),
        ("WarningSoft", Rgb(0xFE, 0xF6, 0xE0)),
        ("WarningLine", Rgb(0xF0, 0xD5, 0x8E)),
        ("InputBackground", Rgb(0xFF, 0xFF, 0xFF)),
        ("CodeBackground", Rgb(0xE6, 0xEA, 0xF0)),
        ("ScrollThumb", Rgb(0xC9, 0xCD, 0xD2)),
        ("FocusBrush", Rgb(0x1A, 0x5F, 0xD6)),
        ("ShadowColorBrush", Rgb(0x1A, 0x22, 0x33)),
        ("SegmentTrack", Rgb(0xE4, 0xE9, 0xF0)),
        ("SegmentSelected", Rgb(0xFF, 0xFF, 0xFF)),
        ("Recording", Rgb(0xD9, 0x30, 0x25)),
        ("RecordingForeground", Rgb(0xFF, 0xFF, 0xFF)),
        ("RecordingSoft", Rgb(0xFC, 0xE8, 0xE6)),
        ("RecordingText", Rgb(0xB3, 0x26, 0x1E)),
        ("ComposerBackground", Rgb(0xF0, 0xF4, 0xF9)),
        ("ComposerBorder", Rgb(0xDD, 0xE3, 0xEB)),
        ("ChipBackground", Rgb(0xF0, 0xF4, 0xF9)),
        ("ChipHover", Rgb(0xE2, 0xE8, 0xF1)),
        ("MenuBackground", Rgb(0xFF, 0xFF, 0xFF)),
        ("MenuHover", Rgb(0xEE, 0xF2, 0xF7)),
        ("MenuBorder", Rgb(0xDD, 0xE2, 0xE9)),
        ("SendDisabled", Rgb(0xE4, 0xE9, 0xF0)),
    ];

    private static Color Rgb(byte r, byte g, byte b) => Color.FromRgb(r, g, b);
}
