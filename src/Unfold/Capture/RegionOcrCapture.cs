using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;
using Unfold.Storage;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace Unfold.Capture;

// PhysicalRect is in 0-based physical pixels relative to FrozenDesktop (a snapshot of the whole
// virtual screen), so it crops FrozenDesktop directly without a virtual-screen offset.
public sealed record RegionCaptureResult(
    Rectangle PhysicalRect,
    Bitmap FrozenDesktop,
    ScreenPoint AnchorPoint,
    string SourceAppTitle);

internal sealed class RegionOcrCapture
{
    private const string CaptureSourceName = "RegionOcr";
    private const double UpscaleFactor = 2.0;
    private const int UpscaleMaxCropDimensionPx = 1200;
    private const int BorderPaddingPx = 8;
    private const int MaxGlyphDimensionPx = 256;
    private const int MaxTermLength = 200;
    private const string NoTextDetail = "No readable text found in the selected area.";

    private readonly SettingsStore _settingsStore;

    public RegionOcrCapture(SettingsStore settingsStore)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        _settingsStore = settingsStore;
    }

    public async Task<CaptureAttemptResult> CaptureRegionAsync(
        RegionCaptureResult region,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(region);

        try
        {
            return await Task.Run(() => RecognizeRegionAsync(region, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            region.FrozenDesktop.Dispose();
        }
    }

    private async Task<CaptureAttemptResult> RecognizeRegionAsync(
        RegionCaptureResult region,
        CancellationToken cancellationToken)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();

        OcrEngine? engine = OcrEngineCache.GetOrCreatePrimaryEngine(
            _settingsStore.Current.ReadingLanguage,
            out bool isExplicitSelection);
        if (engine is null)
        {
            return Failed(CaptureFailureReason.OcrUnavailable, region.AnchorPoint, null);
        }

        Rectangle sourceRect = Rectangle.Intersect(
            new Rectangle(0, 0, region.FrozenDesktop.Width, region.FrozenDesktop.Height),
            region.PhysicalRect);
        if (sourceRect.Width <= 0 || sourceRect.Height <= 0)
        {
            return Failed(CaptureFailureReason.NoTextInRegion, region.AnchorPoint, NoTextDetail);
        }

        try
        {
            RegionRead read = await ReadCropAsync(region.FrozenDesktop, sourceRect, engine, isExplicitSelection,
                repeat: false, cancellationToken).ConfigureAwait(false);
            if (Math.Max(sourceRect.Width, sourceRect.Height) <= MaxGlyphDimensionPx &&
                !OcrRecognizerSelector.HasLetterOrDigit(read.SingleLine))
            {
                read = await ReadCropAsync(region.FrozenDesktop, sourceRect, engine, isExplicitSelection,
                    repeat: true, cancellationToken).ConfigureAwait(false);
            }

            string term = BuildTerm(read.SingleLine);
            if (term.Length == 0)
            {
                return Failed(CaptureFailureReason.NoTextInRegion, region.AnchorPoint, NoTextDetail);
            }

            string fullText = string.Join("\n", read.Lines);

            var context = new CaptureContext(
                term,
                fullText,
                region.SourceAppTitle,
                region.AnchorPoint,
                CaptureTriggerKind.Selection,
                CaptureSource: CaptureSourceName,
                CaptureMs: stopwatch.ElapsedMilliseconds);
            return new CaptureAttemptResult(context, CaptureFailureReason.None, region.AnchorPoint);
        }
        // ExternalException covers WinRT COMException and GDI+ failures; ArgumentException covers invalid bitmap parameters.
        catch (Exception ex) when (ex is ExternalException or ArgumentException)
        {
            return Failed(CaptureFailureReason.OcrUnavailable, region.AnchorPoint, ex.Message);
        }
    }

    private static CaptureAttemptResult Failed(CaptureFailureReason reason, ScreenPoint anchorPoint, string? detail) =>
        new(null, reason, anchorPoint, detail);

    private static async Task<RegionRead> ReadCropAsync(
        Bitmap desktop, Rectangle sourceRect, OcrEngine engine, bool isExplicitSelection,
        bool repeat, CancellationToken cancellationToken)
    {
        using var memoryStream = new MemoryStream();
        WritePaddedUpscaledCropToBmp(desktop, sourceRect, memoryStream, repeat);
        memoryStream.Position = 0;
        cancellationToken.ThrowIfCancellationRequested();

        using IRandomAccessStream randomAccessStream =
            WindowsRuntimeStreamExtensions.AsRandomAccessStream(memoryStream);
        BitmapDecoder decoder = await BitmapDecoder
            .CreateAsync(randomAccessStream)
            .AsTask(cancellationToken)
            .ConfigureAwait(false);

        using SoftwareBitmap softwareBitmap = await decoder
            .GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied)
            .AsTask(cancellationToken)
            .ConfigureAwait(false);

        OcrResult primaryResult = await engine.RecognizeAsync(softwareBitmap).AsTask(cancellationToken).ConfigureAwait(false);
        RegionRead read = ReadResult(primaryResult, engine.RecognizerLanguage.LanguageTag, isPrimary: true, repeat);
        // The user drew the box around intentional text, so a lone boxed character is a real term in every mode.
        if (!isExplicitSelection && OcrRecognizerSelector.ShouldTryFallbacks(read.Candidate, allowSingleCharacter: true))
        {
            read = await ReadWithFallbacksAsync(softwareBitmap, read, repeat, cancellationToken).ConfigureAwait(false);
        }

        return read;
    }

    // Re-reads the same bitmap with other installed recognizers and keeps whichever reading scores best.
    private static async Task<RegionRead> ReadWithFallbacksAsync(
        SoftwareBitmap bitmap,
        RegionRead primary,
        bool repeat,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> plan = OcrEngineCache.PlanInstalledFallbacks(
            primary.Candidate.LanguageTag,
            OcrRecognizerSelector.MaxRegionFallbackRetries);
        var reads = new List<RegionRead>(plan.Count + 1) { primary };
        for (int i = 0; i < plan.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (OcrEngineCache.GetOrCreateExactEngine(plan[i]) is not OcrEngine engine)
            {
                continue;
            }

            OcrResult result = await engine.RecognizeAsync(bitmap).AsTask(cancellationToken).ConfigureAwait(false);
            RegionRead read = ReadResult(result, plan[i], isPrimary: false, repeat);
            reads.Add(read);
            if (OcrRecognizerSelector.CanStopRetrying(read.Candidate, plan, i + 1))
            {
                break;
            }
        }

        return reads[OcrRecognizerSelector.SelectBestIndex(reads.ConvertAll(static read => read.Candidate))];
    }

    private static RegionRead ReadResult(OcrResult result, string languageTag, bool isPrimary, bool repeat)
    {
        List<string> lines = JoinLines(result);
        string singleLine = JoinCjkAware(lines);
        if (repeat)
        {
            // Windows OCR often skips isolated characters. Only trust three matching text elements.
            string text = string.Concat(singleLine.Where(static c => !char.IsWhiteSpace(c)));
            string glyph = StringInfo.GetNextTextElement(text);
            if (lines.Count != 1 || !OcrRecognizerSelector.HasLetterOrDigit(glyph) || text != glyph + glyph + glyph)
            {
                return new RegionRead([], string.Empty, new OcrCandidate(languageTag, string.Empty, 0, 0, isPrimary));
            }

            return new RegionRead([glyph], glyph, new OcrCandidate(languageTag, glyph, 1, 1, isPrimary));
        }

        int wordCount = 0;
        int singleCharWords = 0;
        foreach (OcrLine line in result.Lines)
        {
            wordCount += line.Words.Count;
            singleCharWords += line.Words.Count(static word => OcrRecognizerSelector.IsSingleCharWord(word.Text));
        }

        var candidate = new OcrCandidate(languageTag, singleLine, wordCount, singleCharWords, isPrimary);
        return new RegionRead(lines, singleLine, candidate);
    }

    private static List<string> JoinLines(OcrResult result)
    {
        var lines = new List<string>(result.Lines.Count);
        foreach (OcrLine line in result.Lines)
        {
            string text = JoinCjkAware(line.Words.Select(static word => word.Text)).Trim();
            if (text.Length > 0)
            {
                lines.Add(text);
            }
        }

        return lines;
    }

    // WinRT OCR inserts spurious spaces between adjacent CJK/kana words; mixed text like "Hello ê¢äE" keeps its space.
    private static string JoinCjkAware(IEnumerable<string> parts)
    {
        var sb = new StringBuilder();
        string? previous = null;
        foreach (string part in parts)
        {
            if (part.Length == 0)
            {
                continue;
            }

            if (previous is not null &&
                !(OcrRecognizerSelector.ContainsCjkLetter(previous) && OcrRecognizerSelector.ContainsCjkLetter(part)))
            {
                sb.Append(' ');
            }

            sb.Append(part);
            previous = part;
        }

        return sb.ToString();
    }

    private static string BuildTerm(string singleLine)
    {
        string trimmed = singleLine.Trim();
        bool isSingleWord = !trimmed.Any(char.IsWhiteSpace);
        string term = isSingleWord
            ? TermTextSanitizer.CleanTerm(trimmed, allowSingleCharacter: true)
            : OcrRecognizerSelector.HasLetterOrDigit(trimmed) ? trimmed : string.Empty;

        if (term.Length <= MaxTermLength)
        {
            return term;
        }

        int cut = char.IsHighSurrogate(term[MaxTermLength - 1]) ? MaxTermLength - 1 : MaxTermLength;
        return term[..cut].TrimEnd();
    }

    private static void WritePaddedUpscaledCropToBmp(Bitmap desktop, Rectangle sourceRect, Stream destination, bool repeat)
    {
        int paddedWidth = sourceRect.Width + (BorderPaddingPx * 2);
        int paddedHeight = sourceRect.Height + (BorderPaddingPx * 2);

        // Large crops already carry enough pixels for OCR, so they skip the upscale to keep memory flat;
        // every selection must also stay within the OCR engine's size limit, so the scale shrinks to fit.
        double baseScale = Math.Max(sourceRect.Width, sourceRect.Height) < UpscaleMaxCropDimensionPx ? UpscaleFactor : 1.0;
        double scale = Math.Min(baseScale, (double)OcrEngine.MaxImageDimension / Math.Max(paddedWidth, paddedHeight));
        int scaledPad = (int)Math.Round(BorderPaddingPx * scale);
        int scaledCropWidth = Math.Max(1, (int)(sourceRect.Width * scale));
        int scaledCropHeight = Math.Max(1, (int)(sourceRect.Height * scale));

        // Cloning the crop first and drawing it with mirrored edge wrapping means bicubic sampling only ever
        // sees pixels inside the user's box; padding uses the crop's corner color for the same reason.
        using Bitmap crop = desktop.Clone(sourceRect, PixelFormat.Format32bppArgb);
        using var wrapAttributes = new ImageAttributes();
        wrapAttributes.SetWrapMode(WrapMode.TileFlipXY);

        int copies = repeat ? 3 : 1;
        int gap = scaledPad / 2;
        using var scaledBitmap = new Bitmap(
            copies * scaledCropWidth + (copies - 1) * gap + 2 * scaledPad,
            scaledCropHeight + (scaledPad * 2),
            PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(scaledBitmap))
        {
            graphics.Clear(crop.GetPixel(0, 0));
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            for (int i = 0; i < copies; i++)
            {
                int x = scaledPad + i * (scaledCropWidth + gap);
                graphics.DrawImage(
                    crop,
                    new Rectangle(x, scaledPad, scaledCropWidth, scaledCropHeight),
                    0,
                    0,
                    crop.Width,
                    crop.Height,
                    GraphicsUnit.Pixel,
                    wrapAttributes);
            }
        }

        scaledBitmap.Save(destination, ImageFormat.Bmp);
    }

    private readonly record struct RegionRead(List<string> Lines, string SingleLine, OcrCandidate Candidate);
}
