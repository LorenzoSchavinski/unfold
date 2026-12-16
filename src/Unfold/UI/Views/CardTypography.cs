using System;
using System.Globalization;
using System.Text;
using System.Windows.Controls;
using System.Windows.Data;
using Unfold.Models;
using static Unfold.Models.ScriptTokenHelper;

namespace Unfold.UI.Views;

internal static class CardTypography
{
    public static double TitleFontSize(double body) => body + 2.5;

    public static double TitleSize(string title, AppearanceSettings appearance) =>
        ContainsCjk(title) ? appearance.CjkTitleSize : TitleFontSize(appearance.PopupFontSize);

    // Scale by the default title ratio and round to the nearest half step.
    public static double ListSize(string text, double normalSize) =>
        ContainsCjk(text) ? Math.Round(normalSize * 1.25 * 2, MidpointRounding.AwayFromZero) / 2 : normalSize;

    private static bool ContainsCjk(string text)
    {
        foreach (Rune rune in text.EnumerateRunes())
            if (GetScript(rune) is TokenScript.CjkJapanese or TokenScript.Hangul or TokenScript.Bopomofo)
                return true;

        return false;
    }

    // A reused card can switch scripts after loading, translation or tab selection.
    public static void BindTitle(TextBlock title, AppearanceSettings appearance, bool setLineHeight = false)
    {
        if (title.GetBindingExpression(TextBlock.FontSizeProperty)?.ParentBinding.ConverterParameter
            is AppearanceSettings previous && previous.PopupFontSize == appearance.PopupFontSize &&
            previous.CjkTitleSize == appearance.CjkTitleSize) return;

        Binding SizeBinding(TitleConverter converter) => new(nameof(TextBlock.Text))
        {
            Source = title,
            Mode = BindingMode.OneWay,
            Converter = converter,
            ConverterParameter = appearance,
        };

        title.SetBinding(TextBlock.FontSizeProperty, SizeBinding(TitleConverter.FontSize));
        if (setLineHeight) title.SetBinding(TextBlock.LineHeightProperty, SizeBinding(TitleConverter.LineHeight));
    }

    private sealed class TitleConverter(bool lineHeight) : IValueConverter
    {
        internal static readonly TitleConverter FontSize = new(false);
        internal static readonly TitleConverter LineHeight = new(true);

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            double size = TitleSize((string)value, (AppearanceSettings)parameter);
            return lineHeight ? Math.Round(size * 1.32) : size;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
