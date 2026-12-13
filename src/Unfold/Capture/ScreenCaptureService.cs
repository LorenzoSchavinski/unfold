using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;
using Unfold.Storage;

namespace Unfold.Capture;

public sealed class ScreenCaptureService : IDisposable
{
    private readonly IReadOnlyList<ITextCaptureSource> _hoverSources;
    private readonly SelectionCapture _selectionCapture;
    private bool _disposed;

    public ScreenCaptureService(IReadOnlyList<ITextCaptureSource> hoverSources, SelectionCapture selectionCapture)
    {
        ArgumentNullException.ThrowIfNull(hoverSources);
        ArgumentNullException.ThrowIfNull(selectionCapture);

        _hoverSources = hoverSources;
        _selectionCapture = selectionCapture;
    }

    public static ScreenCaptureService CreateDefault(SettingsStore settingsStore)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);

        ITextCaptureSource[] sources =
        [
            new UiAutomationCapture(),
            new WinRtOcrCapture(settingsStore)
        ];

        return new ScreenCaptureService(sources, new SelectionCapture());
    }

    public async Task<CaptureContext?> CaptureHoverAsync(
        ScreenPoint physicalPoint,
        CancellationToken cancellationToken,
        CaptureOptions options = default)
    {
        CaptureAttemptResult result = await CaptureHoverWithFeedbackAsync(physicalPoint, cancellationToken, options)
            .ConfigureAwait(false);
        return result.Context;
    }

    public async Task<CaptureAttemptResult> CaptureHoverWithFeedbackAsync(
        ScreenPoint physicalPoint,
        CancellationToken cancellationToken,
        CaptureOptions options = default)
    {
        ArgumentNullException.ThrowIfNull(physicalPoint);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        Stopwatch stopwatch = Stopwatch.StartNew();

        string sourceAppTitle = NativeMethods.GetWindowTitleAtPoint(
            physicalPoint.PhysicalX,
            physicalPoint.PhysicalY);

        bool hadUnexpectedException = false;
        CaptureFailureReason? ocrReason = null;

        for (int i = 0; i < _hoverSources.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            ITextCaptureSource source = _hoverSources[i];
            if (source is ICaptureBusyAware { IsBusy: true })
            {
                // A wedged provider still holds its only slot; go straight to the next source instead of waiting out a timeout.
                continue;
            }

            CaptureContext? context;
            try
            {
                if (source is WinRtOcrCapture ocrSource)
                {
                    (context, CaptureFailureReason reason) = await ocrSource
                        .TryCaptureAtPointWithReasonAsync(physicalPoint, sourceAppTitle, cancellationToken, options)
                        .ConfigureAwait(false);
                    ocrReason = reason;
                }
                else
                {
                    context = await source
                        .TryCaptureAtPointAsync(physicalPoint, sourceAppTitle, cancellationToken, options)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                hadUnexpectedException = true;
                continue;
            }

            if (context is not null && !string.IsNullOrWhiteSpace(context.Term))
            {
                return new CaptureAttemptResult(
                    context with { CaptureMs = stopwatch.ElapsedMilliseconds },
                    CaptureFailureReason.None,
                    physicalPoint);
            }
        }

        CaptureFailureReason finalReason = ocrReason switch
        {
            CaptureFailureReason.OcrUnavailable => CaptureFailureReason.OcrUnavailable,
            CaptureFailureReason.NoTextAtCursor => CaptureFailureReason.NoTextAtCursor,
            CaptureFailureReason.CaptureBlocked => CaptureFailureReason.CaptureBlocked,
            _ => hadUnexpectedException ? CaptureFailureReason.CaptureBlocked : CaptureFailureReason.NoTextAtCursor
        };

        return new CaptureAttemptResult(null, finalReason, physicalPoint);
    }

    public async Task<CaptureContext?> CaptureSelectionAsync(CancellationToken cancellationToken)
    {
        CaptureAttemptResult result = await CaptureSelectionWithFeedbackAsync(cancellationToken)
            .ConfigureAwait(false);
        return result.Context;
    }

    public Task<CaptureAttemptResult> CaptureSelectionWithFeedbackAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _selectionCapture.CaptureSelectionWithFeedbackAsync(cancellationToken);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        for (int i = 0; i < _hoverSources.Count; i++)
        {
            if (_hoverSources[i] is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }
}
