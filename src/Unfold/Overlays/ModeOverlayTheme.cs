using System;
using System.Windows;
using System.Windows.Media;
using Unfold.Capture;
using Unfold.Models;
using Unfold.UI;

namespace Unfold.Overlays;

public sealed record ModeHighlightColors(
    Color GlassTop,
    Color GlassMid,
    Color GlassBottom,
    Color RimTop,
    Color RimMid,
    Color RimBottom,
    Color CenterLine,
    Color ChosenText);

// Derives the mode switcher and toast colors from the user's appearance so every preset and custom palette stays readable.
public sealed class ModeOverlayTheme
{
    // Same perceived-luminance split as ThemeApplicator so overlays agree with the rest of the themed UI.
    private const double LightLuminanceCutoff = 0.55;
    private const double MinTextContrast = 4.5;
    private const double MinChosenContrast = 5.0;
    private const double PreferredLightChosenContrast = 5.5;
    private const int ContrastSteps = 20;

    private static readonly Color FallbackSurface = Color.FromArgb(0xF5, 0x1C, 0x1D, 0x22);
    private static readonly Color FallbackElevated = Color.FromArgb(0xFF, 0x24, 0x26, 0x2E);
    private static readonly Color FallbackWindowBg = Color.FromArgb(0xFF, 0x16, 0x17, 0x1B);
    private static readonly Color FallbackBorder = Color.FromArgb(0xFF, 0x31, 0x34, 0x40);
    private static readonly Color FallbackText = Color.FromArgb(0xFF, 0xF3, 0xF4, 0xF6);

    private static readonly Color DarkFallbackInk = Color.FromRgb(0xF5, 0xF6, 0xFA);
    private static readonly Color LightFallbackInk = Color.FromRgb(0x18, 0x1A, 0x22);
    private static readonly Color LightChosenFallback = Color.FromRgb(0x14, 0x16, 0x1D);
    private static readonly Color LightAccentTarget = Color.FromRgb(0x12, 0x14, 0x1A);
    private static readonly Color ExplainLightAccent = Color.FromRgb(0x0D, 0x7A, 0x50);
    private static readonly Color DictionaryLightAccent = Color.FromRgb(0x6A, 0x3A, 0xD6);

    private readonly Color _surface;

    private ModeOverlayTheme(AppearanceSettings appearance)
    {
        Color surface = ParseColor(appearance.SurfaceColorHex, FallbackSurface);
        Color elevated = Opaque(ParseColor(appearance.ElevatedColorHex, FallbackElevated));
        Color windowBg = Opaque(ParseColor(appearance.WindowBgColorHex, FallbackWindowBg));
        Color border = Opaque(ParseColor(appearance.BorderColorHex, FallbackBorder));
        Color text = Opaque(ParseColor(appearance.TextColorHex, FallbackText));

        IsLight = PerceivedLuminance(surface) >= LightLuminanceCutoff;
        _surface = Opaque(surface);
        FontFamily = ThemeApplicator.CreateFontFamily(appearance.FontFamily);

        Color paperTop = elevated == _surface
            ? Blend(_surface, Colors.White, IsLight ? 0.6 : 0.05)
            : elevated;
        Color hintBackground = WithAlpha(elevated, 0xF4);

        PaperBrush = Vertical(paperTop, WithAlpha(_surface, 0xFC));
        PaperStrokeBrush = Solid(IsLight ? Blend(border, Colors.White, 0.12) : Blend(border, text, 0.12));
        BackingBrush = Vertical(_surface, windowBg);
        BackingStrokeBrush = Solid(WithAlpha(border, 0xCC));
        MarginRuleBrush = Solid(WithAlpha(border, IsLight ? (byte)0x30 : (byte)0x28));
        PlateHighlightBrush = Vertical(
            Color.FromArgb(IsLight ? (byte)0x55 : (byte)0x16, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF));
        DividerBrush = Solid(WithAlpha(border, IsLight ? (byte)0x45 : (byte)0x38));
        HintBackgroundBrush = Solid(hintBackground);
        HintBorderBrush = Solid(WithAlpha(border, 0xA0));

        IdleRowTextColor = Contrast(text, _surface) >= MinTextContrast
            ? text
            : HigherContrast(DarkFallbackInk, LightFallbackInk, _surface);
        IdleRowTextBrush = Solid(IdleRowTextColor);
        HintTextBrush = Solid(SoftenWithinContrast(IdleRowTextColor, 0.30, Composite(hintBackground, _surface)));

        ToastBackgroundBrush = Solid(WithAlpha(_surface, 0xF6));
        ToastBorderBrush = Solid(WithAlpha(border, 0xCC));
        ToastCaptionBrush = Solid(SoftenWithinContrast(IdleRowTextColor, 0.32, _surface));
    }

