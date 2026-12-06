using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace Unfold.Models;

public static class ProviderModelCatalog
{
    public const string LocalAiRuntimeTag = "b13024";
    public const string LocalAiVulkanRuntimeUrl = "https://github.com/ggml-org/llama.cpp/releases/download/b13024/llama-b13024-bin-win-vulkan-x64.zip";
    public const string LocalAiVulkanRuntimeSha256 = "7eca536aa65ffae82f83f9a5880ba1d72366c239e43fb3a99be3938e3adf591f";
    public const string LocalAiCpuRuntimeUrl = "https://github.com/ggml-org/llama.cpp/releases/download/b13024/llama-b13024-bin-win-cpu-x64.zip";
    public const string LocalAiCpuRuntimeSha256 = "d081e58e8c7428774e6bb512cc0c68f35bb274c145e49186369edb1ddba7364a";

    public static IReadOnlyList<LocalAiModelPreset> LocalAiPresets { get; } =
    [
        new LocalAiModelPreset(
            LocalAiPresetKind.Fast,
            "qwen2.5-1.5b",
            "Fast (~1.1 GB)",
            "Qwen 2.5 1.5B · instant on any PC",
            "qwen2.5-1.5b-instruct-q4_k_m.gguf",
            "https://huggingface.co/Qwen/Qwen2.5-1.5B-Instruct-GGUF/resolve/91cad51170dc346986eccefdc2dd33a9da36ead9/qwen2.5-1.5b-instruct-q4_k_m.gguf",
            1_117_320_736L),
        new LocalAiModelPreset(
            LocalAiPresetKind.Balanced,
            "qwen3-4b",
            "Balanced (~2.4 GB)",
            "Qwen 3 4B · great clarity and speed",
            "Qwen3-4B-Instruct-2507-Q4_K_M.gguf",
            "https://huggingface.co/unsloth/Qwen3-4B-Instruct-2507-GGUF/resolve/a06e946bb6b655725eafa393f4a9745d460374c9/Qwen3-4B-Instruct-2507-Q4_K_M.gguf",
            2_497_281_120L),
        new LocalAiModelPreset(
            LocalAiPresetKind.Quality,
            "qwen2.5-7b",
            "Quality (~4.5 GB)",
            "Qwen 2.5 7B · deepest explanations",
            "Qwen2.5-7B-Instruct-Q4_K_M.gguf",
            "https://huggingface.co/bartowski/Qwen2.5-7B-Instruct-GGUF/resolve/8911e8a47f92bac19d6f5c64a2e2095bd2f7d031/Qwen2.5-7B-Instruct-Q4_K_M.gguf",
            4_683_074_240L)
    ];

    public static string? FindLocalAiPresetSha256(LocalAiPresetKind kind) => kind switch
    {
        LocalAiPresetKind.Fast => "6a1a2eb6d15622bf3c96857206351ba97e1af16c30d7a74ee38970e434e9407e",
        LocalAiPresetKind.Balanced => "3605803b982cb64aead44f6c1b2ae36e3acdb41d8e46c8a94c6533bc4c67e597",
        LocalAiPresetKind.Quality => "65b8fcd92af6b4fefa935c625d1ac27ea29dcb6ee14589c55a8f115ceaaa1423",
        _ => null
    };

    public static LocalAiModelPreset? FindLocalAiPreset(LocalAiPresetKind kind)
    {
        foreach (LocalAiModelPreset preset in LocalAiPresets)
        {
            if (preset.Kind == kind)
            {
                return preset;
            }
        }

        return null;
    }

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
