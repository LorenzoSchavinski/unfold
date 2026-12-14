using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;

namespace Unfold.Providers;

public sealed class ClaudeCliProvider : IUnfoldProvider
{
    internal const int MaxStderrLines = 40;
    private const int MaxTurnsPerSession = 10;
    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(35);
    private static readonly TimeSpan IdleSessionLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan IdleCheckInterval = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Timer _idleTimer;
    private readonly object _processLock = new();
    private readonly object _stderrLock = new();
    private readonly Queue<string> _stderrLines = new(MaxStderrLines);

    private Process? _process;
    private string? _activeModel;
    private string? _activeEffort;
    private SpeedTierKind _activeSpeedTier;
    private int _turnsInSession;
    private DateTimeOffset _lastActivityUtc;
    private string? _fastModeSettingsFilePath;
    private int _disposed;

    public ClaudeCliProvider()
    {
        _idleTimer = new Timer(OnIdleTimerTick, null, IdleCheckInterval, IdleCheckInterval);
    }

    public AiProviderKind Kind => AiProviderKind.ClaudeCli;
    public string DisplayName => "Claude";
    public bool SupportsWebSearch => true;

    internal bool IsWarmFor(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Volatile.Read(ref _disposed) != 0) return false;

        string model;
        string effort;
        try
        {
            model = ClaudeCliProtocol.NormalizeModel(settings.ClaudeModel);
            effort = ClaudeCliProtocol.NormalizeEffort(settings.EffortLevel);
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        lock (_processLock)
        {
            return IsResidentProcessValidLocked(model, effort, settings.SpeedTier);
        }
    }

    public ProviderAvailability CheckAvailability()
    {
        string? exe = ResolveExecutable();
        return exe is null
            ? new ProviderAvailability(Kind, DisplayName, false, @"Claude CLI not found on PATH or in %USERPROFILE%\.local\bin")
            : new ProviderAvailability(Kind, DisplayName, true, $"Ready ({exe})");
    }