    public bool IsLight { get; }
    public FontFamily FontFamily { get; }

    public Brush BackingBrush { get; }
    public Brush BackingStrokeBrush { get; }
    public Brush PaperBrush { get; }
    public Brush PaperStrokeBrush { get; }
    public Brush MarginRuleBrush { get; }
    public Brush PlateHighlightBrush { get; }
    public Brush DividerBrush { get; }
    public Brush HintBackgroundBrush { get; }
    public Brush HintBorderBrush { get; }
    public Brush HintTextBrush { get; }
    public Brush IdleRowTextBrush { get; }
    public Color IdleRowTextColor { get; }

    public Brush ToastBackgroundBrush { get; }
    public Brush ToastBorderBrush { get; }
    public Brush ToastCaptionBrush { get; }

    public static ModeOverlayTheme FromAppearance(AppearanceSettings appearance) => new(appearance.Sanitize());

    public ModeHighlightColors GetHighlightColors(ModePalette palette)
    {
        (Color glassTop, Color glassMid, Color glassBottom, Color rimTop, Color rimBottom, Color centerLine) = IsLight
            ? (palette.LightGlassTop, palette.LightGlassMid, palette.LightGlassBottom, palette.LightRimTop, palette.LightRimBottom, palette.LightCenterLine)
            : (palette.DarkGlassTop, palette.DarkGlassMid, palette.DarkGlassBottom, palette.DarkRimTop, palette.DarkRimBottom, palette.DarkCenterLine);

        Color glass = Composite(glassMid, _surface);
        Color chosenText = PerceivedLuminance(glass) >= LightLuminanceCutoff
            ? Contrast(palette.LightChosenText, glass) >= PreferredLightChosenContrast
                ? palette.LightChosenText
                : HigherContrast(Colors.White, LightChosenFallback, glass)
            : Contrast(IdleRowTextColor, glass) >= MinChosenContrast
                ? IdleRowTextColor
                : HigherContrast(Colors.White, LightChosenFallback, glass);

        // ModePalette defines only top and bottom rim stops, so the mid stop sits halfway between them.
        return new ModeHighlightColors(
            glassTop,
            glassMid,
            glassBottom,
            rimTop,
            Blend(rimTop, rimBottom, 0.5),
            rimBottom,
            centerLine,
            chosenText);
    }

    public Brush GetToastAccentBrush(ModePalette palette)
    {
        Color start = IsLight
            ? palette.Mode switch
            {
                UnfoldMode.Explain => ExplainLightAccent,
                UnfoldMode.Dictionary => DictionaryLightAccent,
                _ => Blend(Opaque(palette.AccentColor), Colors.Black, 0.45),
            }
            : Opaque(palette.AccentColor);
        Color target = HigherContrast(Colors.White, LightAccentTarget, _surface);

        Color accent = start;
        for (int step = 1; Contrast(accent, _surface) < MinTextContrast && step <= ContrastSteps; step++)
        {
            accent = Blend(start, target, (double)step / ContrastSteps);
        }

        return Solid(accent);
    }

    public void ApplyToSwitcherResources(ResourceDictionary resources)
    {
        resources[nameof(BackingBrush)] = BackingBrush;
        resources[nameof(BackingStrokeBrush)] = BackingStrokeBrush;
        resources[nameof(PaperBrush)] = PaperBrush;
        resources[nameof(PaperStrokeBrush)] = PaperStrokeBrush;
        resources[nameof(MarginRuleBrush)] = MarginRuleBrush;
        resources[nameof(PlateHighlightBrush)] = PlateHighlightBrush;
        resources[nameof(DividerBrush)] = DividerBrush;
        resources[nameof(HintBackgroundBrush)] = HintBackgroundBrush;
        resources[nameof(HintBorderBrush)] = HintBorderBrush;
        resources[nameof(HintTextBrush)] = HintTextBrush;
    }

