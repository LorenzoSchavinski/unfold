using System;
using System.Diagnostics;
using System.Globalization;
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
    private const int LookupTimeoutMs = 120;
    private const int MaxWordChars = 128;
    private const int MaxParagraphChars = 2048;

    public string Name => "UIAutomation";

    public async Task<CaptureContext?> TryCaptureAtPointAsync(
        ScreenPoint physicalPoint,
        string sourceAppTitle,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Stopwatch stopwatch = Stopwatch.StartNew();

        Task<CaptureContext?> captureTask = Task.Run(
            () => CaptureAtPointSync(physicalPoint, sourceAppTitle, Name, stopwatch));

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
        string sourceAppTitle,
        string sourceName,
        Stopwatch stopwatch)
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
            if (string.IsNullOrWhiteSpace(rawTerm))
            {
                return null;
            }

            TextPatternRange contextRange = range.Clone();
            contextRange.ExpandToEnclosingUnit(TextUnit.Paragraph);
            string rawParagraph = contextRange.GetText(MaxParagraphChars) ?? string.Empty;

            if (string.IsNullOrWhiteSpace(rawParagraph))
            {
                contextRange = range.Clone();
                contextRange.ExpandToEnclosingUnit(TextUnit.Line);
                rawParagraph = contextRange.GetText(MaxParagraphChars) ?? string.Empty;
            }

            int wordOffset = TryGetWordOffsetInContext(contextRange, wordRange);
            string expandedTerm = ExpandCompoundToken(rawParagraph, wordOffset, rawTerm);
            string term = TermTextSanitizer.CleanTerm(expandedTerm);
            if (string.IsNullOrEmpty(term))
            {
                return null;
            }

            string paragraph = TermTextSanitizer.ExtractParagraphWindow(rawParagraph, term);
            return new CaptureContext(
                term,
                paragraph,
                sourceAppTitle,
                physicalPoint,
                CaptureTriggerKind.Hover,
                CaptureSource: sourceName,
                CaptureMs: stopwatch.ElapsedMilliseconds);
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

    private static int TryGetWordOffsetInContext(TextPatternRange contextRange, TextPatternRange wordRange)
    {
        try
        {
            TextPatternRange prefixRange = contextRange.Clone();
            prefixRange.MoveEndpointByRange(
                TextPatternRangeEndpoint.End,
                wordRange,
                TextPatternRangeEndpoint.Start);
            string prefix = prefixRange.GetText(MaxParagraphChars) ?? string.Empty;
            return prefix.Length;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    private static string ExpandCompoundToken(string rawParagraph, int approxWordStart, string rawTerm)
    {
        if (string.IsNullOrEmpty(rawParagraph))
        {
            return rawTerm;
        }

        ReadOnlySpan<char> trimmed = rawTerm.AsSpan().Trim();
        if (trimmed.IsEmpty)
        {
            return rawTerm;
        }

        int leadingWhitespace = 0;
        while (leadingWhitespace < rawTerm.Length && char.IsWhiteSpace(rawTerm[leadingWhitespace]))
        {
            leadingWhitespace++;
        }

        int matchStart = FindWordStartInParagraph(rawParagraph, approxWordStart, leadingWhitespace, trimmed);
        if (matchStart < 0)
        {
            return rawTerm;
        }

        int start = matchStart;
        int end = matchStart + trimmed.Length;

        while (start > 0)
        {
            char prev = rawParagraph[start - 1];
            if (IsWordChar(prev))
            {
                start--;
                continue;
            }

            if ((prev == '-' || prev == '_') && start >= 2 && IsWordChar(rawParagraph[start - 2]))
            {
                start--;
                continue;
            }

            break;
        }

        while (end < rawParagraph.Length)
        {
            char next = rawParagraph[end];
            if (IsWordChar(next))
            {
                end++;
                continue;
            }

            if ((next == '-' || next == '_') && end + 1 < rawParagraph.Length && IsWordChar(rawParagraph[end + 1]))
            {
                end++;
                continue;
            }

            break;
        }

        int length = end - start;
        return length > 0 && length <= MaxWordChars
            ? rawParagraph[start..end]
            : rawTerm;
    }

    private static bool IsWordChar(char c)
        => char.IsLetterOrDigit(c) ||
           char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark
               or UnicodeCategory.SpacingCombiningMark
               or UnicodeCategory.EnclosingMark;

    private static int FindWordStartInParagraph(
        string rawParagraph,
        int approxWordStart,
        int leadingWhitespace,
        ReadOnlySpan<char> trimmedTerm)
    {
        if (approxWordStart >= 0)
        {
            int exactIndex = approxWordStart + leadingWhitespace;
            if (exactIndex >= 0 &&
                exactIndex + trimmedTerm.Length <= rawParagraph.Length &&
                rawParagraph.AsSpan(exactIndex, trimmedTerm.Length).Equals(trimmedTerm, StringComparison.Ordinal))
            {
                return exactIndex;
            }

            int windowStart = Math.Max(0, exactIndex - 8);
            int windowEnd = Math.Min(rawParagraph.Length, exactIndex + trimmedTerm.Length + 8);
            if (windowEnd > windowStart)
            {
                int relative = rawParagraph.AsSpan(windowStart, windowEnd - windowStart)
                    .IndexOf(trimmedTerm, StringComparison.Ordinal);
                if (relative >= 0)
                {
                    return windowStart + relative;
                }
            }
        }

        return rawParagraph.AsSpan().IndexOf(trimmedTerm, StringComparison.Ordinal);
    }
}
