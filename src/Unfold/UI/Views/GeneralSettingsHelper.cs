using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using Unfold.Models;
using Unfold.Providers;

namespace Unfold.UI;

internal sealed record OcrLanguageOption(string Tag, string Label)
{
    public override string ToString() => Label;
}

internal static class GeneralSettingsHelper
{
    internal const string OpenWindowsLanguageSettingsTag = "__open_windows_language_settings__";

    internal static readonly AiProviderKind[] Providers =
    [
        AiProviderKind.Auto,
        AiProviderKind.ClaudeCli,
        AiProviderKind.CodexCli,
        AiProviderKind.LocalMiniAi
    ];

    internal static readonly SpeedTierKind[] SpeedTiers =
    [
        SpeedTierKind.Default,
        SpeedTierKind.Fast,
        SpeedTierKind.Priority
    ];

    internal static readonly HoverModifierKey[] HoverModifiers =
    [
        HoverModifierKey.Alt,
        HoverModifierKey.Ctrl,
        HoverModifierKey.Shift
    ];

    internal static readonly LockMode[] LockModes =
    [
        LockMode.HoverHold,
        LockMode.ClickOrKey,
        LockMode.Both
    ];

    internal static string BuildOcrLanguagesHint(IReadOnlyList<(string Tag, string DisplayName)> installed)
    {
        if (installed.Count == 0)
        {
            return "No Windows OCR languages detected. Add a language in Windows Settings.";
        }

        string tags = string.Join(", ", installed.Select(static l => l.Tag));
        return $"Windows OCR installed: {tags}. Add another language in Windows Settings.";
    }

    internal static void OpenWindowsLanguageSettings()
    {
        try
        {
            using Process? _ = Process.Start(new ProcessStartInfo("ms-settings:regionlanguage") { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    internal static void SetEditableComboText(ComboBox cb, string value)
    {
        string? match = cb.Items.OfType<string>().FirstOrDefault(i => string.Equals(i, value, StringComparison.Ordinal));
        if (match is not null)
        {
            if (!Equals(cb.SelectedItem, match)) cb.SelectedItem = match;
        }
        else if (cb.SelectedIndex != -1)
        {
            cb.SelectedIndex = -1;
        }

        string target = match ?? value;
        if (!string.Equals(cb.Text, target, StringComparison.Ordinal)) cb.Text = target;
    }

    internal static void SelectStringItem(ComboBox cb, string value)
    {
        cb.SelectedItem = cb.Items.OfType<string>().FirstOrDefault(t => string.Equals(t, value, StringComparison.OrdinalIgnoreCase))
            ?? (cb.Items.Count > 0 ? cb.Items[0] : null);
    }

    internal static int ClampMs(double value, int min, int max) => Math.Clamp((int)Math.Round(value), min, max);

    internal static int IndexOf<T>(T[] items, T value, int fallback = 0) where T : struct, Enum
    {
        int index = Array.IndexOf(items, value);
        return index >= 0 ? index : fallback;
    }

    internal static void SelectReadingLanguage(ComboBox cb, string languageTag)
    {
        cb.SelectedItem = cb.Items.OfType<OcrLanguageOption>()
            .FirstOrDefault(o => string.Equals(o.Tag, languageTag, StringComparison.OrdinalIgnoreCase))
            ?? (cb.Items.Count > 0 ? cb.Items[0] : null);
    }

    internal static void ApplyAvailabilityIndicator(FrameworkElement box, Ellipse dot, TextBlock label, ProviderAvailability? info, string fallback)
    {
        if (info is null)
        {
            dot.SetResourceReference(Shape.FillProperty, "TextMutedBrush");
            label.Text = $"{fallback}: Unavailable";
            box.ToolTip = null;
            return;
        }

        dot.SetResourceReference(Shape.FillProperty, info.IsAvailable ? "AccentMintBrush" : "TextMutedBrush");
        label.Text = info.IsAvailable ? $"{info.DisplayName}: Detected" : $"{info.DisplayName}: Not detected";
        box.ToolTip = info.StatusDetail;
    }
}
