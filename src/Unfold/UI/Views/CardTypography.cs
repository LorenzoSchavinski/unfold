using System;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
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

    internal static bool ContainsCjk(string text)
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
            previous.CjkTitleSize == appearance.CjkTitleSize &&
            string.Equals(previous.FontFamily, appearance.FontFamily, StringComparison.Ordinal)) return;

        Binding TextBinding(IValueConverter converter) => new(nameof(TextBlock.Text))
        {
            Source = title,
            Mode = BindingMode.OneWay,
            Converter = converter,
            ConverterParameter = appearance,
        };

        title.SetBinding(TextBlock.FontSizeProperty, TextBinding(TitleConverter.FontSize));
        title.FontFamily = ThemeApplicator.CreateFontFamily(appearance.FontFamily);
        title.FontWeight = FontWeights.SemiBold;
        if (setLineHeight) title.SetBinding(TextBlock.LineHeightProperty, TextBinding(TitleConverter.LineHeight));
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

// Fixed pixel hinting can select jagged bitmap strikes in East Asian fonts.
// Keep the selected typeface and use outline rendering for these runs.
public sealed class CardText : TextBlock
{
    static CardText() => TextProperty.OverrideMetadata(typeof(CardText),
        new FrameworkPropertyMetadata(static (target, args) => ApplyRendering(target, (string)args.NewValue)));

    internal static void ApplyRendering(DependencyObject target, string text)
    {
        if (CardTypography.ContainsCjk(text))
        {
            TextOptions.SetTextFormattingMode(target, TextFormattingMode.Ideal);
            TextOptions.SetTextHintingMode(target, TextHintingMode.Animated);
        }
        else
        {
            target.ClearValue(TextOptions.TextFormattingModeProperty);
            target.ClearValue(TextOptions.TextHintingModeProperty);
        }
    }
}

internal sealed class CardTitle : Decorator
{
    private const int MaxLines = 3;
    private readonly TextBlock _text = new()
    {
        FontWeight = FontWeights.SemiBold,
        TextWrapping = TextWrapping.Wrap,
        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
    };
    private string _title = string.Empty;
    private InlineUIContainer? _badge;
    private double _measuredWidth = double.NaN;

    public CardTitle()
    {
        _text.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        Child = _text;
    }

    internal void SetContent(string title, string? badge, AppearanceSettings appearance)
    {
        AppearanceSettings clean = appearance.Sanitize();
        _title = title.Trim();
        CardText.ApplyRendering(_text, _title);
        _text.FontFamily = ThemeApplicator.CreateFontFamily(clean.FontFamily);
        _text.FontSize = CardTypography.TitleSize(_title, clean);
        _text.LineHeight = Math.Round(_text.FontSize * 1.32);
        _text.ToolTip = _title.Length > 0 ? _title : null;
        AutomationProperties.SetName(_text, _title);
        _badge = string.IsNullOrWhiteSpace(badge) ? null
            : new InlineUIContainer(CreateTopicPill(badge.Trim(), _text.FontFamily))
            {
                BaselineAlignment = BaselineAlignment.Center,
            };
        _measuredWidth = double.NaN;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (_measuredWidth != constraint.Width && constraint.Width > 0)
        {
            _measuredWidth = constraint.Width;
            FitTitle(constraint.Width);
        }

        return base.MeasureOverride(constraint);
    }

    private void FitTitle(double width)
    {
        if (_title.Length == 0)
        {
            _text.Inlines.Clear();
            return;
        }

        var available = new Size(width, double.PositiveInfinity);
        double heightLimit = _text.LineHeight * MaxLines;
        double Measure(string text, InlineUIContainer? badge)
        {
            _text.Inlines.Clear();
            _text.Inlines.Add(new Run(text));
            if (badge is not null) _text.Inlines.Add(badge);
            _text.Measure(available);
            return _text.DesiredSize.Height;
        }

        bool Fits(string text)
        {
            double without = Measure(text, null);
            if (without > heightLimit) return false;
            return _badge is null || Measure(text, _badge) <= without;
        }

        var pill = (Border?)_badge?.Child;
        pill?.SetResourceReference(MaxWidthProperty, "BadgeMaxWidth");
        if (Fits(_title)) return;

        int[] starts = StringInfo.ParseCombiningCharacters(_title);
        if (_badge is not null && starts.Length > 1)
        {
            // Keep a trailing word with its badge when moving it preserves the full title.
            int space = _title.LastIndexOf(' ');
            if (space > 0 && Array.BinarySearch(starts, space + 1) >= 0 &&
                Fits(_title[..space].TrimEnd() + "\n" + _title[(space + 1)..])) return;
            if (Fits(_title.Insert(starts[^1], "\n"))) return;
        }

        string Prefix(int count) => _title[..starts[count]].TrimEnd() + "\u2026";
        int low = 1, high = starts.Length - 1;
        int best = 0;
        while (low <= high)
        {
            int count = low + (high - low) / 2;
            if (Measure(Prefix(count), _badge) <= heightLimit)
            {
                best = count;
                low = count + 1;
            }
            else high = count - 1;
        }

        // Total height is monotonic, but a badge can wrap alone at any line boundary.
        for (int count = best; count > 0; count--)
            if (Fits(Prefix(count))) return;

        string minimum = starts.Length == 1 ? _title : Prefix(1);
        Measure(minimum, null);
        if (pill is null) return;
        _text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        pill.MaxWidth = Math.Clamp(width - _text.DesiredSize.Width - pill.Margin.Left, 0, pill.MaxWidth);
        Measure(minimum, _badge);
    }

    private static Border CreateTopicPill(string text, FontFamily baseFamily)
    {
        var label = new TextBlock
        {
            Text = text,
            FontFamily = baseFamily,
            FontWeight = FontWeights.Normal,
            TextWrapping = TextWrapping.NoWrap,
            LineHeight = double.NaN,
            LineStackingStrategy = LineStackingStrategy.MaxHeight,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        label.SetResourceReference(TextBlock.FontSizeProperty, "BadgeSize");
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        var pill = new Border
        {
            Child = label,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = text,
        };
        AutomationProperties.SetName(pill, text);
        pill.SetResourceReference(Border.PaddingProperty, "BadgePadding");
        pill.SetResourceReference(Border.BorderThicknessProperty, "ThinBorder");
        pill.SetResourceReference(Border.CornerRadiusProperty, "TabRadius");
        pill.SetResourceReference(Border.BackgroundProperty, "SurfaceElevatedBrush");
        pill.SetResourceReference(Border.BorderBrushProperty, "BorderSubtleBrush");
        return pill;
    }
}
