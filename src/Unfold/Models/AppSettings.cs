using System;

namespace Unfold.Models;

public enum AiProviderKind { Auto, ClaudeCli, CodexCli, LocalMiniAi }
public enum LockMode { HoverHold, ClickOrKey, Both }
public enum HoverModifierKey { Alt, Ctrl, Shift }

public sealed record AppSettings
{
    private const string DefaultClaudeModel = "claude-haiku-5-5";
    private const string DefaultCodexModel = "";
    private const string DefaultSelectionShortcutDisplay = "Ctrl+Shift+U";
    private const string DefaultLearningToggleShortcutDisplay = "Ctrl+Shift+L";

    public bool LearningModeEnabled { get; init; } = true;
    public AiProviderKind Provider { get; init; } = AiProviderKind.Auto;
    public string ClaudeModel { get; init; } = DefaultClaudeModel;
    public string CodexModel { get; init; } = DefaultCodexModel;
    public HoverModifierKey HoverModifier { get; init; } = HoverModifierKey.Alt;
    public int HoverTriggerDelayMs { get; init; } = 220;
    public LockMode PopupLockMode { get; init; } = LockMode.Both;
    public int HoverLockDelayMs { get; init; } = 550;
    public bool ShowQuickExample { get; init; } = false;
    public bool ShowAskDeeperButton { get; init; } = false;
    public bool ShowOfficialDocsLink { get; init; } = false;
    public bool PreloadNestedTerms { get; init; } = false;
    public int MaxPopupDepth { get; init; } = 4;
    public string SelectionShortcutDisplay { get; init; } = DefaultSelectionShortcutDisplay;
    public string LearningToggleShortcutDisplay { get; init; } = DefaultLearningToggleShortcutDisplay;

    public AppSettings Sanitize() => this with
    {
        ClaudeModel = ClaudeModel ?? DefaultClaudeModel,
        CodexModel = CodexModel ?? DefaultCodexModel,
        HoverTriggerDelayMs = Math.Clamp(HoverTriggerDelayMs, 80, 1200),
        HoverLockDelayMs = Math.Clamp(HoverLockDelayMs, 200, 2000),
        MaxPopupDepth = Math.Clamp(MaxPopupDepth, 1, 8),
        SelectionShortcutDisplay = SelectionShortcutDisplay ?? DefaultSelectionShortcutDisplay,
        LearningToggleShortcutDisplay = LearningToggleShortcutDisplay ?? DefaultLearningToggleShortcutDisplay,
    };
}
