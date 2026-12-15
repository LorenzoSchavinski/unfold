using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using Unfold.Models;

namespace Unfold.UI;

public static class ThemeApplicator
{
    private static readonly Color FallbackSurface = Color.FromArgb(0xF5, 0x1C, 0x1D, 0x22);
    private static readonly Color FallbackElevated = Color.FromArgb(0xFF, 0x24, 0x26, 0x2E);
    private static readonly Color FallbackWindowBg = Color.FromArgb(0xFF, 0x16, 0x17, 0x1B);
    private static readonly Color FallbackBorder = Color.FromArgb(0xFF, 0x31, 0x34, 0x40);
    private static readonly Color FallbackText = Color.FromArgb(0xFF, 0xF3, 0xF4, 0xF6);
    private static readonly Color FallbackAccent = Color.FromArgb(0xFF, 0x7C, 0xC4, 0xFA);
    private static readonly Color FallbackLockAccent = Color.FromArgb(0xFF, 0x6E, 0xE7, 0xB7);
    private static readonly Color DangerLight = Color.FromArgb(0xFF, 0xDC, 0x26, 0x26);
    private static readonly Color DangerDark = Color.FromArgb(0xFF, 0xEF, 0x6B, 0x73);

    private static readonly string[] DefaultFontFallbackChain =
    {
        "Segoe UI Variable Text",
        "Segoe UI",
        "Yu Gothic UI",
        "Meiryo UI",
        "Malgun Gothic",
        "Microsoft YaHei UI",
        "Microsoft JhengHei UI",
        "Leelawadee UI",
        "Nirmala UI",
    };

    private static readonly string DefaultFontFamilySource = string.Join(", ", DefaultFontFallbackChain);

    public static FontFamily DefaultFontFamily { get; } = new(DefaultFontFamilySource);

    public static void Apply(AppearanceSettings appearance)
    {
        ArgumentNullException.ThrowIfNull(appearance);

        Application? app = Application.Current;
        if (app is null)
        {
            return;
        }

        AppearanceSettings clean = appearance.Sanitize();

        Color surface = ParseColor(clean.SurfaceColorHex, FallbackSurface);
        Color elevated = ParseColor(clean.ElevatedColorHex, FallbackElevated);
        Color windowBg = ParseColor(clean.WindowBgColorHex, FallbackWindowBg);
        Color border = ParseColor(clean.BorderColorHex, FallbackBorder);
        Color textPrimary = ParseColor(clean.TextColorHex, FallbackText);
        Color accent = ParseColor(clean.AccentColorHex, FallbackAccent);
        Color lockAccent = ParseColor(clean.LockAccentColorHex, FallbackLockAccent);

        bool isLight = GetRelativeLuminance(surface) >= 0.55;
        Color opaqueSurface = Color.FromRgb(surface.R, surface.G, surface.B);

        Color textSecondary = Blend(textPrimary, opaqueSurface, isLight ? 0.28 : 0.32);
        Color textMuted = Blend(textPrimary, opaqueSurface, isLight ? 0.50 : 0.55);
        Color accentHoverBg = Color.FromArgb(isLight ? (byte)0x22 : (byte)0x26, accent.R, accent.G, accent.B);
        Color buttonBg = isLight
            ? Blend(elevated, Colors.Black, 0.04)
            : Blend(elevated, Colors.White, 0.05);
        Color buttonHover = isLight
            ? Blend(elevated, Colors.Black, 0.10)
            : Blend(elevated, Colors.White, 0.12);

        ResourceDictionary resources = app.Resources;
        SetBrush(resources, "SurfaceBrush", surface);
        SetBrush(resources, "SurfaceElevatedBrush", elevated);
        SetBrush(resources, "WindowBgBrush", windowBg);
        SetBrush(resources, "BorderSubtleBrush", border);
        SetBrush(resources, "BorderLockedBrush", lockAccent);
        SetBrush(resources, "TextPrimaryBrush", textPrimary);
        SetBrush(resources, "TextSecondaryBrush", textSecondary);
        SetBrush(resources, "TextMutedBrush", textMuted);
        SetBrush(resources, "AccentTermBrush", accent);
        SetBrush(resources, "AccentTermHoverBgBrush", accentHoverBg);
        SetBrush(resources, "AccentMintBrush", lockAccent);
        SetBrush(resources, "ButtonBgBrush", buttonBg);
        SetBrush(resources, "ButtonHoverBrush", buttonHover);
        SetBrush(resources, "DangerBrush", isLight ? DangerLight : DangerDark);

        resources["AppFontFamily"] = CreateFontFamily(clean.FontFamily);
        resources["PopupBodyFontSize"] = clean.PopupFontSize;
        resources["PopupBodyFontWeight"] = ParseFontWeight(clean.PopupFontWeight);
        resources["PopupCardWidth"] = clean.PopupWidth;
    }

    public static FontWeight ParseFontWeight(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return FontWeights.Normal;
        }

        return name.Trim().ToLowerInvariant() switch
        {
            "light" => FontWeights.Light,
            "normal" => FontWeights.Normal,
            "medium" => FontWeights.Medium,
            "semibold" => FontWeights.SemiBold,
            _ => FontWeights.Normal,
        };
    }

    internal static FontFamily CreateFontFamily(string familyName)
    {
        if (string.IsNullOrWhiteSpace(familyName))
        {
            return DefaultFontFamily;
        }

        string trimmed = familyName.Trim();
        if (string.Equals(trimmed, "Default", StringComparison.OrdinalIgnoreCase))
        {
            return DefaultFontFamily;
        }

        List<string> families = new List<string>(DefaultFontFallbackChain.Length + 1);
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string part in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Length > 0 && seen.Add(part))
            {
                families.Add(part);
            }
        }

        if (families.Count == 0)
        {
            return DefaultFontFamily;
        }

        foreach (string fallback in DefaultFontFallbackChain)
        {
            if (seen.Add(fallback))
            {
                families.Add(fallback);
            }
        }

        return new FontFamily(string.Join(", ", families));
    }

    private static void SetBrush(ResourceDictionary resources, string key, Color color)
    {
        SolidColorBrush brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[key] = brush;
    }

    private static Color ParseColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return fallback;
        }

        try
        {
            if (ColorConverter.ConvertFromString(hex.Trim()) is Color parsed)
            {
                return parsed;
            }
        }
        catch (FormatException)
        {
        }

        return fallback;
    }

    private static double GetRelativeLuminance(Color color)
        => ((0.2126 * color.R) + (0.7152 * color.G) + (0.0722 * color.B)) / 255.0;

    private static Color Blend(Color from, Color to, double amount)
    {
        double t = Math.Clamp(amount, 0.0, 1.0);
        byte r = (byte)Math.Round(from.R + ((to.R - from.R) * t));
        byte g = (byte)Math.Round(from.G + ((to.G - from.G) * t));
        byte b = (byte)Math.Round(from.B + ((to.B - from.B) * t));
        return Color.FromArgb(from.A, r, g, b);
    }
}
