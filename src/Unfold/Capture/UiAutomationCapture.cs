using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using Unfold.Models;

namespace Unfold.Capture;

public sealed class UiAutomationCapture : ITextCaptureSource, ICaptureBusyAware
{
    // Chromium/Electron TextPattern calls, plus the cursor span moves, routinely exceed shorter budgets; one budget
    // for every mode keeps a page that answers one mode from going silent in another.
    private const int LookupTimeoutMs = 250;
    private const int MaxCursorlessCjkTermChars = 8;
    private const int MaxWordChars = 128;
    private const int MaxParagraphChars = 2048;
    private const int CursorSpanCharsBefore = 16;
    private const int CursorSpanCharsAfter = 24;
    private const int MaxCursorSpanChars = 64;

    private readonly Func<ScreenPoint, string, string, CaptureOptions, CancellationToken, CaptureContext?> _captureWorker;
    private readonly int _lookupTimeoutMs;
    private int _inFlightWorkers;

    public UiAutomationCapture()
        : this(captureWorker: null)
    {
    }

    // The worker seam lets a hanging or throwing provider be substituted without a live UIA tree.
    public UiAutomationCapture(
        Func<ScreenPoint, string, string, CaptureOptions, CancellationToken, CaptureContext?>? captureWorker,
        int lookupTimeoutMs = LookupTimeoutMs)
    {
        // Validated here because a CancelAfter failure after the slot is claimed would leave the slot held forever.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lookupTimeoutMs);

        _captureWorker = captureWorker ?? CaptureAtPointSync;
        _lookupTimeoutMs = lookupTimeoutMs;
    }

    public string Name => "UIAutomation";

    public bool IsBusy => Volatile.Read(ref _inFlightWorkers) > 0;

    public async Task<CaptureContext?> TryCaptureAtPointAsync(
        ScreenPoint physicalPoint,
        string sourceAppTitle,
        CancellationToken cancellationToken,
        CaptureOptions options = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // A UIA call into a hung provider cannot be aborted, so at most one may be outstanding. The slot is
        // released only when the worker really exits; until then this source yields nothing and OCR answers.
        if (Interlocked.CompareExchange(ref _inFlightWorkers, 1, 0) != 0)
        {
            return null;
        }

        // The worker owns timeoutCts and disposes it on exit, because a timed-out worker may still read its token.
        var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_lookupTimeoutMs);
        CancellationToken workerToken = timeoutCts.Token;

        Task<CaptureContext?> captureTask = Task.Run(() =>
        {
            try
            {
                return _captureWorker(physicalPoint, sourceAppTitle, Name, options, workerToken);
            }
            finally
            {
                timeoutCts.Dispose();
                Interlocked.Exchange(ref _inFlightWorkers, 0);
            }
        });

        try
        {
            return await captureTask.WaitAsync(workerToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Nobody awaits the detached worker anymore; observe a late fault so it never surfaces as unobserved.
            _ = captureTask.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            cancellationToken.ThrowIfCancellationRequested();

            // Target window hung during UIA lookup; bail out so OCR can answer.
            return null;
        }
    }

