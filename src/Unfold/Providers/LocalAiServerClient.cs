using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;

namespace Unfold.Providers;

public sealed class LocalAiServerClient : IDisposable
{
    private const int DefaultIdleMinutes = 30;
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

    private readonly LocalAiRuntimeManager _runtime;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _lock = new();
    private readonly HttpClient _httpClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Timer _idleTimer;

    private Process? _process;
    private Process? _startingProcess;
    private CancellationTokenSource? _startupCts;
    private long _lifecycleGeneration;
    private int _port;
    private string? _apiKey;
    private string? _modelPath;
    private string? _runtimePath;
    private bool _requestedUseGpu;
    private bool _actualUseGpu;
    private long _lastActivityUtcTicks;
    private int _idleMinutes = DefaultIdleMinutes;
    private int _activeRequests;
    private int _disposed;

    public event Action? StateChanged;

    public bool IsRunning { get { lock (_lock) return LocalAiServerProcessHelper.IsAlive(_process); } }
    public string? LoadedModelPath { get { lock (_lock) return LocalAiServerProcessHelper.IsAlive(_process) ? _modelPath : null; } }
    public bool ActualUseGpu { get { lock (_lock) return LocalAiServerProcessHelper.IsAlive(_process) && _actualUseGpu; } }
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public LocalAiServerClient(LocalAiRuntimeManager runtimeManager)
    {
        _runtime = runtimeManager ?? throw new ArgumentNullException(nameof(runtimeManager));
        var interval = TimeSpan.FromSeconds(60);
        _idleTimer = new Timer(OnIdleTimerTick, null, interval, interval);
    }

    public async Task WarmUpAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        UpdateIdleMinutes(settings);

        if (!_runtime.IsRuntimeInstalled(out bool usingVulkanGpu) || !_runtime.IsModelInstalled(settings))
            return;

        string? modelPath = _runtime.ResolveModelPath(settings);
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
            return;

        await EnsureRunningAsync(modelPath, settings.LocalAiPreferGpu && usingVulkanGpu, settings, acquireRequestSlot: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<(string Content, TokenUsage? Usage)> StreamChatCompletionAsync(
        string systemPrompt,
        IReadOnlyList<DeepChatTurn> turns,
        AppSettings settings,
        bool jsonObjectMode,
        double temperature,
        int maxTokens,
        Action<string>? onDelta,
        CancellationToken cancellationToken,
        double topP = 0.9,
        double repeatPenalty = 1.05,
        double presencePenalty = 0.0)
    {
        ArgumentNullException.ThrowIfNull(turns);
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        if (!_runtime.IsRuntimeInstalled(out bool usingVulkanGpu))
            throw new InvalidOperationException("Local AI runtime is not installed.");
        if (!_runtime.IsModelInstalled(settings))
            throw new InvalidOperationException("Local AI model is not installed.");

        string? modelPath = _runtime.ResolveModelPath(settings);
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
            throw new FileNotFoundException("Local AI model file was not found.", modelPath);

        bool slotAcquired = false;
        try
        {
            (int port, string apiKey) = await EnsureRunningAsync(modelPath, settings.LocalAiPreferGpu && usingVulkanGpu, settings, acquireRequestSlot: true, cancellationToken).ConfigureAwait(false);
            slotAcquired = true;
            (string content, TokenUsage? usage) = await LocalAiServerProcessHelper
                .SendChatCompletionAsync(_httpClient, port, apiKey, systemPrompt, turns, jsonObjectMode, temperature, maxTokens, onDelta, cancellationToken, topP, repeatPenalty, presencePenalty)
                .ConfigureAwait(false);
            TouchActivity();
            return (content, usage);
        }
        finally
        {
            if (slotAcquired) Interlocked.Decrement(ref _activeRequests);
        }
    }

    public void UnloadNow()
    {
        if (UnloadCore()) StateChanged?.Invoke();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _idleTimer.Dispose();
        UnloadCore();
        _httpClient.Dispose();
        _lifecycleGate.Dispose();
    }

    private async Task<(int Port, string ApiKey)> EnsureRunningAsync(string modelPath, bool desiredUseGpu, AppSettings settings, bool acquireRequestSlot, CancellationToken ct)
    {
        bool notifyStateChanged = false;
        bool slotAcquired = false;
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            UpdateIdleMinutes(settings);
            TouchActivity();

            string runtimePath = _runtime.ServerExecutablePath;
            bool needsUnload;
            lock (_lock)
            {
                if (LocalAiServerProcessHelper.IsAlive(_process) &&
                    _port > 0 &&
                    !string.IsNullOrEmpty(_apiKey) &&
                    string.Equals(_modelPath, modelPath, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(_runtimePath, runtimePath, StringComparison.OrdinalIgnoreCase) &&
                    _requestedUseGpu == desiredUseGpu)
                {
                    if (acquireRequestSlot)
                    {
                        Interlocked.Increment(ref _activeRequests);
                        slotAcquired = true;
                    }
                    return (_port, _apiKey);
                }

                needsUnload = LocalAiServerProcessHelper.IsAlive(_process);
            }

            if (needsUnload && Volatile.Read(ref _activeRequests) > 0)
            {
                await WaitForActiveRequestsDrainAsync(ct).ConfigureAwait(false);
            }

            bool stoppedPrevious = UnloadCore();
            long generation;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                generation = _lifecycleGeneration;
            }

            try
            {
                (Process process, int port, string apiKey, bool actualUseGpu) = await StartWithFallbackAsync(modelPath, desiredUseGpu, generation, ct).ConfigureAwait(false);
                Process? orphanedProcess = null;
                bool invalidated = false;
                bool disposedNow = false;

                lock (_lock)
                {
                    bool stillOwned = ReferenceEquals(_startingProcess, process);
                    if (stillOwned) _startingProcess = null;

                    if (IsDisposed || _lifecycleGeneration != generation)
                    {
                        invalidated = true;
                        disposedNow = IsDisposed;
                        if (stillOwned) orphanedProcess = process;
                    }
                    else
                    {
                        _process = process;
                        _port = port;
                        _apiKey = apiKey;
                        _modelPath = modelPath;
                        _runtimePath = runtimePath;
                        _requestedUseGpu = desiredUseGpu;
                        _actualUseGpu = actualUseGpu;
                        if (acquireRequestSlot)
                        {
                            Interlocked.Increment(ref _activeRequests);
                            slotAcquired = true;
                        }
                    }
                }

                if (orphanedProcess is not null) LocalAiServerProcessHelper.KillAndDispose(orphanedProcess);
                if (disposedNow) throw new ObjectDisposedException(nameof(LocalAiServerClient));
                if (invalidated) throw new OperationCanceledException(ct);

                TouchActivity();
                notifyStateChanged = true;
                return (port, apiKey);
            }
            catch
            {
                if (stoppedPrevious) notifyStateChanged = true;
                throw;
            }
        }
        finally
        {
            try { _lifecycleGate.Release(); } catch (ObjectDisposedException) { }
            if (notifyStateChanged && !IsDisposed)
            {
                try
                {
                    StateChanged?.Invoke();
                }
                catch
                {
                    if (slotAcquired) Interlocked.Decrement(ref _activeRequests);
                    throw;
                }
            }
        }
    }

