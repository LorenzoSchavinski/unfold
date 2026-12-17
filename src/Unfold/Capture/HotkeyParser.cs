using System;
using System.Globalization;
using Unfold.Models;

namespace Unfold.Capture;

/// <summary>
/// A parsed global hotkey. <see cref="Modifiers"/> holds only the RegisterHotKey modifier flags
/// (MOD_ALT, MOD_CONTROL, MOD_SHIFT); callers add MOD_NOREPEAT at registration time.
/// </summary>
public readonly record struct HotkeyBinding(uint Modifiers, uint VirtualKey, string CanonicalDisplay);

public static class HotkeyParser
{
    public const string DefaultModeSwitcherShortcut = AppSettings.DefaultModeSwitcherShortcut;

    private const uint VkF1 = 0x70;
    private const uint VkLControl = 0xA2;
    private const uint VkRControl = 0xA3;
    private const int MaxFunctionKey = 12;

    internal static HotkeyBinding RegionCapture(AppSettings settings) =>
        ResolveBinding(settings.SelectionShortcutDisplay, AppSettings.DefaultSelectionShortcutDisplay);

    internal static HotkeyBinding ModeSwitcher(AppSettings settings) =>
        ResolveBinding(settings.ModeSwitcherShortcut, DefaultModeSwitcherShortcut);

    private static HotkeyBinding ResolveBinding(string shortcut, string defaultShortcut)
    {
        if (TryParse(shortcut, out HotkeyBinding binding) ||
            TryParse(defaultShortcut, out binding))
        {
            return binding;
        }

        throw new InvalidOperationException($"Default shortcut '{defaultShortcut}' must parse.");
    }

    public static bool TryParse(string? raw, out HotkeyBinding binding)
    {
        binding = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        uint modifiers = 0;
        uint? virtualKey = null;
        string? keyDisplay = null;

        foreach (string part in raw.Split('+', StringSplitOptions.TrimEntries))
        {
            if (part.Length == 0)
            {
                return false;
            }

            uint modifier = ParseModifier(part);
            if (modifier != 0)
            {
                if ((modifiers & modifier) != 0)
                {
                    return false;
                }

                modifiers |= modifier;
                continue;
            }

            if (virtualKey is not null || !TryParseMainKey(part, out uint vk, out string display))
            {
                return false;
            }

            virtualKey = vk;
            keyDisplay = display;
        }

        if (modifiers == 0 || virtualKey is null || keyDisplay is null)
        {
            return false;
        }

        // Shift plus a letter or digit is ordinary typing (capitals, symbols); a global hotkey there would swallow it.
        if (modifiers == NativeMethods.MOD_SHIFT && IsTypingKey(virtualKey.Value))
        {
            return false;
        }

        binding = new HotkeyBinding(modifiers, virtualKey.Value, FormatDisplay(modifiers, keyDisplay));
        return true;
    }

    public static bool IsModifierVk(uint vk, uint modifiersMask)
    {
        if ((modifiersMask & NativeMethods.MOD_ALT) != 0 &&
            (vk == NativeMethods.VK_MENU || vk == NativeMethods.VK_LMENU || vk == NativeMethods.VK_RMENU))
        {
            return true;
        }

        if ((modifiersMask & NativeMethods.MOD_CONTROL) != 0 &&
            (vk == NativeMethods.VK_CONTROL || vk == VkLControl || vk == VkRControl))
        {
            return true;
        }

        return (modifiersMask & NativeMethods.MOD_SHIFT) != 0 &&
            (vk == NativeMethods.VK_SHIFT || vk == NativeMethods.VK_LSHIFT || vk == NativeMethods.VK_RSHIFT);
    }

    private static bool IsTypingKey(uint vk) =>
        char.IsAsciiLetterUpper((char)vk) || char.IsAsciiDigit((char)vk);

    private static uint ParseModifier(string token)
    {
        if (token.Equals("Alt", StringComparison.OrdinalIgnoreCase))
        {
            return NativeMethods.MOD_ALT;
        }

        if (token.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
            token.Equals("Control", StringComparison.OrdinalIgnoreCase))
        {
            return NativeMethods.MOD_CONTROL;
        }

        return token.Equals("Shift", StringComparison.OrdinalIgnoreCase) ? NativeMethods.MOD_SHIFT : 0;
    }

    private static bool TryParseMainKey(string token, out uint vk, out string display)
    {
        vk = 0;
        display = string.Empty;

        if (token.Length == 1)
        {
            // Win32 VK codes for A-Z and 0-9 equal their uppercase ASCII values.
            char c = char.ToUpperInvariant(token[0]);
            if (!char.IsAsciiLetterUpper(c) && !char.IsAsciiDigit(c))
            {
                return false;
            }

            vk = c;
            display = c.ToString();
            return true;
        }

        if ((token[0] != 'F' && token[0] != 'f') ||
            !int.TryParse(token.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
            number < 1 || number > MaxFunctionKey)
        {
            return false;
        }

        vk = VkF1 + (uint)(number - 1);
        display = "F" + number.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    private static string FormatDisplay(uint modifiers, string keyDisplay)
    {
        string display = string.Empty;
        if ((modifiers & NativeMethods.MOD_CONTROL) != 0)
        {
            display += "Ctrl+";
        }

        if ((modifiers & NativeMethods.MOD_ALT) != 0)
        {
            display += "Alt+";
        }

        if ((modifiers & NativeMethods.MOD_SHIFT) != 0)
        {
            display += "Shift+";
        }

        return display + keyDisplay;
    }
}
