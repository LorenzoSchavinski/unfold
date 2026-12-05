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

    public async Task<CaptureContext?> CaptureHoverAsync(ScreenPoint physicalPoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(physicalPoint);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        Stopwatch stopwatch = Stopwatch.StartNew();

        string sourceAppTitle = NativeMethods.GetWindowTitleAtPoint(
            physicalPoint.PhysicalX,
            physicalPoint.PhysicalY);

        for (int i = 0; i < _hoverSources.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            CaptureContext? context;
            try
            {
                context = await _hoverSources[i]
                    .TryCaptureAtPointAsync(physicalPoint, sourceAppTitle, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                continue;
            }

            if (context is not null && !string.IsNullOrWhiteSpace(context.Term))
            {
                return context with { CaptureMs = stopwatch.ElapsedMilliseconds };
            }
        }

        return null;
    }

    public Task<CaptureContext?> CaptureSelectionAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _selectionCapture.CaptureCurrentSelectionAsync(cancellationToken);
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