    public async Task WarmUpAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfDisposed();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            EnsureResidentProcess(
                ClaudeCliProtocol.NormalizeModel(settings.ClaudeModel),
                ClaudeCliProtocol.NormalizeEffort(settings.EffortLevel),
                settings.SpeedTier);
        }
        finally
        {
            ReleaseGateSafely();
        }
    }

    public async Task<ProviderExecutionResult> ExplainAsync(
        CaptureContext context,
        AppSettings settings,
        Action<string>? onPartialSummary,
        CancellationToken cancellationToken,
        bool useWebSearch = false,
        Action<string>? onStatusChanged = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfDisposed();

        if (useWebSearch)
        {
            return await ClaudeWebSearchRunner.RunAsync(
                context,
                settings,
                onPartialSummary,
                onStatusChanged,
                EnsureFastModeSettingsFile,
                DisplayName,
                cancellationToken).ConfigureAwait(false);
        }

        bool shouldPreWarmNext = false;
        string model = string.Empty;
        string effort = string.Empty;
        SpeedTierKind speedTier = SpeedTierKind.Default;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            var sw = Stopwatch.StartNew();
            model = ClaudeCliProtocol.NormalizeModel(settings.ClaudeModel);
            effort = ClaudeCliProtocol.NormalizeEffort(settings.EffortLevel);
            speedTier = settings.SpeedTier;

            Process process = EnsureResidentProcess(model, effort, speedTier);
            string systemPrompt = UnfoldPromptBuilder.BuildSystemPrompt();
            string userPrompt = UnfoldPromptBuilder.BuildUserPrompt(context, settings);
            string requestLine = ClaudeCliProtocol.SerializeUserTurn(userPrompt);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(ResponseTimeout);

            string resultText;
            TokenUsage? usage;
            try
            {
                await process.StandardInput.WriteLineAsync(requestLine.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
                (resultText, usage) = await ReadResultAsync(process, onPartialSummary, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TearDownProcess();
                throw new TimeoutException($"Claude CLI timed out after {(int)ResponseTimeout.TotalSeconds} seconds.");
            }
            catch
            {
                TearDownProcess();
                throw;
            }

            sw.Stop();

            lock (_processLock)
            {
                if (ReferenceEquals(_process, process))
                {
                    _turnsInSession++;
                    _lastActivityUtc = DateTimeOffset.UtcNow;
                    shouldPreWarmNext = _turnsInSession >= MaxTurnsPerSession;
                }
            }

            UnfoldDefinition definition;
            try
            {
                definition = UnfoldResponseParser.Parse(resultText, context.Term, DisplayName);
            }
            finally
            {
                if (shouldPreWarmNext)
                {
                    TearDownProcess();
                }
            }

            return new ProviderExecutionResult(
                Definition: definition,
                SystemPrompt: systemPrompt,
                UserPrompt: userPrompt,
                RawResponse: resultText,
                ModelUsed: string.IsNullOrEmpty(model) ? "default" : model,
                EffortUsed: effort,
                SpeedTierUsed: speedTier.ToString(),
                ProviderMs: sw.ElapsedMilliseconds,
                Usage: usage);
        }
        finally
        {
            ReleaseGateSafely();
            if (shouldPreWarmNext && Volatile.Read(ref _disposed) == 0)
            {
                ScheduleBackgroundPreWarm(model, effort, speedTier);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _idleTimer.Dispose();
        TearDownProcess();
        DeleteFastModeSettingsFile();

        bool acquired = false;
        try { acquired = _gate.Wait(TimeSpan.FromSeconds(2)); }
        catch (ObjectDisposedException) { return; }

        try { if (acquired) _gate.Release(); }
        finally { _gate.Dispose(); }
    }

    internal static string? ResolveExecutable() =>
        CliExecutableResolver.Resolve("claude", @"%USERPROFILE%\.local\bin\claude.exe");

    private Process EnsureResidentProcess(string model, string effort, SpeedTierKind speedTier)
    {
        lock (_processLock)
        {
            if (IsResidentProcessValidLocked(model, effort, speedTier))
            {
                return _process!;
            }
        }

        TearDownProcess();

        string executablePath = ResolveExecutable()
            ?? throw new InvalidOperationException(@"Claude CLI not found on PATH or in %USERPROFILE%\.local\bin.");

        ClearStderr();

        var process = new Process
        {
            StartInfo = ClaudeCliProtocol.BuildStartInfo(executablePath, model, effort, speedTier, EnsureFastModeSettingsFile),
        };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("Failed to start Claude CLI process.");
        }

        ChildProcessJob.TryAssign(process);

        lock (_processLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                KillAndDisposeProcess(process);
                throw new ObjectDisposedException(nameof(ClaudeCliProvider));
            }

            _process = process;
            _activeModel = model;
            _activeEffort = effort;
            _activeSpeedTier = speedTier;
            _turnsInSession = 0;
            _lastActivityUtc = DateTimeOffset.UtcNow;
        }

        _ = DrainStderrAsync(process, _stderrLines, _stderrLock);
        return process;
    }

    // Without this sweep the idle lifetime is only enforced on the next request, leaving the resident CLI alive indefinitely.
    private void OnIdleTimerTick(object? state)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        // Wait(0) so the sweep skips this tick instead of blocking an active request.
        try { if (!_gate.Wait(0)) return; }
        catch (ObjectDisposedException) { return; }

        try
        {
            bool isIdleExpired;
            lock (_processLock)
            {
                isIdleExpired = _process is not null && DateTimeOffset.UtcNow - _lastActivityUtc >= IdleSessionLifetime;
            }

            if (isIdleExpired) TearDownProcess();
        }
        finally
        {
            ReleaseGateSafely();
        }
    }

    private void ScheduleBackgroundPreWarm(string model, string effort, SpeedTierKind speedTier)
    {
        _ = Task.Run(async () =>
        {
            bool acquired = false;
            try
            {
                await _gate.WaitAsync().ConfigureAwait(false);
                acquired = true;

                if (Volatile.Read(ref _disposed) != 0) return;

                lock (_processLock)
                {
                    if (_process is not null) return;
                }

                EnsureResidentProcess(model, effort, speedTier);
            }
            catch (Exception)
            {
                // Best-effort pre-warm; the next request will spawn a worker if needed.
            }
            finally
            {
                if (acquired) ReleaseGateSafely();
            }
        });
    }

    private string EnsureFastModeSettingsFile()
    {
        lock (_processLock)
        {
            ThrowIfDisposed();
            if (!string.IsNullOrEmpty(_fastModeSettingsFilePath) && File.Exists(_fastModeSettingsFilePath))
            {
                return _fastModeSettingsFilePath;
            }

            string path = Path.Combine(Path.GetTempPath(), $"unfold-claude-settings-{Guid.NewGuid():N}.json");
            File.WriteAllText(path, ClaudeCliProtocol.FastModeSettingsJson, ClaudeCliProtocol.Utf8NoBom);
            _fastModeSettingsFilePath = path;
            return path;
        }
    }

    private void DeleteFastModeSettingsFile()
    {
        string? path;
        lock (_processLock)
        {
            path = _fastModeSettingsFilePath;
            _fastModeSettingsFilePath = null;
        }

        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task<(string RawResponse, TokenUsage? Usage)> ReadResultAsync(
        Process process,
        Action<string>? onPartialSummary,
        CancellationToken cancellationToken)
    {
        StringBuilder? streamBuffer = onPartialSummary is null ? null : new StringBuilder();
        int lastEmittedLength = 0;

        while (true)
        {
            string? line = await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                string stderr = GetRecentStderr();
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(stderr)
                        ? "Claude CLI process exited before returning a result."
                        : $"Claude CLI process exited before returning a result: {stderr}");
            }

            if (string.IsNullOrWhiteSpace(line)) continue;

            if (ClaudeCliProtocol.TryProcessStreamLine(line, streamBuffer, out bool deltaAppended, out _, out string? resultText, out bool isError, out TokenUsage? usage))
            {
                if (isError)
                {
                    throw new InvalidOperationException(
                        string.IsNullOrWhiteSpace(resultText)
                            ? "Claude CLI returned an error result."
                            : $"Claude CLI error: {resultText}");
                }

                return (resultText ?? string.Empty, usage);
            }

            if (deltaAppended && onPartialSummary is not null && streamBuffer is not null)
            {
                string? partial = UnfoldResponseParser.TryExtractPartialSummary(streamBuffer.ToString());
                if (partial is not null && partial.Length > lastEmittedLength)
                {
                    lastEmittedLength = partial.Length;
                    onPartialSummary(partial);
                }
            }
        }
    }

    internal static async Task DrainStderrAsync(Process process, Queue<string> buffer, object syncRoot)
    {
        try
        {
            while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                lock (syncRoot)
                {
                    if (buffer.Count >= MaxStderrLines) buffer.Dequeue();
                    buffer.Enqueue(line.Trim());
                }
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or IOException) { }
    }

    private void ClearStderr() { lock (_stderrLock) _stderrLines.Clear(); }

    private string GetRecentStderr() => FormatStderr(_stderrLines, _stderrLock);

    internal static string FormatStderr(Queue<string> buffer, object syncRoot)
    {
        lock (syncRoot) return buffer.Count == 0 ? string.Empty : string.Join(Environment.NewLine, buffer);
    }

    private bool IsResidentProcessValidLocked(string model, string effort, SpeedTierKind speedTier)
    {
        if (_process is null) return false;
        try
        {
            if (_process.HasExited) return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException)
        {
            return false;
        }

        bool isIdleExpired = _turnsInSession > 0 && DateTimeOffset.UtcNow - _lastActivityUtc >= IdleSessionLifetime;
        return string.Equals(_activeModel, model, StringComparison.Ordinal) &&
               string.Equals(_activeEffort, effort, StringComparison.Ordinal) &&
               _activeSpeedTier == speedTier &&
               _turnsInSession < MaxTurnsPerSession &&
               !isIdleExpired;
    }

    private void TearDownProcess()
    {
        Process? process;
        lock (_processLock)
        {
            process = _process;
            _process = null;
            _activeModel = null;
            _activeEffort = null;
            _activeSpeedTier = SpeedTierKind.Default;
            _turnsInSession = 0;
            _lastActivityUtc = DateTimeOffset.MinValue;
        }

        if (process is not null) KillAndDisposeProcess(process);
    }

    internal static void KillProcessSafely(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or Win32Exception or AggregateException or ObjectDisposedException)
        {
        }
    }

    internal static void KillAndDisposeProcess(Process process)
    {
        try
        {
            KillProcessSafely(process);
        }
        finally
        {
            try { process.Dispose(); }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private void ReleaseGateSafely()
    {
        try { _gate.Release(); }
        catch (ObjectDisposedException) { }
    }
}