    // Returns min when the range is inverted (window larger than the work area) instead of throwing like Math.Clamp.
    public static double ClampToRange(double value, double min, double max) => Math.Max(min, Math.Min(value, max));

    // The move goes through physical pixels because WPF Left/Top use the DPI of the monitor the window is currently on.
    public static void PlaceWindowAtAnchor(
        IntPtr hwnd,
        ScreenPoint anchorPhysical,
        Point anchorLocalDip,
        Size windowSizeDip,
        double shadowMarginDip,
        double edgePaddingDip)
    {
        (NativeMethods.RECT workArea, double scaleX, double scaleY) =
            NativeMethods.GetMonitorMetricsAtPoint(anchorPhysical.PhysicalX, anchorPhysical.PhysicalY);

        double workLeft = workArea.Left / scaleX;
        double workTop = workArea.Top / scaleY;
        double workRight = workArea.Right / scaleX;
        double workBottom = workArea.Bottom / scaleY;

        double left = ClampToRange(
            (anchorPhysical.PhysicalX / scaleX) - anchorLocalDip.X,
            workLeft - shadowMarginDip + edgePaddingDip,
            workRight - windowSizeDip.Width + shadowMarginDip - edgePaddingDip);
        double top = ClampToRange(
            (anchorPhysical.PhysicalY / scaleY) - anchorLocalDip.Y,
            workTop - shadowMarginDip + edgePaddingDip,
            workBottom - windowSizeDip.Height + shadowMarginDip - edgePaddingDip);

        NativeMethods.MoveWindowPhysical(hwnd, (int)Math.Round(left * scaleX), (int)Math.Round(top * scaleY));
    }

    // Blends ink toward the surface for a softer tone, backing off until it keeps WCAG text contrast on the background.
    private Color SoftenWithinContrast(Color ink, double amount, Color background)
    {
        int steps = (int)Math.Ceiling(Math.Clamp(amount, 0.0, 1.0) * ContrastSteps);
        for (int step = steps; step > 0; step--)
        {
            double t = Math.Min(amount, (double)step / ContrastSteps);
            Color softened = Blend(ink, _surface, t);
            if (Contrast(softened, background) >= MinTextContrast) return softened;
        }

        return ink;
    }

    private static Color HigherContrast(Color a, Color b, Color background) =>
        Contrast(a, background) >= Contrast(b, background) ? a : b;

    private static Color ParseColor(string hex, Color fallback)
    {
        try
        {
            if (ColorConverter.ConvertFromString(hex.Trim()) is Color parsed) return parsed;
        }
        catch (FormatException)
        {
        }

        return fallback;
    }

    private static double PerceivedLuminance(Color color) =>
        ((0.2126 * color.R) + (0.7152 * color.G) + (0.0722 * color.B)) / 255.0;

    // WCAG 2.1 contrast ratio between two opaque colors.
    private static double Contrast(Color a, Color b)
    {
        double la = RelativeLuminance(a);
        double lb = RelativeLuminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double RelativeLuminance(Color color) =>
        (0.2126 * Linearize(color.R)) + (0.7152 * Linearize(color.G)) + (0.0722 * Linearize(color.B));

    private static double Linearize(byte channel)
    {
        double c = channel / 255.0;
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    private static Color Composite(Color over, Color opaqueUnder)
    {
        double a = over.A / 255.0;
        return Color.FromRgb(
            (byte)Math.Round((over.R * a) + (opaqueUnder.R * (1.0 - a))),
            (byte)Math.Round((over.G * a) + (opaqueUnder.G * (1.0 - a))),
            (byte)Math.Round((over.B * a) + (opaqueUnder.B * (1.0 - a))));
    }

    private static Color Blend(Color from, Color to, double amount)
    {
        double t = Math.Clamp(amount, 0.0, 1.0);
        return Color.FromArgb(
            from.A,
            (byte)Math.Round(from.R + ((to.R - from.R) * t)),
            (byte)Math.Round(from.G + ((to.G - from.G) * t)),
            (byte)Math.Round(from.B + ((to.B - from.B) * t)));
    }

    private static Color Opaque(Color color) => Color.FromRgb(color.R, color.G, color.B);

    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Brush Solid(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Brush Vertical(Color top, Color bottom)
    {
        var brush = new LinearGradientBrush(top, bottom, new Point(0, 0), new Point(0, 1));
        brush.Freeze();
        return brush;
    }
}
