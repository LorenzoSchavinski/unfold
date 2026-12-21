using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Markup;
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
    private static ResourceDictionary? _activeThemeDictionary;
    private static AppearanceSettings? _lastApplied;

    public static FontFamily DefaultFontFamily { get; } = new("Segoe UI Variable Text, Segoe UI");

    public static void Apply(AppearanceSettings appearance)
    {
        ArgumentNullException.ThrowIfNull(appearance);

        Application? app = Application.Current;
        if (app is null)
        {
            return;
        }

        AppearanceSettings clean = appearance.Sanitize();
        if (clean == _lastApplied && _activeThemeDictionary is not null)
        {
            return;
        }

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

        var next = new ResourceDictionary();
        SetBrush(next, "SurfaceBrush", surface);
        SetBrush(next, "SurfaceElevatedBrush", elevated);
        SetBrush(next, "WindowBgBrush", windowBg);
        SetBrush(next, "BorderSubtleBrush", border);
        SetBrush(next, "BorderLockedBrush", lockAccent);
        SetBrush(next, "TextPrimaryBrush", textPrimary);
        SetBrush(next, "TextSecondaryBrush", textSecondary);
        SetBrush(next, "TextMutedBrush", textMuted);
        SetBrush(next, "AccentTermBrush", accent);
        SetBrush(next, "AccentTermHoverBgBrush", accentHoverBg);
        SetBrush(next, "AccentMintBrush", lockAccent);
        SetBrush(next, "ButtonBgBrush", buttonBg);
        SetBrush(next, "ButtonHoverBrush", buttonHover);
        SetBrush(next, "DangerBrush", isLight ? DangerLight : DangerDark);

        next["AppFontFamily"] = CreateFontFamily(clean.FontFamily);
        next["PopupBodyFontSize"] = clean.PopupFontSize;
        next["PopupBodyFontWeight"] = ParseFontWeight(clean.PopupFontWeight);
        next["PopupCardWidth"] = clean.PopupWidth;

        // Swap one merged dictionary so WPF runs a single resource invalidation instead of 18.
        var merged = app.Resources.MergedDictionaries;
        int index = _activeThemeDictionary is not null ? merged.IndexOf(_activeThemeDictionary) : -1;
        if (index >= 0) merged[index] = next;
        else merged.Add(next);
        _activeThemeDictionary = next;
        _lastApplied = clean;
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

    internal static IReadOnlyList<string> GetInstalledFontNames()
    {
        XmlLanguage enUs = XmlLanguage.GetLanguage("en-us");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (FontFamily family in Fonts.SystemFontFamilies)
        {
            string? name = family.FamilyNames.TryGetValue(enUs, out string? enName) && !string.IsNullOrWhiteSpace(enName)
                ? enName.Trim()
                : family.Source?.Trim();
            if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
        }

        List<string> sorted = [.. names];
        sorted.Sort(StringComparer.CurrentCultureIgnoreCase);
        return sorted;
    }

    internal static FontFamily CreateFontFamily(string familyName) =>
        string.IsNullOrWhiteSpace(familyName) || string.Equals(familyName.Trim(), "Default", StringComparison.OrdinalIgnoreCase)
            ? DefaultFontFamily
            : new FontFamily(familyName.Trim());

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
