using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;
using Unfold.Storage;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace Unfold.Capture;

public sealed class WinRtOcrCapture : ITextCaptureSource
{
    private const int CropWidth = 560;
    private const int CropHeight = 220;
    private const int UpscaleFactor = 2;
    private const double ExactHitTolerancePx = 2.0;
    private const double MaxHorizontalDistancePx = 16.0;
    private const double MaxVerticalDistancePx = 14.0;
    private const double MaxStitchGapPx = 6.0;
    private const string AutoLanguageKey = "Auto";

    private static readonly ConcurrentDictionary<string, OcrEngine> EngineCache = new(StringComparer.OrdinalIgnoreCase);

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

    public static void ClearEngineCache() => EngineCache.Clear();

    public static IReadOnlyList<(string Tag, string DisplayName)> GetInstalledLanguages()
    {
        try
        {
            IReadOnlyList<Language> languages = OcrEngine.AvailableRecognizerLanguages;
            if (languages.Count == 0)
            {
                return Array.Empty<(string Tag, string DisplayName)>();
            }

            var result = new (string Tag, string DisplayName)[languages.Count];
            for (int i = 0; i < languages.Count; i++)
            {
                Language language = languages[i];
                result[i] = (language.LanguageTag, language.DisplayName);
            }

            return result;
        }
        catch (Exception)
        {
            return Array.Empty<(string Tag, string DisplayName)>();
        }
    }

    public async Task<CaptureContext?> TryCaptureAtPointAsync(
        ScreenPoint physicalPoint,
        string sourceAppTitle,
        CancellationToken cancellationToken)
    {
        (CaptureContext? context, _) = await TryCaptureAtPointWithReasonAsync(
            physicalPoint,
            sourceAppTitle,
            cancellationToken).ConfigureAwait(false);
        return context;
    }

    internal async Task<(CaptureContext? Context, CaptureFailureReason Reason)> TryCaptureAtPointWithReasonAsync(
        ScreenPoint physicalPoint,
        string sourceAppTitle,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Stopwatch stopwatch = Stopwatch.StartNew();

        try
        {
            string languageSetting = _settingsStore?.Current.ReadingLanguage ?? AutoLanguageKey;
            OcrEngine? engine = GetOrCreateEngine(languageSetting);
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

            int cropWidth = Math.Min(CropWidth, boundsWidth);
            int cropHeight = Math.Min(CropHeight, boundsHeight);

            int cropLeft = Math.Clamp(
                physicalPoint.PhysicalX - (cropWidth / 2),
                bounds.Left,
                bounds.Right - cropWidth);
            int cropTop = Math.Clamp(
                physicalPoint.PhysicalY - (cropHeight / 2),
                bounds.Top,
                bounds.Bottom - cropHeight);

            double scaledX = (physicalPoint.PhysicalX - cropLeft) * (double)UpscaleFactor;
            double scaledY = (physicalPoint.PhysicalY - cropTop) * (double)UpscaleFactor;

            using var memoryStream = new MemoryStream();
            CaptureUpscaledScreenCropToBmp(cropLeft, cropTop, cropWidth, cropHeight, memoryStream);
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

            OcrResult result = await engine
                .RecognizeAsync(softwareBitmap)
                .AsTask(cancellationToken)
                .ConfigureAwait(false);

            (OcrLine Line, int WordIndex)? hit = FindWordAtPoint(result, scaledX, scaledY);
            if (hit is null)
            {
                return (null, CaptureFailureReason.NoTextAtCursor);
            }

            string stitched = StitchCompoundWord(hit.Value.Line, hit.Value.WordIndex);
            string term = TermTextSanitizer.CleanTerm(stitched);
            if (string.IsNullOrEmpty(term))
            {
                return (null, CaptureFailureReason.NoTextAtCursor);
            }

            string rawParagraph = string.Join("\n", result.Lines.Select(static line => line.Text));
            string paragraph = TermTextSanitizer.ExtractParagraphWindow(rawParagraph, term);

            var context = new CaptureContext(
                term,
                paragraph,
                sourceAppTitle,
                physicalPoint,
                CaptureTriggerKind.Hover,
                CaptureSource: Name,
                CaptureMs: stopwatch.ElapsedMilliseconds);
            return (context, CaptureFailureReason.None);
        }
        catch (Win32Exception)
        {
            return (null, CaptureFailureReason.CaptureBlocked);
        }
        catch (COMException)
        {
            return (null, CaptureFailureReason.CaptureBlocked);
        }
    }

