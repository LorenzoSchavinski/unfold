using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Text;
using System.Windows.Threading;
using Unfold.Models;

namespace Unfold.Capture;

public sealed class SelectionCapture
{
    private const int UiaTimeoutMs = 200;
    private const int ClipboardWaitMs = 90;
    private const int MaxTermLength = 200;
    private const int MaxUiaParagraphReadChars = 2000;

    private static readonly SemaphoreSlim ClipboardGate = new(1, 1);

    private int _uiaReadsInFlight;

    public async Task<CaptureContext?> CaptureCurrentSelectionAsync(CancellationToken cancellationToken)
    {
        CaptureAttemptResult result = await CaptureSelectionWithFeedbackAsync(cancellationToken)
            .ConfigureAwait(false);
        return result.Context;
    }

    public async Task<CaptureAttemptResult> CaptureSelectionWithFeedbackAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Stopwatch sw = Stopwatch.StartNew();
        string sourceAppTitle = NativeMethods.GetWindowTitle(NativeMethods.GetForegroundWindow());
        NativeMethods.POINT cursor = NativeMethods.GetCurrentCursorPos();
        var anchorPoint = new ScreenPoint(cursor.X, cursor.Y);

        CaptureContext? uiaContext = await TryCaptureViaUiAutomationAsync(
            sourceAppTitle,
            anchorPoint,
            sw,
            cancellationToken).ConfigureAwait(false);
        if (uiaContext is not null)
        {
            return new CaptureAttemptResult(uiaContext, CaptureFailureReason.None, anchorPoint);
        }

