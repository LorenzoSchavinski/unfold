using System;
using System.Text.Json.Serialization;

namespace Unfold.Models;

public enum AiProviderKind { Auto, ClaudeCli, CodexCli, LocalMiniAi }
public enum HoverModifierKey { Alt, Ctrl, Shift }
public enum SpeedTierKind { Default, Fast, Priority }
public enum UnfoldMode { Explain, Dictionary }

public sealed record AppearanceSettings
{
    private const string DefaultThemePreset = "Midnight";
    private const string DefaultFontFamily = "Segoe UI Variable Text";
    private const double DefaultCjkTitleSize = 20;
    private const double DefaultPopupFontSize = 13.5;
    private const string DefaultPopupFontWeight = "Normal";
    private const double DefaultPopupWidth = 356;
    private const string DefaultSurfaceColorHex = "#F51C1D22";
    private const string DefaultElevatedColorHex = "#FF24262E";
    private const string DefaultWindowBgColorHex = "#FF16171B";
    private const string DefaultBorderColorHex = "#FF313440";
    private const string DefaultTextColorHex = "#FFF3F4F6";
    private const string DefaultAccentColorHex = "#FF7CC4FA";
    private const string DefaultLockAccentColorHex = "#FF6EE7B7";

    public string ThemePreset { get; init; } = DefaultThemePreset;
    public string FontFamily { get; init; } = DefaultFontFamily;
    public double CjkTitleSize { get; init; } = DefaultCjkTitleSize;
    public double PopupFontSize { get; init; } = DefaultPopupFontSize;
    public string PopupFontWeight { get; init; } = DefaultPopupFontWeight;
    public double PopupWidth { get; init; } = DefaultPopupWidth;
    public string SurfaceColorHex { get; init; } = DefaultSurfaceColorHex;
    public string ElevatedColorHex { get; init; } = DefaultElevatedColorHex;
    public string WindowBgColorHex { get; init; } = DefaultWindowBgColorHex;
    public string BorderColorHex { get; init; } = DefaultBorderColorHex;
    public string TextColorHex { get; init; } = DefaultTextColorHex;
    public string AccentColorHex { get; init; } = DefaultAccentColorHex;
    public string LockAccentColorHex { get; init; } = DefaultLockAccentColorHex;

    public AppearanceSettings Sanitize() => this with
    {
        ThemePreset = string.IsNullOrWhiteSpace(ThemePreset) ? DefaultThemePreset : ThemePreset.Trim(),
        FontFamily = string.IsNullOrWhiteSpace(FontFamily) ? DefaultFontFamily : FontFamily.Trim(),
        CjkTitleSize = double.IsFinite(CjkTitleSize) ? Math.Clamp(CjkTitleSize, 12, 32) : DefaultCjkTitleSize,
        PopupFontSize = double.IsFinite(PopupFontSize) ? Math.Clamp(PopupFontSize, 11.0, 22.0) : DefaultPopupFontSize,
        PopupFontWeight = SanitizeFontWeight(PopupFontWeight),
        PopupWidth = double.IsFinite(PopupWidth) ? Math.Clamp(PopupWidth, 280.0, 560.0) : DefaultPopupWidth,
        SurfaceColorHex = SanitizeHexColor(SurfaceColorHex, DefaultSurfaceColorHex),
        ElevatedColorHex = SanitizeHexColor(ElevatedColorHex, DefaultElevatedColorHex),
        WindowBgColorHex = SanitizeHexColor(WindowBgColorHex, DefaultWindowBgColorHex),
        BorderColorHex = SanitizeHexColor(BorderColorHex, DefaultBorderColorHex),
        TextColorHex = SanitizeHexColor(TextColorHex, DefaultTextColorHex),
        AccentColorHex = SanitizeHexColor(AccentColorHex, DefaultAccentColorHex),
        LockAccentColorHex = SanitizeHexColor(LockAccentColorHex, DefaultLockAccentColorHex),
    };

    private static string SanitizeFontWeight(string? weight)
    {
        if (string.IsNullOrWhiteSpace(weight))
        {
            return DefaultPopupFontWeight;
        }

        foreach (string allowed in ProviderModelCatalog.FontWeights)
        {
            if (string.Equals(weight.Trim(), allowed, StringComparison.OrdinalIgnoreCase))
            {
                return allowed;
            }
        }

        return DefaultPopupFontWeight;
    }

    private static string SanitizeHexColor(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        string trimmed = value.Trim();
        if (trimmed[0] != '#' || (trimmed.Length != 7 && trimmed.Length != 9))
        {
            return fallback;
        }

        for (int i = 1; i < trimmed.Length; i++)
        {
            if (!char.IsAsciiHexDigit(trimmed[i]))
            {
                return fallback;
            }
        }

        return trimmed;
    }
}

public sealed record AppSettings
{
    public const string DefaultModeSwitcherShortcut = "Alt+M";
    public const string DefaultSelectionShortcutDisplay = "Alt+S";

    private const string DefaultClaudeModel = "claude-haiku-5-5";
    private const string DefaultCodexModel = "gpt-6-luna";
    private const string DefaultEffortLevel = "low";
    private const string DefaultReadingLanguage = "Auto";
    private const string DefaultOutputLanguage = "English";
    private const string DefaultTranslateLanguage = "Portuguese (Brazil)";
    private const string DefaultLearningToggleShortcutDisplay = "Ctrl+Shift+L";