    private async Task WaitForActiveRequestsDrainAsync(CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        while (Volatile.Read(ref _activeRequests) > 0 && deadline.Elapsed < DrainTimeout)
        {
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    private async Task<(Process Process, int Port, string ApiKey, bool ActualUseGpu)> StartWithFallbackAsync(
        string modelPath,
        bool desiredUseGpu,
        long generation,
        CancellationToken ct)
    {
        try
        {
            (Process process, int port, string apiKey) = await StartWithPortRetryAsync(modelPath, desiredUseGpu, generation, ct).ConfigureAwait(false);
            return (process, port, apiKey, desiredUseGpu);
        }
        catch (LocalAiServerProcessHelper.StartupExitException ex) when (desiredUseGpu && ex.ExitCode != 0 && !ct.IsCancellationRequested && CanContinueStartup(generation))
        {
            (Process process, int port, string apiKey) = await StartWithPortRetryAsync(modelPath, useGpu: false, generation, ct).ConfigureAwait(false);
            return (process, port, apiKey, false);
        }
    }

    private async Task<(Process Process, int Port, string ApiKey)> StartWithPortRetryAsync(
        string modelPath,
        bool useGpu,
        long generation,
        CancellationToken ct)
    {
        try
        {
            return await StartAndWaitHealthyAsync(modelPath, useGpu, generation, ct).ConfigureAwait(false);
        }
        catch (LocalAiServerProcessHelper.StartupExitException ex) when (LocalAiServerProcessHelper.IsPortBindFailure(ex) && !ct.IsCancellationRequested && CanContinueStartup(generation))
        {
            return await StartAndWaitHealthyAsync(modelPath, useGpu, generation, ct).ConfigureAwait(false);
        }
    }

    private async Task<(Process Process, int Port, string ApiKey)> StartAndWaitHealthyAsync(
        string modelPath,
        bool useGpu,
        long generation,
        CancellationToken ct)
    {
        ThrowIfStartupInvalidated(generation, ct);

        string exe = _runtime.ServerExecutablePath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            throw new FileNotFoundException("llama-server.exe was not found.", exe);

        int port = LocalAiServerProcessHelper.ReserveEphemeralPort();
        string apiKey = LocalAiServerProcessHelper.GenerateApiKey();
        (Process process, Queue<string> stderr, object stderrLock) =
            LocalAiServerProcessHelper.StartServerProcess(exe, _runtime.RuntimeDirectory, modelPath, port, useGpu, apiKey);

        using var startupCts = new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, startupCts.Token);

        bool invalidated;
        bool disposedNow;
        lock (_lock)
        {
            disposedNow = IsDisposed;
            invalidated = disposedNow || _lifecycleGeneration != generation;
            if (!invalidated)
            {
                _startingProcess = process;
                _startupCts = startupCts;
            }
        }

        if (invalidated)
        {
            LocalAiServerProcessHelper.KillAndDispose(process);
            if (disposedNow) throw new ObjectDisposedException(nameof(LocalAiServerClient));
            throw new OperationCanceledException(ct);
        }

        try
        {
            await LocalAiServerProcessHelper.WaitForHealthAsync(_httpClient, process, port, apiKey, stderr, stderrLock, linkedCts.Token).ConfigureAwait(false);
            return (process, port, apiKey);
        }
        catch
        {
            bool stillOwned;
            lock (_lock)
            {
                stillOwned = ReferenceEquals(_startingProcess, process);
                if (stillOwned) _startingProcess = null;
                if (ReferenceEquals(_startupCts, startupCts)) _startupCts = null;
            }

            if (stillOwned) LocalAiServerProcessHelper.KillAndDispose(process);
            throw;
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_startupCts, startupCts)) _startupCts = null;
            }
        }
    }

    private bool CanContinueStartup(long generation)
    {
        lock (_lock) return !IsDisposed && _lifecycleGeneration == generation;
    }

    private void ThrowIfStartupInvalidated(long generation, CancellationToken ct)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (_lifecycleGeneration != generation) throw new OperationCanceledException(ct);
        }
    }

    private void OnIdleTimerTick(object? state)
    {
        try
        {
            if (IsDisposed || Volatile.Read(ref _activeRequests) > 0 || !IsRunning) return;

            try { if (!_lifecycleGate.Wait(0)) return; }
            catch (ObjectDisposedException) { return; }

            DetachedState detached = default;
            try
            {
                // Recheck under gate + lock to close TOCTOU.
                lock (_lock)
                {
                    long t = Interlocked.Read(ref _lastActivityUtcTicks);
                    if (!IsDisposed && Volatile.Read(ref _activeRequests) == 0 && LocalAiServerProcessHelper.IsAlive(_process) &&
                        t > 0 && DateTimeOffset.UtcNow.UtcTicks - t >= Volatile.Read(ref _idleMinutes) * TimeSpan.TicksPerMinute)
                        detached = DetachLocked();
                }

                if (!StopDetached(detached)) return;
            }
            finally { try { _lifecycleGate.Release(); } catch (ObjectDisposedException) { } }

            if (!IsDisposed) StateChanged?.Invoke();
        }
        catch
        {
            // Never let an unhandled exception escape onto the ThreadPool timer thread.
        }
    }

    private bool UnloadCore()
    {
        DetachedState detached;
        lock (_lock) detached = DetachLocked();
        return StopDetached(detached);
    }

    private DetachedState DetachLocked()
    {
        _lifecycleGeneration++;
        var detached = new DetachedState(_process, _startingProcess, _startupCts);
        (_process, _startingProcess, _startupCts, _port, _apiKey, _modelPath, _runtimePath, _requestedUseGpu, _actualUseGpu) =
            (null, null, null, 0, null, null, null, false, false);
        return detached;
    }

    private static bool StopDetached(DetachedState d)
    {
        if (d.StartupCts is not null) try { d.StartupCts.Cancel(); } catch (ObjectDisposedException) { }

        bool stopped = false;
        if (d.Starting is not null)
        {
            LocalAiServerProcessHelper.KillAndDispose(d.Starting);
            stopped = true;
        }

        if (d.Running is not null && !ReferenceEquals(d.Running, d.Starting))
        {
            LocalAiServerProcessHelper.KillAndDispose(d.Running);
            stopped = true;
        }

        return stopped;
    }

    private void UpdateIdleMinutes(AppSettings settings) =>
        Volatile.Write(ref _idleMinutes, settings.LocalAiIdleUnloadMinutes <= 0 ? DefaultIdleMinutes : settings.LocalAiIdleUnloadMinutes);

    private void TouchActivity() =>
        Interlocked.Exchange(ref _lastActivityUtcTicks, DateTimeOffset.UtcNow.UtcTicks);

    private readonly record struct DetachedState(Process? Running, Process? Starting, CancellationTokenSource? StartupCts);
}
