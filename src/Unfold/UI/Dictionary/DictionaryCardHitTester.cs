using System;
using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using Unfold.Dictionary;
using Unfold.Models;

namespace Unfold.UI.Dictionary;

// Maps a screen point on a dictionary card to the text line and character under it, so Alt hover can look up card text.
internal static class DictionaryCardHitTester
{
    private const int MaxJapaneseDisplayChars = 8;
    private const double SnapToleranceDip = 6;
    private static readonly char[] LineBreaks = { '\r', '\n' };

    internal static bool TryGetLookupAtPhysicalPoint(
        DictionaryCardWindow cardWindow,
        ScreenPoint physicalPoint,
        [NotNullWhen(true)] out CursorTextSpan? span,
        out string term)
    {
        span = null;
        term = string.Empty;
        if (PresentationSource.FromVisual(cardWindow) is null) return false;

        var screenPoint = new Point(physicalPoint.PhysicalX, physicalPoint.PhysicalY);
        Point windowPoint = cardWindow.PointFromScreen(screenPoint);
        if (cardWindow.InputHitTest(windowPoint) is not DependencyObject hit ||
            FindContentTextBlock(cardWindow, hit) is not TextBlock textBlock)
            return false;

        if (PositionAt(textBlock, screenPoint) is not TextPointer pointer) return false;

        // Both sides come from TextRange so an InlineUIContainer (inline romanization) counts the same in text and offset.
        string text = new TextRange(textBlock.ContentStart, textBlock.ContentEnd).Text;
        int offset = new TextRange(textBlock.ContentStart, pointer).Text.Length;
        // A hit on a glyph's trailing half yields the position after it with backward gravity; step back onto that glyph.
        if (pointer.LogicalDirection == LogicalDirection.Backward && offset > 0) offset--;
        if (LineAt(text, offset) is not CursorTextSpan candidate) return false;

        // Single glyph terms stay valid: one kanji or hanzi is a full dictionary word.
        if (WordScanHelpers.AnchorAtJapanese(candidate) is CursorTextSpan anchored) term = JapaneseDisplay(anchored);
        else if (WordScanHelpers.ExtractWord(candidate) is string word) term = word;
        else return false;

        span = candidate;
        return true;
    }

    // Buttons (lock, candidate and pack pills) and card chrome carry no lookup text, so any such ancestor voids the hit.
    private static TextBlock? FindContentTextBlock(DictionaryCardWindow cardWindow, DependencyObject hit)
    {
        TextBlock? textBlock = null;
        for (DependencyObject? current = hit; current is not null;
             current = current is FrameworkContentElement inline ? inline.Parent : VisualTreeHelper.GetParent(current))
        {
            if (current is ButtonBase || IsChrome(cardWindow, current)) return null;
            textBlock ??= current as TextBlock;
        }

        return textBlock ?? SoleContentTextBlock(cardWindow, hit);
    }

    // Chip padding hits land on the chip Border. Its text is the one content TextBlock it holds, directly or in a
    // text only panel (a romanized chip pairs the reading with a chrome romanization). Panels holding anything else,
    // such as an entry body with sense rows, are layout rather than a chip and stay unmatched.
    private static TextBlock? SoleContentTextBlock(DictionaryCardWindow cardWindow, DependencyObject hit)
    {
        if (hit is not Decorator { Child: UIElement child }) return null;
        if (child is TextBlock single) return IsChrome(cardWindow, single) ? null : single;
        if (child is not Panel panel) return null;

        TextBlock? found = null;
        foreach (UIElement element in panel.Children)
        {
            if (element is not TextBlock candidate) return null;
            if (IsChrome(cardWindow, candidate)) continue;
            if (found is not null) return null;
            found = candidate;
        }

        return found;
    }

    // An exact glyph hit wins. Otherwise the point (clamped into the block, so chip padding maps to its edge glyph)
    // snaps to the nearest caret, accepted only when that caret is close enough to be a line gap or glyph edge miss
    // rather than distant empty space in a wide block.
    private static TextPointer? PositionAt(TextBlock textBlock, Point screenPoint)
    {
        if (PopupCardLayoutHelper.TextPositionAt(textBlock, screenPoint) is TextPointer exact) return exact;
        Point localPoint = textBlock.PointFromScreen(screenPoint);
        var point = new Point(
            Math.Clamp(localPoint.X, 0, textBlock.ActualWidth),
            Math.Clamp(localPoint.Y, 0, textBlock.ActualHeight));
        if (textBlock.GetPositionFromPoint(point, snapToText: true) is not TextPointer snapped) return null;

        return IsNear(snapped.GetCharacterRect(LogicalDirection.Forward), point)
            || IsNear(snapped.GetCharacterRect(LogicalDirection.Backward), point)
            ? snapped
            : null;
    }

    private static bool IsNear(Rect caret, Point point)
    {
        if (caret.IsEmpty) return false;
        double dx = Math.Max(0, Math.Max(caret.Left - point.X, point.X - caret.Right));
        double dy = Math.Max(0, Math.Max(caret.Top - point.Y, point.Y - caret.Bottom));
        return dx <= SnapToleranceDip && dy <= SnapToleranceDip;
    }

    // The On and Kun row labels are the only direct TextBlock children of their rows; the readings sit in chip panels.
    private static bool IsChrome(DictionaryCardWindow cardWindow, DependencyObject element) =>
        ReferenceEquals(element, cardWindow.FooterContainer)
        || ReferenceEquals(element, cardWindow.HeadwordText)
        || ReferenceEquals(element, cardWindow.KanjiGlyphText)
        || ReferenceEquals(element, cardWindow.InflectionText)
        || ReferenceEquals(element, cardWindow.NoticeText)
        || ReferenceEquals(element, cardWindow.StatsPanel)
        || (element is TextBlock { Parent: var parent }
            && (ReferenceEquals(parent, cardWindow.OnRow) || ReferenceEquals(parent, cardWindow.KunRow)))
        || (element is FrameworkElement { Tag: var tag } && ReferenceEquals(tag, DictionaryCardContentBuilder.NonContentTag));

    private static CursorTextSpan? LineAt(string text, int offset)
    {
        int start = offset == 0 ? 0 : text.LastIndexOfAny(LineBreaks, offset - 1) + 1;
        int end = text.IndexOfAny(LineBreaks, offset);
        if (end < 0) end = text.Length;

        string line = text[start..end];
        return line.Length == 0 ? null : new CursorTextSpan(line, Math.Min(offset - start, line.Length - 1));
    }

    // The lookup scans the line itself; this slice only names the card and dedupes repeated hovers.
    private static string JapaneseDisplay(CursorTextSpan anchored)
    {
        string line = anchored.LineText;
        int start = anchored.CursorOffset;
        int end = start;
        while (end < line.Length && end - start < MaxJapaneseDisplayChars
            && !WordScanHelpers.IsBoundary(line[end])
            && !WordScanHelpers.IsNonJapaneseLetterAt(line, end))
            end += char.IsSurrogatePair(line, end) ? 2 : 1;

        return line[start..end];
    }
}