    public bool LearningModeEnabled { get; init; } = true;
    public UnfoldMode ActiveMode { get; init; } = UnfoldMode.Explain;
    public AiProviderKind Provider { get; init; } = AiProviderKind.Auto;
    public string ClaudeModel { get; init; } = DefaultClaudeModel;
    public string CodexModel { get; init; } = DefaultCodexModel;
    public string EffortLevel { get; init; } = DefaultEffortLevel;
    public SpeedTierKind SpeedTier { get; init; } = SpeedTierKind.Default;
    public string ReadingLanguage { get; init; } = DefaultReadingLanguage;
    public string OutputLanguage { get; init; } = DefaultOutputLanguage;
    public string TranslateLanguage { get; init; } = DefaultTranslateLanguage;
    public bool ShowTranslateToggle { get; init; } = true;
    public bool ShowDictionaryRomanization { get; init; } = false;
    public bool BionicReadingEnabled { get; init; } = false;
    public bool DebugModeEnabled { get; init; } = false;
    public HoverModifierKey HoverModifier { get; init; } = HoverModifierKey.Alt;
    public int HoverTriggerDelayMs { get; init; } = 180;
    [JsonPropertyName("popupLockMode"), JsonConverter(typeof(AutoPinConverter))]
    public bool AutoPinEnabled { get; init; } = true;
    public int HoverLockDelayMs { get; init; } = 550;
    public bool ShowQuickExample { get; init; } = false;
    public bool ShowAskDeeperButton { get; init; } = false;
    public bool ShowOfficialDocsLink { get; init; } = false;
    public bool PreloadNestedTerms { get; init; } = false;
    public bool AllowWebSearch { get; init; } = true;
    public int MaxPopupDepth { get; init; } = 4;
    public string SelectionShortcutDisplay { get; init; } = DefaultSelectionShortcutDisplay;
    public string LearningToggleShortcutDisplay { get; init; } = DefaultLearningToggleShortcutDisplay;
    public string ModeSwitcherShortcut { get; init; } = DefaultModeSwitcherShortcut;
    public bool StartWithWindows { get; init; } = false;
    public bool HasCompletedFirstRun { get; init; } = false;
    public bool RecentHistoryExpirationEnabled { get; init; } = true;
    public LocalAiPresetKind LocalAiPreset { get; init; } = LocalAiPresetKind.Balanced;
    public string LocalAiCustomModelPath { get; init; } = string.Empty;
    public int LocalAiIdleUnloadMinutes { get; init; } = 30;
    public bool LocalAiPreferGpu { get; init; } = true;
    public AppearanceSettings Appearance { get; init; } = new();

    public AppSettings Sanitize() => this with
    {
        ActiveMode = Enum.IsDefined(ActiveMode) ? ActiveMode : UnfoldMode.Explain,
        Provider = Enum.IsDefined(Provider) ? Provider : AiProviderKind.Auto,
        ClaudeModel = string.IsNullOrWhiteSpace(ClaudeModel) ? DefaultClaudeModel : ClaudeModel.Trim(),
        CodexModel = string.IsNullOrWhiteSpace(CodexModel) ? DefaultCodexModel : CodexModel.Trim(),
        EffortLevel = SanitizeEffortLevel(EffortLevel),
        SpeedTier = Enum.IsDefined(SpeedTier) ? SpeedTier : SpeedTierKind.Default,
        ReadingLanguage = string.IsNullOrWhiteSpace(ReadingLanguage) ? DefaultReadingLanguage : ReadingLanguage.Trim(),
        OutputLanguage = string.IsNullOrWhiteSpace(OutputLanguage) ? DefaultOutputLanguage : OutputLanguage.Trim(),
        TranslateLanguage = string.IsNullOrWhiteSpace(TranslateLanguage) ? DefaultTranslateLanguage : TranslateLanguage.Trim(),
        HoverModifier = Enum.IsDefined(HoverModifier) ? HoverModifier : HoverModifierKey.Alt,
        HoverTriggerDelayMs = Math.Clamp(HoverTriggerDelayMs, 80, 1200),
        HoverLockDelayMs = Math.Clamp(HoverLockDelayMs, 200, 2000),
        MaxPopupDepth = Math.Clamp(MaxPopupDepth, 1, 8),
        SelectionShortcutDisplay = string.IsNullOrWhiteSpace(SelectionShortcutDisplay)
            ? DefaultSelectionShortcutDisplay
            : SelectionShortcutDisplay.Trim(),
        LearningToggleShortcutDisplay = string.IsNullOrWhiteSpace(LearningToggleShortcutDisplay)
            ? DefaultLearningToggleShortcutDisplay
            : LearningToggleShortcutDisplay.Trim(),
        ModeSwitcherShortcut = string.IsNullOrWhiteSpace(ModeSwitcherShortcut)
            ? DefaultModeSwitcherShortcut
            : ModeSwitcherShortcut.Trim(),
        LocalAiPreset = Enum.IsDefined(LocalAiPreset) ? LocalAiPreset : LocalAiPresetKind.Balanced,
        LocalAiCustomModelPath = (LocalAiCustomModelPath ?? string.Empty).Trim(),
        LocalAiIdleUnloadMinutes = LocalAiIdleUnloadMinutes <= 0 ? 30 : Math.Clamp(LocalAiIdleUnloadMinutes, 1, 240),
        Appearance = (Appearance ?? new AppearanceSettings()).Sanitize(),
    };

    private static string SanitizeEffortLevel(string? effort)
    {
        if (string.IsNullOrWhiteSpace(effort))
        {
            return DefaultEffortLevel;
        }

        foreach (string allowed in ProviderModelCatalog.EffortLevels)
        {
            if (string.Equals(effort.Trim(), allowed, StringComparison.OrdinalIgnoreCase))
            {
                return allowed;
            }
        }

        return DefaultEffortLevel;
    }
}
