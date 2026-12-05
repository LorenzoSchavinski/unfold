using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace Unfold.Models;

public static class ProviderModelCatalog
{
    public static IReadOnlyList<string> ClaudeModels { get; } =
    [
        "claude-haiku-5-5",
        "claude-sonnet-5-5",
        "claude-opus-5-5",
        "claude-fable-5-2"
    ];

    public static IReadOnlyList<string> CodexModels { get; } =
    [
        "gpt-6-luna",
        "gpt-6.2-sol",
        "gpt-6.2-astra",
        "gpt-6.1-sol",
        "gpt-6.1-terra",
        "gpt-6-astra",
        "gpt-5.4-mini"
    ];

    public static IReadOnlyList<string> EffortLevels { get; } =
    [
        "minimal",
        "low",
        "medium",
        "high",
        "xhigh"
    ];

    public static IReadOnlyList<string> OutputLanguages { get; } =
    [
        "English",
        "Portuguese (Brazil)",
        "Spanish",
        "French",
        "German",
        "Italian",
        "Japanese",
        "Auto (same as text)"
    ];

    public static IReadOnlyList<string> TranslateLanguages { get; } =
    [
        "Portuguese (Brazil)",
        "English",
        "Spanish",
        "French",
        "German",
        "Italian",
        "Japanese"
    ];

    public static IReadOnlyList<string> FontFamilies { get; } =
    [
        "Segoe UI Variable Text",
        "Segoe UI",
        "Inter",
        "Cascadia Mono",
        "Consolas",
        "Calibri",
        "Georgia",
        "Arial"
    ];

    public static IReadOnlyList<string> FontWeights { get; } =
    [
        "Light",
        "Normal",
        "Medium",
        "SemiBold"
    ];

    public static IReadOnlyDictionary<string, AppearanceSettings> ThemePresets { get; } =
        new ReadOnlyDictionary<string, AppearanceSettings>(
            new Dictionary<string, AppearanceSettings>(StringComparer.OrdinalIgnoreCase)
            {
                ["Midnight"] = new AppearanceSettings
                {
                    ThemePreset = "Midnight",
                    SurfaceColorHex = "#F51C1D22",
                    ElevatedColorHex = "#FF24262E",
                    WindowBgColorHex = "#FF16171B",
                    BorderColorHex = "#FF313440",
                    TextColorHex = "#FFF3F4F6",
                    AccentColorHex = "#FF7CC4FA",
                    LockAccentColorHex = "#FF6EE7B7"
                },
                ["Graphite"] = new AppearanceSettings
                {
                    ThemePreset = "Graphite",
                    SurfaceColorHex = "#F5202225",
                    ElevatedColorHex = "#FF2B2E33",
                    WindowBgColorHex = "#FF18191C",
                    BorderColorHex = "#FF3B3F46",
                    TextColorHex = "#FFF1F3F5",
                    AccentColorHex = "#FF93C5FD",
                    LockAccentColorHex = "#FF86EFAC"
                },
                ["Espresso"] = new AppearanceSettings
                {
                    ThemePreset = "Espresso",
                    SurfaceColorHex = "#F5231C18",
                    ElevatedColorHex = "#FF2F2621",
                    WindowBgColorHex = "#FF1A1411",
                    BorderColorHex = "#FF453831",
                    TextColorHex = "#FFF7EFE8",
                    AccentColorHex = "#FFF6AD55",
                    LockAccentColorHex = "#FF81E6D9"
                },
                ["Nord"] = new AppearanceSettings
                {
                    ThemePreset = "Nord",
                    SurfaceColorHex = "#F52E3440",
                    ElevatedColorHex = "#FF3B4252",
                    WindowBgColorHex = "#FF242933",
                    BorderColorHex = "#FF4C566A",
                    TextColorHex = "#FFECEFF4",
                    AccentColorHex = "#FF88C0D0",
                    LockAccentColorHex = "#FFA3BE8C"
                },
                ["Paper Light"] = new AppearanceSettings
                {
                    ThemePreset = "Paper Light",
                    SurfaceColorHex = "#F7FBF9F5",
                    ElevatedColorHex = "#FFF2EFE9",
                    WindowBgColorHex = "#FFFFFFFF",
                    BorderColorHex = "#FFDAD4CA",
                    TextColorHex = "#FF1F2328",
                    AccentColorHex = "#FF2563EB",
                    LockAccentColorHex = "#FF059669"
                }
            });

    public static string GetLanguageShortCode(string languageName) =>
        languageName?.Trim().ToLowerInvariant() switch
        {
            "english" => "EN",
            "portuguese (brazil)" => "PT",
            "spanish" => "ES",
            "french" => "FR",
            "german" => "DE",
            "italian" => "IT",
            "japanese" => "JA",
            _ => "TR"
        };

    public static string GetIsoLanguageCode(string languageName) =>
        languageName?.Trim().ToLowerInvariant() switch
        {
            "english" => "en",
            "portuguese (brazil)" => "pt-BR",
            "spanish" => "es",
            "french" => "fr",
            "german" => "de",
            "italian" => "it",
            "japanese" => "ja",
            _ => "en"
        };
}