    private static OcrEngine? GetOrCreateEngine(string? languageTag)
    {
        string key = string.IsNullOrWhiteSpace(languageTag)
            ? AutoLanguageKey
            : languageTag.Trim();

        if (EngineCache.TryGetValue(key, out OcrEngine? cached))
        {
            return cached;
        }

        OcrEngine? engine = CreateEngineForTag(key);
        if (engine is not null)
        {
            EngineCache[key] = engine;
        }

        return engine;
    }

    private static OcrEngine? CreateEngineForTag(string tag)
    {
        if (string.Equals(tag, AutoLanguageKey, StringComparison.OrdinalIgnoreCase))
        {
            return OcrEngine.TryCreateFromUserProfileLanguages();
        }

        try
        {
            var language = new Language(tag);
            OcrEngine? engine = OcrEngine.TryCreateFromLanguage(language);
            if (engine is not null)
            {
                return engine;
            }
        }
        catch (ArgumentException)
        {
        }
        catch (COMException)
        {
        }

        return OcrEngine.TryCreateFromUserProfileLanguages();
    }

    private static void CaptureUpscaledScreenCropToBmp(
        int left,
        int top,
        int width,
        int height,
        Stream destination)
    {
        using var rawBitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (Graphics rawGraphics = Graphics.FromImage(rawBitmap))
        {
            rawGraphics.CopyFromScreen(
                left,
                top,
                0,
                0,
                new Size(width, height),
                CopyPixelOperation.SourceCopy);
        }

        int scaledWidth = width * UpscaleFactor;
        int scaledHeight = height * UpscaleFactor;

        using var scaledBitmap = new Bitmap(scaledWidth, scaledHeight, PixelFormat.Format32bppArgb);
        using (Graphics scaledGraphics = Graphics.FromImage(scaledBitmap))
        {
            scaledGraphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            scaledGraphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            scaledGraphics.DrawImage(
                rawBitmap,
                new Rectangle(0, 0, scaledWidth, scaledHeight),
                new Rectangle(0, 0, width, height),
                GraphicsUnit.Pixel);
        }

        scaledBitmap.Save(destination, ImageFormat.Bmp);
    }

    private static (OcrLine Line, int WordIndex)? FindWordAtPoint(
        OcrResult result,
        double scaledX,
        double scaledY)
    {
        (OcrLine Line, int WordIndex)? exactMatch = null;
        double exactDistanceSq = double.MaxValue;

        (OcrLine Line, int WordIndex)? nearMatch = null;
        double nearDistanceSq = double.MaxValue;

        foreach (OcrLine line in result.Lines)
        {
            IReadOnlyList<OcrWord> words = line.Words;
            for (int i = 0; i < words.Count; i++)
            {
                var rect = words[i].BoundingRect;

                double dx = scaledX < rect.Left
                    ? rect.Left - scaledX
                    : (scaledX > rect.Right ? scaledX - rect.Right : 0.0);
                double dy = scaledY < rect.Top
                    ? rect.Top - scaledY
                    : (scaledY > rect.Bottom ? scaledY - rect.Bottom : 0.0);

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

                if (dx <= MaxHorizontalDistancePx && dy <= MaxVerticalDistancePx)
                {
                    if (distanceSq < nearDistanceSq)
                    {
                        nearDistanceSq = distanceSq;
                        nearMatch = (line, i);
                    }
                }
            }
        }

        return exactMatch ?? nearMatch;
    }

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
}
