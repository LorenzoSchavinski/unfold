using System;
using System.Buffers;
using System.Globalization;
using System.Text;

namespace Unfold.Capture;

internal static class OcrTextLayout
{
    internal const int ContextWidth = 560;
    internal const int ContextHeight = 220;

    internal static (int Width, int Height) GetHoverCropSize(
        int monitorWidth, int monitorHeight, int boundsWidth, int boundsHeight, int maxOcrDimension)
    {
        int effectiveWidth = monitorHeight > 0 ? Math.Min(monitorWidth, monitorHeight * 2) : monitorWidth;
        int width = Math.Min(Math.Max(ContextWidth, effectiveWidth / 2), Math.Min(boundsWidth, maxOcrDimension));
        int height = Math.Min(Math.Max(ContextHeight, effectiveWidth / 10), Math.Min(boundsHeight, maxOcrDimension));
        return (Math.Max(1, width), Math.Max(1, height));
    }

    // Maps a horizontal fraction of a word box to the UTF-16 start of the rune under it, weighting runes by visual
    // width so wide glyphs in mixed words such as "愛love" do not shift the offset. Never lands on a low surrogate.
    public static int GetRuneStartAtFraction(string text, double fraction)
    {
        double totalWeight = 0.0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            totalWeight += GetVisualWidthWeight(rune);
        }

        double target = Math.Clamp(fraction, 0.0, 0.999999) * totalWeight;
        double cumulative = 0.0;
        int offset = 0;
        int lastVisibleStart = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            double weight = GetVisualWidthWeight(rune);
            if (weight > 0.0)
            {
                cumulative += weight;
                if (target < cumulative)
                {
                    return offset;
                }

                lastVisibleStart = offset;
            }

            offset += rune.Utf16SequenceLength;
        }

        return lastVisibleStart;
    }

    // Both sides must be CJK so mixed text like "Hello 世界" keeps its real space.
    public static bool IsCjkBoundary(string previous, string next) =>
        previous.Length > 0
        && next.Length > 0
        && Rune.DecodeLastFromUtf16(previous, out Rune last, out _) == OperationStatus.Done
        && Rune.DecodeFromUtf16(next, out Rune first, out _) == OperationStatus.Done
        && IsCjkGlyph(last)
        && IsCjkGlyph(first);

    // CJK and fullwidth punctuation and digits get the same spurious spaces as CJK letters; fullwidth Latin letters do not.
    private static bool IsCjkGlyph(Rune rune) =>
        OcrRecognizerSelector.IsCjkLetter(rune)
        || rune.Value is >= 0x3000 and <= 0x303F
        || (rune.Value is >= 0xFF00 and <= 0xFFEF && !Rune.IsLetter(rune));

    // Spacing combining marks (common in Indic scripts) take visible width, so only non-spacing and enclosing marks weigh 0.
    private static double GetVisualWidthWeight(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark ? 0.0
        : IsEastAsianWide(rune) ? 2.0
        : 1.0;

    // East Asian Wide/Fullwidth: Hangul Jamo, CJK symbols, kana, Yi, Hangul syllables, CJK ideographs, fullwidth forms.
    private static bool IsEastAsianWide(Rune rune) => rune.Value is
        (>= 0x1100 and <= 0x115F) or (>= 0x2E80 and <= 0x303E) or (>= 0x3041 and <= 0x33FF)
        or (>= 0x3400 and <= 0x4DBF) or (>= 0x4E00 and <= 0x9FFF) or (>= 0xA000 and <= 0xA4CF)
        or (>= 0xA960 and <= 0xA97F) or (>= 0xAC00 and <= 0xD7A3) or (>= 0xF900 and <= 0xFAFF)
        or (>= 0xFE30 and <= 0xFE4F) or (>= 0xFF00 and <= 0xFF60) or (>= 0xFFE0 and <= 0xFFE6)
        or (>= 0x1B000 and <= 0x1B16F) or (>= 0x20000 and <= 0x3FFFD);
}