    // Cancellation is checked between COM calls so a worker that has not blocked yet stops without further calls.
    private static CaptureContext? CaptureAtPointSync(
        ScreenPoint physicalPoint,
        string sourceAppTitle,
        string sourceName,
        CaptureOptions options,
        CancellationToken cancellationToken)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        try
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            var point = new Point(physicalPoint.PhysicalX, physicalPoint.PhysicalY);
            AutomationElement? element = AutomationElement.FromPoint(point);
            if (element is null || cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            if (!element.TryGetCurrentPattern(TextPattern.Pattern, out object? patternObj) ||
                patternObj is not TextPattern textPattern ||
                cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            TextPatternRange? range = textPattern.RangeFromPoint(point);
            if (range is null || cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            CursorTextSpan? cursorSpan = options.CaptureCursorSpan ? TryGetCursorSpan(range) : null;
            if (cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            TextPatternRange? wordRange = TryExpandToWord(range);
            string rawTerm = wordRange?.GetText(MaxWordChars) ?? string.Empty;
            bool blankWord = string.IsNullOrWhiteSpace(rawTerm);
            // The rescue reads the character under the range, never cursorSpan: ExtractLineSpan steps back across
            // whitespace and punctuation, so blank space after "word" would rescue "d".
            CursorTextSpan? rescueSpan = blankWord ? TryGetCharacterSpan(range) : null;
            if (blankWord && rescueSpan is null)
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

            int wordOffset = wordRange is null ? -1 : TryGetWordOffsetInContext(contextRange, wordRange);
            string expandedTerm = ExpandCompoundToken(rawParagraph, wordOffset, rawTerm);
            string term = TermTextSanitizer.CleanTerm(expandedTerm, options.AllowSingleCharacter);
            if (string.IsNullOrEmpty(term) && !cancellationToken.IsCancellationRequested)
            {
                // Word expansion can miss lone glyphs or glyphs next to punctuation; the hovered grapheme still names the term.
                rescueSpan ??= TryGetCharacterSpan(range);
                string grapheme = rescueSpan is null ? string.Empty : GetGraphemeAtCursor(rescueSpan);
                if (options.AllowSingleCharacter || TermTextSanitizer.IsMeaningfulSingleGrapheme(grapheme))
                {
                    term = TermTextSanitizer.CleanTerm(grapheme, allowSingleCharacter: true);
                }
            }

            if (string.IsNullOrEmpty(term))
            {
                return null;
            }

            if (options.CaptureCursorSpan && cursorSpan is null &&
                term.Length > MaxCursorlessCjkTermChars && WinRtOcrCapture.ContainsCjkLetter(term))
            {
                // CJK word units often span a whole clause; without a cursor span the lookup would always anchor on
                // its first glyph, so defer to OCR, which places the cursor inside the hit word.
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
                CaptureMs: stopwatch.ElapsedMilliseconds,
                CursorSpan: cursorSpan);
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

    private static TextPatternRange? TryExpandToWord(TextPatternRange range)
    {
        try
        {
            TextPatternRange wordRange = range.Clone();
            wordRange.ExpandToEnclosingUnit(TextUnit.Word);
            return wordRange;
        }
        catch (Exception)
        {
            // Some providers reject word units on CJK text; the caller can still rescue the hovered rune.
            return null;
        }
    }

    private static CursorTextSpan? TryGetCursorSpan(TextPatternRange range)
    {
        try
        {
            TextPatternRange window = range.Clone();
            window.MoveEndpointByUnit(TextPatternRangeEndpoint.Start, TextUnit.Character, -CursorSpanCharsBefore);

            TextPatternRange prefixRange = window.Clone();
            prefixRange.MoveEndpointByRange(TextPatternRangeEndpoint.End, range, TextPatternRangeEndpoint.Start);
            int rawOffset = (prefixRange.GetText(MaxCursorSpanChars) ?? string.Empty).Length;

            window.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, CursorSpanCharsAfter);
            string windowText = window.GetText(MaxCursorSpanChars) ?? string.Empty;
            CursorTextSpan? span = ExtractLineSpan(windowText, rawOffset);
            if (span is not null)
            {
                return span;
            }
        }
        catch (Exception)
        {
            // Some providers reject character moves; fall through to the single-character range below.
        }

        return TryGetCharacterSpan(range);
    }

    private static CursorTextSpan? TryGetCharacterSpan(TextPatternRange range)
    {
        try
        {
            TextPatternRange charRange = range.Clone();
            charRange.ExpandToEnclosingUnit(TextUnit.Character);
            // Two UTF-16 units so a surrogate-pair glyph stays whole.
            string ch = charRange.GetText(2) ?? string.Empty;
            return ch.Length == 0 ? null : new CursorTextSpan(ch, 0);
        }
        catch (Exception)
        {
            // The span is optional; capture proceeds without it.
            return null;
        }
    }

    private static CursorTextSpan? ExtractLineSpan(string windowText, int rawOffset)
    {
        if (windowText.Length == 0)
        {
            return null;
        }

        int offset = Math.Clamp(rawOffset, 0, windowText.Length - 1);
        int lineStart = windowText.AsSpan(0, offset).LastIndexOfAny('\r', '\n') + 1;
        int lineBreakAfter = windowText.AsSpan(offset).IndexOfAny('\r', '\n');
        int lineEnd = lineBreakAfter < 0 ? windowText.Length : offset + lineBreakAfter;

        string lineText = windowText[lineStart..lineEnd];
        if (lineText.Length == 0)
        {
            return null;
        }

        int cursorOffset = Math.Clamp(offset - lineStart, 0, lineText.Length - 1);
        if (cursorOffset > 0 && char.IsLowSurrogate(lineText[cursorOffset]) && char.IsHighSurrogate(lineText[cursorOffset - 1]))
        {
            cursorOffset--;
        }

        // RangeFromPoint on the right half of a glyph puts the caret after it, often on punctuation or a space;
        // the glyph actually under the pointer is the previous rune.
        if (cursorOffset > 0 && !IsLetterOrDigitAt(lineText, cursorOffset))
        {
            int previous = cursorOffset - 1;
            if (previous > 0 && char.IsLowSurrogate(lineText[previous]) && char.IsHighSurrogate(lineText[previous - 1]))
            {
                previous--;
            }

            if (IsLetterOrDigitAt(lineText, previous))
            {
                cursorOffset = previous;
            }
        }

        return new CursorTextSpan(lineText, cursorOffset);
    }

    private static bool IsLetterOrDigitAt(string text, int index)
        => Rune.TryGetRuneAt(text, index, out Rune rune) && Rune.IsLetterOrDigit(rune);

    private static string GetGraphemeAtCursor(CursorTextSpan span)
    {
        TextElementEnumerator elements = StringInfo.GetTextElementEnumerator(span.LineText);
        while (elements.MoveNext())
        {
            string element = elements.GetTextElement();
            if (span.CursorOffset < elements.ElementIndex + element.Length)
            {
                return element;
            }
        }

        return string.Empty;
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

        // Expansion keeps the scripts at the word's edges, so the 愛 beside love in 愛love never joins it.
        ScriptTokenHelper.TokenScript leadScript = ScriptTokenHelper.GetScriptAt(rawParagraph, start);
        ScriptTokenHelper.TokenScript tailScript = ScriptTokenHelper.GetScriptAt(rawParagraph, end - 1);

        while (ScriptTokenHelper.TryExtendBackward(rawParagraph, start, leadScript, out int previous) ||
               (start > 0 && rawParagraph[start - 1] is '-' or '_' &&
                ScriptTokenHelper.TryExtendBackward(rawParagraph, start - 1, leadScript, out previous)))
        {
            start = previous;
        }

        while (ScriptTokenHelper.TryExtendForward(rawParagraph, end, tailScript, out int next) ||
               (end < rawParagraph.Length && rawParagraph[end] is '-' or '_' &&
                ScriptTokenHelper.TryExtendForward(rawParagraph, end + 1, tailScript, out next)))
        {
            end = next;
        }

        int length = end - start;
        return length > 0 && length <= MaxWordChars
            ? rawParagraph[start..end]
            : rawTerm;
    }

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