        return await TryCaptureViaClipboardAsync(
            sourceAppTitle,
            anchorPoint,
            sw,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<CaptureContext?> TryCaptureViaUiAutomationAsync(
        string sourceAppTitle,
        ScreenPoint anchorPoint,
        Stopwatch sw,
        CancellationToken cancellationToken)
    {
        // A UIA read into a hung provider cannot be aborted, so at most one may be outstanding. The slot is
        // released only when the read really returns; until then the clipboard path answers.
        if (Interlocked.CompareExchange(ref _uiaReadsInFlight, 1, 0) != 0)
        {
            return null;
        }

        Task<(string Term, string Paragraph)?> worker = Task.Run(() =>
        {
            try
            {
                return ReadUiaSelection();
            }
            finally
            {
                Interlocked.Exchange(ref _uiaReadsInFlight, 0);
            }
        });
        Task completed = await Task.WhenAny(worker, Task.Delay(UiaTimeoutMs, cancellationToken)).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (completed != worker)
        {
            return null;
        }

        (string Term, string Paragraph)? selection = await worker.ConfigureAwait(false);
        if (selection is null)
        {
            return null;
        }

        string term = TruncateTerm(selection.Value.Term);
        if (term.Length == 0)
        {
            return null;
        }

        string paragraph = TermTextSanitizer.ExtractParagraphWindow(selection.Value.Paragraph, term);
        if (paragraph.Length == 0)
        {
            paragraph = term;
        }

        sw.Stop();
        return new CaptureContext(
            term,
            paragraph,
            sourceAppTitle,
            anchorPoint,
            CaptureTriggerKind.Selection,
            CaptureSource: "Selection",
            CaptureMs: sw.ElapsedMilliseconds);
    }

    private static (string Term, string Paragraph)? ReadUiaSelection()
    {
        try
        {
            AutomationElement? focused = AutomationElement.FocusedElement;
            if (focused is null ||
                !focused.TryGetCurrentPattern(TextPattern.Pattern, out object? patternObject) ||
                patternObject is not TextPattern textPattern)
            {
                return null;
            }

            TextPatternRange[]? ranges = textPattern.GetSelection();
            if (ranges is null || ranges.Length == 0)
            {
                return null;
            }

            TextPatternRange range = ranges[0];
            string? selectedText = range.GetText(MaxTermLength + 1);
            if (string.IsNullOrWhiteSpace(selectedText))
            {
                return null;
            }

            string paragraphText = selectedText;
            try
            {
                TextPatternRange paragraphRange = range.Clone();
                paragraphRange.ExpandToEnclosingUnit(TextUnit.Paragraph);
                string? expanded = paragraphRange.GetText(MaxUiaParagraphReadChars);
                if (!string.IsNullOrWhiteSpace(expanded))
                {
                    paragraphText = expanded;
                }
            }
            catch
            {
                // Some UIA text providers do not support paragraph expansion; fall back to selected text.
            }

            return (selectedText, paragraphText);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<CaptureAttemptResult> TryCaptureViaClipboardAsync(
        string sourceAppTitle,
        ScreenPoint anchorPoint,
        Stopwatch sw,
        CancellationToken cancellationToken)
    {
        Dispatcher? dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return new CaptureAttemptResult(null, CaptureFailureReason.SelectionCopyFailed, anchorPoint);
        }

        bool gateAcquired = false;
        string sentinel = "__unfold_selection_" + Guid.NewGuid().ToString("N") + "__";
        bool hadPreviousText = false;
        string? previousText = null;
        bool sentinelWritten = false;

        try
        {
            await ClipboardGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateAcquired = true;

            (hadPreviousText, previousText, sentinelWritten) = await dispatcher.InvokeAsync(() =>
            {
                try
                {
                    bool hasText = Clipboard.ContainsText();
                    string? prior = hasText ? Clipboard.GetText() : null;
                    Clipboard.SetText(sentinel);
                    return (hasText, prior, true);
                }
                catch
                {
                    return (false, (string?)null, false);
                }
            }).Task.ConfigureAwait(false);

            if (!sentinelWritten)
            {
                return new CaptureAttemptResult(null, CaptureFailureReason.SelectionCopyFailed, anchorPoint);
            }

            NativeMethods.SendCtrlC();
            await Task.Delay(ClipboardWaitMs, cancellationToken).ConfigureAwait(false);

            (bool readSucceeded, string? captured) = await dispatcher.InvokeAsync(() =>
            {
                try
                {
                    return (true, Clipboard.ContainsText() ? Clipboard.GetText() : (string?)null);
                }
                catch
                {
                    return (false, (string?)null);
                }
            }).Task.ConfigureAwait(false);

            if (!readSucceeded)
            {
                return new CaptureAttemptResult(null, CaptureFailureReason.SelectionCopyFailed, anchorPoint);
            }

            if (string.IsNullOrWhiteSpace(captured) || string.Equals(captured, sentinel, StringComparison.Ordinal))
            {
                return new CaptureAttemptResult(null, CaptureFailureReason.NoSelection, anchorPoint);
            }

            string trimmed = captured.Trim();
            string term = TruncateTerm(trimmed);
            if (term.Length == 0)
            {
                return new CaptureAttemptResult(null, CaptureFailureReason.NoSelection, anchorPoint);
            }

            string paragraph = TermTextSanitizer.ExtractParagraphWindow(trimmed, term);
            if (paragraph.Length == 0)
            {
                paragraph = trimmed;
            }

            sw.Stop();
            var context = new CaptureContext(
                term,
                paragraph,
                sourceAppTitle,
                anchorPoint,
                CaptureTriggerKind.Selection,
                CaptureSource: "Selection",
                CaptureMs: sw.ElapsedMilliseconds);
            return new CaptureAttemptResult(context, CaptureFailureReason.None, anchorPoint);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return new CaptureAttemptResult(null, CaptureFailureReason.SelectionCopyFailed, anchorPoint);
        }
        finally
        {
            try
            {
                if (sentinelWritten)
                {
                    await dispatcher.InvokeAsync(() =>
                    {
                        try
                        {
                            if (hadPreviousText && previousText is not null)
                            {
                                Clipboard.SetText(previousText);
                            }
                            else if (Clipboard.ContainsText() &&
                                     string.Equals(Clipboard.GetText(), sentinel, StringComparison.Ordinal))
                            {
                                Clipboard.Clear();
                            }
                        }
                        catch
                        {
                            // Clipboard may be transiently locked by another process.
                        }
                    }).Task.ConfigureAwait(false);
                }
            }
            finally
            {
                if (gateAcquired)
                {
                    ClipboardGate.Release();
                }
            }
        }
    }

    private static string TruncateTerm(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.Length <= MaxTermLength)
        {
            return trimmed;
        }

        return trimmed[..MaxTermLength].TrimEnd();
    }
}
