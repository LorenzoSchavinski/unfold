using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Unfold.Models;

namespace Unfold.UI.Views;

internal static class WindowChromeHelper
{
    private const int DwmwaUseImmersiveDarkModeFallback = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    private static readonly Color FallbackBg = Color.FromRgb(0x14, 0x17, 0x1E);
    private static readonly Color FallbackText = Color.FromRgb(0xF3, 0xF5, 0xF8);
    private static readonly Color FallbackBorder = Color.FromRgb(0x2A, 0x30, 0x3D);

    internal static void ApplyThemeTitleBar(Window window, AppearanceSettings appearance)
    {
        if (window is null || appearance is null)
        {
            return;
        }

        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        Color bg = ParseColor(appearance.WindowBgColorHex, FallbackBg);
        Color text = ParseColor(appearance.TextColorHex, FallbackText);
        Color border = ParseColor(appearance.BorderColorHex, FallbackBorder);

        double luminance = (0.299 * bg.R) + (0.587 * bg.G) + (0.114 * bg.B);
        int darkMode = luminance < 128 ? 1 : 0;

        int captionColor = ToColorRef(bg);
        int textColor = ToColorRef(text);
        int borderColor = ToColorRef(border);

        try
        {
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkMode, sizeof(int)) != 0)
            {
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeFallback, ref darkMode, sizeof(int));
            }

            _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionColor, sizeof(int));
            _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref textColor, sizeof(int));
            _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColor, sizeof(int));
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    private static Color ParseColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return fallback;
        }

        try
        {
            if (ColorConverter.ConvertFromString(hex.Trim()) is Color color)
            {
                return color;
            }
        }
        catch (FormatException)
        {
        }
        catch (NotSupportedException)
        {
        }

        return fallback;
    }

    private static int ToColorRef(Color color)
    {
        return (color.B << 16) | (color.G << 8) | color.R;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
