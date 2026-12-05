using System;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace Unfold.Capture;

public sealed class WinRtOcrCapture : ITextCaptureSource
{
    private const int CropWidth = 560;
    private const int CropHeight = 220;
    private const double MaxVerticalDistance = 12.0;
    private const double MaxHorizontalDistance = 18.0;

    private static readonly Lazy<OcrEngine?> Engine = new(
        static () => OcrEngine.TryCreateFromUserProfileLanguages(),
        LazyThreadSafetyMode.ExecutionAndPublication);

    public string Name => "WinRtOcr";

    public async Task<CaptureContext?> TryCaptureAtPointAsync(
        ScreenPoint physicalPoint,
        string sourceAppTitle,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            OcrEngine? engine = Engine.Value;
            if (engine is null)
            {
                return null;
            }

            NativeMethods.RECT bounds = NativeMethods.GetVirtualScreenBounds();
            int boundsWidth = bounds.Right - bounds.Left;
            int boundsHeight = bounds.Bottom - bounds.Top;
            if (boundsWidth <= 0 || boundsHeight <= 0)
            {
                return null;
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

            double localX = physicalPoint.PhysicalX - cropLeft;
            double localY = physicalPoint.PhysicalY - cropTop;

            using var memoryStream = new MemoryStream();
            CaptureScreenCropToBmp(cropLeft, cropTop, cropWidth, cropHeight, memoryStream);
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

            OcrWord? hitWord = FindWordAtPoint(result, localX, localY);
            if (hitWord is null)
            {
                return null;
            }

            string term = TermTextSanitizer.CleanTerm(hitWord.Text);
            if (string.IsNullOrEmpty(term))
            {
                return null;
            }

            string rawParagraph = string.Join("\n", result.Lines.Select(static line => line.Text));
            string paragraph = TermTextSanitizer.ExtractParagraphWindow(rawParagraph, term);

            return new CaptureContext(
                term,
                paragraph,
                sourceAppTitle,
                physicalPoint,
                CaptureTriggerKind.Hover);
        }
        catch (Win32Exception)
        {
            return null;
        }
        catch (COMException)
        {
            return null;
        }
    }

    private static void CaptureScreenCropToBmp(
        int left,
        int top,
        int width,
        int height,
        Stream destination)
    {
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(
                left,
                top,
                0,
                0,
                new Size(width, height),
                CopyPixelOperation.SourceCopy);
        }

        bitmap.Save(destination, ImageFormat.Bmp);
    }

    private static OcrWord? FindWordAtPoint(OcrResult result, double localX, double localY)
    {
        OcrWord? bestWord = null;
        double bestDistanceSq = double.MaxValue;

        foreach (OcrLine line in result.Lines)
        {
            foreach (OcrWord word in line.Words)
            {
                var rect = word.BoundingRect;

                double dx = localX < rect.Left
                    ? rect.Left - localX
                    : (localX > rect.Right ? localX - rect.Right : 0.0);
                double dy = localY < rect.Top
                    ? rect.Top - localY
                    : (localY > rect.Bottom ? localY - rect.Bottom : 0.0);

                if (dx == 0.0 && dy == 0.0)
                {
                    return word;
                }

                if (dx <= MaxHorizontalDistance && dy <= MaxVerticalDistance)
                {
                    double distanceSq = (dx * dx) + (dy * dy);
                    if (distanceSq < bestDistanceSq)
                    {
                        bestDistanceSq = distanceSq;
                        bestWord = word;
                    }
                }
            }
        }

        return bestWord;
    }
}
