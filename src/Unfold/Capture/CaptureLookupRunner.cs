using System;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Unfold.Models;

namespace Unfold.Capture;

/// <summary>
/// Runs capture lookups through a single worker: at most one capture executes and one newest request waits.
/// A new request cancels the running one and replaces the waiting one, so stale captures never pile up and
/// only the latest result reaches the UI dispatcher.
/// </summary>
internal sealed class CaptureLookupRunner : IDisposable
{
    private readonly ScreenCaptureService _captureService;
    private readonly RegionOcrCapture _regionOcrCapture;
    private readonly CancellationToken _shutdownToken;
    private readonly Func<bool> _isExiting;
    private readonly Dispatcher _dispatcher;
    private readonly Action<string, Exception> _logError;
    private readonly Action<CaptureAttemptResult, bool, UnfoldMode> _onCaptureCompleted;

    private readonly object _gate = new();
    private long _generation;
    private CancellationTokenSource? _activeCts;
    private PendingCapture? _pending;
    private bool _workerRunning;

    // Takes the Dispatcher rather than a fire-and-forget UI callback because the completion is awaited:
    // the capture's token source must stay current until the UI handler has run, so a newer capture can
    // still cancel a stale result, and handler exceptions are logged as capture failures.
    public CaptureLookupRunner(
        ScreenCaptureService captureService,
        RegionOcrCapture regionOcrCapture,
        CancellationToken shutdownToken,
        Func<bool> isExiting,
        Dispatcher dispatcher,
        Action<string, Exception> logError,
        Action<CaptureAttemptResult, bool, UnfoldMode> onCaptureCompleted)
    {
        _captureService = captureService;
        _regionOcrCapture = regionOcrCapture;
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
        long generation = Supersede();
        EnqueueIfCurrent(new PendingCapture(ct => captureFunc(_captureService, ct), isHover, mode, generation, OwnedUntilStarted: null));
    }

    // Must be called on the UI thread. The picker is passed in because overlays sit above the capture layer.
    public void StartRegion(Func<UnfoldMode, Task<RegionCaptureResult?>> pickRegion, UnfoldMode mode)
    {
        if (_isExiting()) return;
        // Superseded before the picker opens so a hover result cannot pop up while the user drags a region.
        _ = PickAndEnqueueRegionAsync(pickRegion, mode, Supersede());
    }

    public void CancelCurrent() => Supersede();

    public void Dispose() => CancelCurrent();

    private async Task PickAndEnqueueRegionAsync(
        Func<UnfoldMode, Task<RegionCaptureResult?>> pickRegion,
        UnfoldMode mode,
        long pickGeneration)
    {
        RegionCaptureResult? region;
        try
        {
            region = await pickRegion(mode);
        }
        catch (Exception ex)
        {
            _logError("Region capture failed", ex);
            return;
        }

        if (region is null) return;

        CaptureOptions options = mode == UnfoldMode.Dictionary ? CaptureOptions.Dictionary : CaptureOptions.Default;
        // CaptureRegionAsync owns the frozen bitmap once called; until then the runner disposes it if the pick goes stale.
        EnqueueIfCurrent(new PendingCapture(
            ct => _regionOcrCapture.CaptureRegionAsync(region, options, ct),
            IsHover: false,
            mode,
            pickGeneration,
            OwnedUntilStarted: region.FrozenDesktop));
    }

    // Invalidates the running and waiting requests and returns the generation a new request must carry.
    private long Supersede()
    {
        PendingCapture? dropped;
        CancellationTokenSource? active;
        long generation;
        lock (_gate)
        {
            generation = Interlocked.Increment(ref _generation);
            dropped = _pending;
            _pending = null;
            active = _activeCts;
        }

        dropped?.OwnedUntilStarted?.Dispose();
        // Cancelled outside the lock because cancellation runs registered callbacks synchronously.
        CancelSafely(active);
        return generation;
    }

    private void EnqueueIfCurrent(PendingCapture request)
    {
        bool accepted;
        bool startWorker = false;
        lock (_gate)
        {
            // A newer request or a cancel since this generation was issued makes the request stale.
            accepted = request.Generation == _generation && !_isExiting();
            if (accepted)
            {
                _pending = request;
                startWorker = !_workerRunning;
                _workerRunning = true;
            }
        }

        if (!accepted)
        {
            request.OwnedUntilStarted?.Dispose();
            return;
        }

        if (startWorker) _ = DrainLoopAsync();
    }

    private async Task DrainLoopAsync()
    {
        while (TakeNext() is { } next)
        {
            await RunAsync(next.Request, next.Cts).ConfigureAwait(false);
        }
    }

    // Pops the waiting request and makes it active, or marks the worker idle when nothing runnable is left.
    private (PendingCapture Request, CancellationTokenSource Cts)? TakeNext()
    {
        PendingCapture? request;
        lock (_gate)
        {
            request = _pending;
            _pending = null;
            if (request is not null &&
                request.Generation == _generation &&
                !_isExiting() &&
                TryLinkShutdown() is CancellationTokenSource cts)
            {
                _activeCts = cts;
                return (request, cts);
            }

            _workerRunning = false;
        }

        request?.OwnedUntilStarted?.Dispose();
        return null;
    }

    private CancellationTokenSource? TryLinkShutdown()
    {
        if (_shutdownToken.IsCancellationRequested) return null;
        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(_shutdownToken);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    private async Task RunAsync(PendingCapture request, CancellationTokenSource cts)
    {
        CancellationToken ct = cts.Token;
        try
        {
            // No token on Task.Run: the delegate must always be entered so a region request hands off its bitmap.
            CaptureAttemptResult result = await Task.Run(() => request.CaptureFunc(ct)).ConfigureAwait(false);
            if (!IsCurrent(request, ct) || _dispatcher.HasShutdownStarted) return;

            await _dispatcher.InvokeAsync(() =>
            {
                if (!IsCurrent(request, ct)) return;
                _onCaptureCompleted(result, request.IsHover, request.Mode);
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
            lock (_gate)
            {
                if (_activeCts == cts) _activeCts = null;
            }

            cts.Dispose();
        }
    }

    private bool IsCurrent(PendingCapture request, CancellationToken ct)
        => !ct.IsCancellationRequested && Volatile.Read(ref _generation) == request.Generation && !_isExiting();

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private sealed record PendingCapture(
        Func<CancellationToken, Task<CaptureAttemptResult>> CaptureFunc,
        bool IsHover,
        UnfoldMode Mode,
        long Generation,
        // Disposed if the request is dropped before CaptureFunc runs; CaptureFunc takes ownership once called.
        Bitmap? OwnedUntilStarted);
}
