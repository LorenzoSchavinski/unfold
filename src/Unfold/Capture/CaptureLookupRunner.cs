using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Unfold.Models;

namespace Unfold.Capture;

/// <summary>
/// Runs one capture lookup at a time: a new capture cancels the previous one, the capture work runs
/// on the thread pool, and the result is delivered on the UI dispatcher.
/// </summary>
internal sealed class CaptureLookupRunner : IDisposable
{
    private readonly ScreenCaptureService _captureService;
    private readonly CancellationToken _shutdownToken;
    private readonly Func<bool> _isExiting;
    private readonly Dispatcher _dispatcher;
    private readonly Action<string, Exception> _logError;
    private readonly Action<CaptureAttemptResult, bool, UnfoldMode> _onCaptureCompleted;

    private CancellationTokenSource? _captureCts;

    // Takes the Dispatcher rather than a fire-and-forget UI callback because the completion is awaited:
    // the capture's token source must stay current until the UI handler has run, so a newer capture can
    // still cancel a stale result, and handler exceptions are logged as capture failures.
    public CaptureLookupRunner(
        ScreenCaptureService captureService,
        CancellationToken shutdownToken,
        Func<bool> isExiting,
        Dispatcher dispatcher,
        Action<string, Exception> logError,
        Action<CaptureAttemptResult, bool, UnfoldMode> onCaptureCompleted)
    {
        _captureService = captureService;
        _shutdownToken = shutdownToken;
        _isExiting = isExiting;
        _dispatcher = dispatcher;
        _logError = logError;
        _onCaptureCompleted = onCaptureCompleted;
    }

    // The mode is fixed at trigger time so a mode switch mid-capture cannot reroute the result.
    public void Start(
        Func<ScreenCaptureService, CancellationToken, Task<CaptureAttemptResult>> captureFunc,
        bool isHover,
        UnfoldMode mode = UnfoldMode.Explain)
    {
        if (_isExiting()) return;
        _ = RunAsync(ct => captureFunc(_captureService, ct), isHover, mode);
    }

    public void CancelCurrent() => CancelSafely(Interlocked.Exchange(ref _captureCts, null));

    public void Dispose() => CancelCurrent();

    private async Task RunAsync(Func<CancellationToken, Task<CaptureAttemptResult>> captureFunc, bool isHover, UnfoldMode mode)
    {
        if (_isExiting() || _shutdownToken.IsCancellationRequested) return;

        CancellationTokenSource captureCts;
        try
        {
            captureCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownToken);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        CancelSafely(Interlocked.Exchange(ref _captureCts, captureCts));

        CancellationToken ct = captureCts.Token;
        try
        {
            CaptureAttemptResult result = await Task.Run(() => captureFunc(ct), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || _isExiting() || _dispatcher.HasShutdownStarted) return;

            await _dispatcher.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || _isExiting()) return;
                _onCaptureCompleted(result, isHover, mode);
            });
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _logError("Capture lookup failed", ex);
        }
        finally
        {
            Interlocked.CompareExchange(ref _captureCts, null, captureCts);
            captureCts.Dispose();
        }
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}
