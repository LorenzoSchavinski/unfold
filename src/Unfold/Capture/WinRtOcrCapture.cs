using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;
using Unfold.Storage;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace Unfold.Capture;

public sealed class WinRtOcrCapture : ITextCaptureSource
{
    private const int UpscaleFactor = 2;
    private const double ExactHitTolerancePx = 2.0;
    private const double MaxHorizontalDistancePx = 12.0;
    private const double MaxVerticalDistancePx = 10.0;
    private const double MaxStitchGapPx = 6.0;
    private const int CursorContrastRadiusPx = 16;
    private const int CursorContrastStridePx = 2;
    private const int CursorContrastMinDelta = 24;

    private readonly SettingsStore? _settingsStore;

    public WinRtOcrCapture(SettingsStore settingsStore)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        _settingsStore = settingsStore;
    }

    public WinRtOcrCapture()
    {
    }

    public string Name => "WinRtOcr";

    public static void ClearEngineCache() => OcrEngineCache.Clear();

    public static IReadOnlyList<(string Tag, string DisplayName)> GetInstalledLanguages() =>
        OcrEngineCache.GetInstalledLanguages();

    internal static bool ContainsCjkLetter(string text) => OcrRecognizerSelector.ContainsCjkLetter(text);

    public async Task<CaptureContext?> TryCaptureAtPointAsync(
        ScreenPoint physicalPoint, string sourceAppTitle, CancellationToken cancellationToken, CaptureOptions options = default) =>
        (await TryCaptureAtPointWithReasonAsync(physicalPoint, sourceAppTitle, cancellationToken, options).ConfigureAwait(false)).Context;

    internal async Task<(CaptureContext? Context, CaptureFailureReason Reason)> TryCaptureAtPointWithReasonAsync(
        ScreenPoint physicalPoint, string sourceAppTitle, CancellationToken cancellationToken, CaptureOptions options = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Stopwatch stopwatch = Stopwatch.StartNew();

        try
        {
            OcrEngine? engine = OcrEngineCache.GetOrCreatePrimaryEngine(_settingsStore?.Current.ReadingLanguage, out bool isExplicitSelection);
            if (engine is null)
            {
                return (null, CaptureFailureReason.OcrUnavailable);
            }

            NativeMethods.RECT bounds = NativeMethods.GetVirtualScreenBounds();
            int boundsWidth = bounds.Right - bounds.Left;
            int boundsHeight = bounds.Bottom - bounds.Top;
            if (boundsWidth <= 0 || boundsHeight <= 0)
            {
                return (null, CaptureFailureReason.CaptureBlocked);
            }

            (NativeMethods.RECT monitor, _, _) = NativeMethods.GetMonitorMetricsAtPoint(physicalPoint.PhysicalX, physicalPoint.PhysicalY);
            (int cropWidth, int cropHeight) = OcrTextLayout.GetHoverCropSize(
                monitor.Right - monitor.Left, monitor.Bottom - monitor.Top, boundsWidth, boundsHeight, (int)(OcrEngine.MaxImageDimension / UpscaleFactor));

            int cropLeft = Math.Clamp(physicalPoint.PhysicalX - (cropWidth / 2), bounds.Left, bounds.Right - cropWidth);
            int cropTop = Math.Clamp(physicalPoint.PhysicalY - (cropHeight / 2), bounds.Top, bounds.Bottom - cropHeight);

            var probe = new HoverProbe(
                new ScaledPoint((physicalPoint.PhysicalX - cropLeft) * (double)UpscaleFactor, (physicalPoint.PhysicalY - cropTop) * (double)UpscaleFactor),
                options.AllowSingleCharacter);

            using SoftwareBitmap softwareBitmap = CaptureUpscaledScreenCrop(
                cropLeft, cropTop, cropWidth, cropHeight, probe.Point, out bool hasContrastNearCursor);
            cancellationToken.ThrowIfCancellationRequested();

            OcrResult primaryResult = await engine.RecognizeAsync(softwareBitmap).AsTask(cancellationToken).ConfigureAwait(false);
            HoverRead read = ReadAtPoint(primaryResult, probe, engine.RecognizerLanguage.LanguageTag, isPrimary: true);
            bool shouldRetry = read.Hit is null
                ? hasContrastNearCursor
                : OcrRecognizerSelector.ShouldTryHoverFallbacks(read.Word, read.Line, options.AllowSingleCharacter);
            if (!isExplicitSelection && shouldRetry)
            {
                read = await ReadWithFallbacksAsync(softwareBitmap, read, probe, cancellationToken).ConfigureAwait(false);
            }

            if (read.Hit is not (OcrLine hitLine, int hitIndex))
            {
                return (null, CaptureFailureReason.NoTextAtCursor);
            }

            string term = read.Word.Text;
            CursorTextSpan? cursorSpan = options.CaptureCursorSpan || term.Length == 0
                ? BuildCursorSpan(hitLine, hitIndex, probe.Point.X)
                : null;

            if (term.Length == 0 && cursorSpan is not null)
            {
                term = options.AllowSingleCharacter ? GetLetterOrDigitAtCursor(cursorSpan) : GetMeaningfulGraphemeAtCursor(cursorSpan);
            }

            if (string.IsNullOrEmpty(term))
            {
                return (null, CaptureFailureReason.NoTextAtCursor);
            }

            string rawParagraph = string.Join("\n", read.Result.Lines.Select(static line => line.Text));
            string paragraph = TermTextSanitizer.ExtractParagraphWindow(rawParagraph, term);

            var context = new CaptureContext(
                term, paragraph, sourceAppTitle, physicalPoint, CaptureTriggerKind.Hover, CaptureSource: Name,
                CaptureMs: stopwatch.ElapsedMilliseconds, CursorSpan: options.CaptureCursorSpan ? cursorSpan : null);
            return (context, CaptureFailureReason.None);
        }
        catch (Exception ex) when (ex is Win32Exception or COMException)
        {
            return (null, CaptureFailureReason.CaptureBlocked);
        }
    }

    // Re-reads the same bitmap with other installed recognizers and keeps whichever reading scores best.
    private static async Task<HoverRead> ReadWithFallbacksAsync(
        SoftwareBitmap bitmap, HoverRead primary, HoverProbe probe, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> plan = OcrEngineCache.PlanInstalledFallbacks(primary.Line.LanguageTag, OcrRecognizerSelector.MaxHoverFallbackRetries);
        var reads = new List<HoverRead>(plan.Count + 1) { primary };
        for (int i = 0; i < plan.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (OcrEngineCache.GetOrCreateExactEngine(plan[i]) is not OcrEngine engine)
            {
                continue;
            }

            OcrResult result = await engine.RecognizeAsync(bitmap).AsTask(cancellationToken).ConfigureAwait(false);
            HoverRead read = ReadAtPoint(result, probe, plan[i], isPrimary: false);
            reads.Add(read);
            if (read.Hit is not null
                && !OcrRecognizerSelector.ShouldTryHoverFallbacks(read.Word, read.Line, probe.AllowSingleCharacter)
                && (OcrRecognizerSelector.CanStopRetrying(read.Word, plan, i + 1)
                    || OcrRecognizerSelector.CanStopRetrying(read.Line, plan, i + 1)))
            {
                break;
            }
        }

        return reads[OcrRecognizerSelector.SelectBestIndex(reads.ConvertAll(static read => (read.Word, read.Line)))];
    }

    // The hovered word decides the winner; the hit line backs it up, as one word is often too short to judge.
    private static HoverRead ReadAtPoint(OcrResult result, HoverProbe probe, string languageTag, bool isPrimary)
    {
        (OcrLine Line, int WordIndex)? hit = FindWordAtPoint(result, probe.Point);
        if (hit is not (OcrLine line, int wordIndex))
        {
            var empty = new OcrCandidate(languageTag, string.Empty, 0, 0, isPrimary);
            return new HoverRead(result, null, empty, empty);
        }

        string term = TermTextSanitizer.CleanTerm(StitchCompoundWord(line, wordIndex), probe.AllowSingleCharacter);
        return new HoverRead(
            result, hit, BuildWordCandidate(term, languageTag, isPrimary), BuildHoverCandidate(line, languageTag, isPrimary));
    }

    private static OcrCandidate BuildWordCandidate(string term, string languageTag, bool isPrimary) =>
        new(languageTag, term, term.Length == 0 ? 0 : 1, OcrRecognizerSelector.IsSingleCharWord(term) ? 1 : 0, isPrimary);

    private static OcrCandidate BuildHoverCandidate(OcrLine line, string languageTag, bool isPrimary)
    {
        IReadOnlyList<OcrWord> words = line.Words;
        int singleCharWords = words.Count(static word => OcrRecognizerSelector.IsSingleCharWord(word.Text));
        return new OcrCandidate(languageTag, line.Text, words.Count, singleCharWords, isPrimary);
    }

    private static SoftwareBitmap CaptureUpscaledScreenCrop(
        int left, int top, int width, int height, ScaledPoint cursorPoint, out bool hasContrastNearCursor)
    {
        using var rawBitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (Graphics rawGraphics = Graphics.FromImage(rawBitmap))
        {
            rawGraphics.CopyFromScreen(left, top, 0, 0, new Size(width, height), CopyPixelOperation.SourceCopy);
        }

        var scaledArea = new Rectangle(0, 0, width * UpscaleFactor, height * UpscaleFactor);
        using var scaledBitmap = new Bitmap(scaledArea.Width, scaledArea.Height, PixelFormat.Format32bppArgb);
        using (Graphics scaledGraphics = Graphics.FromImage(scaledBitmap))
        {
            scaledGraphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            scaledGraphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            scaledGraphics.DrawImage(rawBitmap, scaledArea, new Rectangle(0, 0, width, height), GraphicsUnit.Pixel);
        }

        BitmapData data = scaledBitmap.LockBits(scaledArea, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        int length = data.Stride * data.Height;
        byte[] pixels = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            Marshal.Copy(data.Scan0, pixels, 0, length);
            // Screen copies leave alpha unreliable; the former BMP decode treated every pixel as opaque.
            for (int i = 3; i < length; i += 4)
            {
                pixels[i] = byte.MaxValue;
            }

            hasContrastNearCursor = HasVisibleContrastNearPoint(pixels, data.Stride, data.Width, data.Height, cursorPoint);
            return SoftwareBitmap.CreateCopyFromBuffer(
                pixels.AsBuffer(0, length),
                BitmapPixelFormat.Bgra8,
                data.Width,
                data.Height,
                BitmapAlphaMode.Premultiplied);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pixels);
            scaledBitmap.UnlockBits(data);
        }
    }

    // Skips fallback OCR passes over blank whitespace when primary OCR finds no hit near the cursor.
    private static bool HasVisibleContrastNearPoint(byte[] pixels, int stride, int width, int height, ScaledPoint point)
    {
        int centerX = (int)Math.Round(point.X);
        int centerY = (int)Math.Round(point.Y);
        int minX = Math.Clamp(centerX - CursorContrastRadiusPx, 0, width - 1);
        int maxX = Math.Clamp(centerX + CursorContrastRadiusPx, 0, width - 1);
        int minY = Math.Clamp(centerY - CursorContrastRadiusPx, 0, height - 1);
        int maxY = Math.Clamp(centerY + CursorContrastRadiusPx, 0, height - 1);

        int minLuma = 255;
        int maxLuma = 0;
        for (int y = minY; y <= maxY; y += CursorContrastStridePx)
        {
            int rowStart = y * stride;
            for (int x = minX; x <= maxX; x += CursorContrastStridePx)
            {
                int offset = rowStart + (x * 4);
                int luma = ((77 * pixels[offset + 2]) + (150 * pixels[offset + 1]) + (29 * pixels[offset])) >> 8;
                minLuma = Math.Min(minLuma, luma);
                maxLuma = Math.Max(maxLuma, luma);
                if (maxLuma - minLuma >= CursorContrastMinDelta)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static (OcrLine Line, int WordIndex)? FindWordAtPoint(OcrResult result, ScaledPoint point)
    {
        (OcrLine Line, int WordIndex)? exactMatch = null, sameLineMatch = null, crossLineMatch = null;
        double exactDistanceSq = double.MaxValue, sameLineDx = double.MaxValue, crossLineDy = double.MaxValue;

        foreach (OcrLine line in result.Lines)
        {
            IReadOnlyList<OcrWord> words = line.Words;
            bool lineCoversY = LineBandCoversY(words, point.Y);
            for (int i = 0; i < words.Count; i++)
            {
                var rect = words[i].BoundingRect;

                double dx = point.X < rect.Left
                    ? rect.Left - point.X
                    : (point.X > rect.Right ? point.X - rect.Right : 0.0);
                double dy = point.Y < rect.Top
                    ? rect.Top - point.Y
                    : (point.Y > rect.Bottom ? point.Y - rect.Bottom : 0.0);

                if (dx == 0.0 && dy == 0.0)
                {
                    return (line, i);
                }

                double distanceSq = (dx * dx) + (dy * dy);

                if (dx <= ExactHitTolerancePx && dy <= ExactHitTolerancePx)
                {
                    if (distanceSq < exactDistanceSq)
                    {
                        exactDistanceSq = distanceSq;
                        exactMatch = (line, i);
                    }

                    continue;
                }

                // Off-center hovers must not jump to a token on another line.
                if (lineCoversY && dx <= MaxHorizontalDistancePx && dx < sameLineDx)
                {
                    (sameLineDx, sameLineMatch) = (dx, (line, i));
                }
                else if (!lineCoversY && dx <= ExactHitTolerancePx && dy <= MaxVerticalDistancePx && dy < crossLineDy)
                {
                    (crossLineDy, crossLineMatch) = (dy, (line, i));
                }
            }
        }

        return exactMatch ?? sameLineMatch ?? crossLineMatch;
    }

    private static bool LineBandCoversY(IReadOnlyList<OcrWord> words, double y) => words.Any(word =>
        y >= word.BoundingRect.Top - ExactHitTolerancePx && y <= word.BoundingRect.Bottom + ExactHitTolerancePx);

    private static string StitchCompoundWord(OcrLine line, int wordIndex)
    {
        IReadOnlyList<OcrWord> words = line.Words;
        int start = wordIndex;
        int end = wordIndex;

        while (start > 0 && CanStitchAdjacent(words[start - 1], words[start]))
        {
            start--;
        }

        while (end + 1 < words.Count && CanStitchAdjacent(words[end], words[end + 1]))
        {
            end++;
        }

        if (start == end)
        {
            return words[wordIndex].Text;
        }

        var sb = new StringBuilder();
        for (int i = start; i <= end; i++)
        {
            sb.Append(words[i].Text);
        }

        return sb.ToString();
    }

    private static bool CanStitchAdjacent(OcrWord left, OcrWord right)
    {
        double gap = right.BoundingRect.Left - left.BoundingRect.Right;
        if (gap > MaxStitchGapPx)
        {
            return false;
        }

        string leftText = left.Text;
        string rightText = right.Text;
        if (leftText.Length == 0 || rightText.Length == 0)
        {
            return false;
        }

        return IsCompoundJoiner(leftText[^1]) || IsCompoundJoiner(rightText[0]);
    }

    private static bool IsCompoundJoiner(char c) => c is '-' or '_' or '.' or '/';

    private static CursorTextSpan? BuildCursorSpan(OcrLine line, int wordIndex, double scaledX)
    {
        IReadOnlyList<OcrWord> words = line.Words;
        OcrWord hitWord = words[wordIndex];
        string hitText = hitWord.Text;
        if (hitText.Length == 0)
        {
            return null;
        }

        // Rebuilt from words instead of OcrLine.Text so each word's start offset is known and
        // WinRT OCR's spurious spaces between adjacent CJK/kana words are dropped.
        var sb = new StringBuilder();
        int hitWordStart = 0;
        for (int i = 0; i < words.Count; i++)
        {
            string text = words[i].Text;
            if (i > 0 && !OcrTextLayout.IsCjkBoundary(words[i - 1].Text, text))
            {
                sb.Append(' ');
            }

            if (i == wordIndex)
            {
                hitWordStart = sb.Length;
            }

            sb.Append(text);
        }

        var rect = hitWord.BoundingRect;
        double fraction = rect.Width > 0 ? (scaledX - rect.Left) / rect.Width : 0.0;
        return new CursorTextSpan(sb.ToString(), hitWordStart + OcrRecognizerSelector.GetRuneStartAtFraction(hitText, fraction));
    }

    private static string GetLetterOrDigitAtCursor(CursorTextSpan span)
    {
        int offset = span.CursorOffset;
        if (offset < 0 || offset >= span.LineText.Length)
        {
            return string.Empty;
        }

        return Rune.TryGetRuneAt(span.LineText, offset, out Rune rune) && Rune.IsLetterOrDigit(rune)
            ? rune.ToString()
            : string.Empty;
    }

    private static string GetMeaningfulGraphemeAtCursor(CursorTextSpan span)
    {
        // The offset may land on a combining mark; start at its cluster's base.
        int start = Array.FindLast(StringInfo.ParseCombiningCharacters(span.LineText), s => s <= span.CursorOffset);
        string grapheme = StringInfo.GetNextTextElement(span.LineText, start);
        return TermTextSanitizer.IsMeaningfulSingleGrapheme(grapheme) ? grapheme : string.Empty;
    }

    private readonly record struct ScaledPoint(double X, double Y);

    private readonly record struct HoverProbe(ScaledPoint Point, bool AllowSingleCharacter);

    // Word holds the cleaned hovered term, which also becomes the captured term.
    private readonly record struct HoverRead(
        OcrResult Result,
        (OcrLine Line, int WordIndex)? Hit,
        OcrCandidate Word,
        OcrCandidate Line);
}
