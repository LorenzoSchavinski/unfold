using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using Unfold.Models;

namespace Unfold.Capture;

public sealed class UiAutomationCapture : ITextCaptureSource
{
    private const int LookupTimeoutMs = 250;
    private const int MaxWordChars = 128;
    private const int MaxParagraphChars = 2048;

    public string Name => "UIAutomation";

    public async Task<CaptureContext?> TryCaptureAtPointAsync(
        ScreenPoint physicalPoint,
        string sourceAppTitle,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Task<CaptureContext?> captureTask = Task.Run(
            () => CaptureAtPointSync(physicalPoint, sourceAppTitle));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(LookupTimeoutMs);

        try
        {
            return await captureTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Target window hung during UIA lookup; bail out instead of blocking hover capture.
            return null;
        }
    }

    private static CaptureContext? CaptureAtPointSync(
        ScreenPoint physicalPoint,
        string sourceAppTitle)
    {
        try
        {
            var point = new Point(physicalPoint.PhysicalX, physicalPoint.PhysicalY);
            AutomationElement? element = AutomationElement.FromPoint(point);
            if (element is null)
            {
                return null;
            }

            if (!element.TryGetCurrentPattern(TextPattern.Pattern, out object? patternObj) ||
                patternObj is not TextPattern textPattern)
            {
                return null;
            }

            TextPatternRange? range = textPattern.RangeFromPoint(point);
            if (range is null)
            {
                return null;
            }

            TextPatternRange wordRange = range.Clone();
            wordRange.ExpandToEnclosingUnit(TextUnit.Word);
            string rawTerm = wordRange.GetText(MaxWordChars) ?? string.Empty;
            string term = TermTextSanitizer.CleanTerm(rawTerm);
            if (string.IsNullOrEmpty(term))
            {
                return null;
            }

            TextPatternRange paragraphRange = range.Clone();
            paragraphRange.ExpandToEnclosingUnit(TextUnit.Paragraph);
            string rawParagraph = paragraphRange.GetText(MaxParagraphChars) ?? string.Empty;

            if (string.IsNullOrWhiteSpace(rawParagraph))
            {
                TextPatternRange lineRange = range.Clone();
                lineRange.ExpandToEnclosingUnit(TextUnit.Line);
                rawParagraph = lineRange.GetText(MaxParagraphChars) ?? string.Empty;
            }

            string paragraph = TermTextSanitizer.ExtractParagraphWindow(rawParagraph, term);
            return new CaptureContext(
                term,
                paragraph,
                sourceAppTitle,
                physicalPoint,
                CaptureTriggerKind.Hover);
        }
        catch (COMException)
        {
            return null;
        }
        catch (ElementNotAvailableException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (TimeoutException)
        {
            return null;
        }
    }
}
