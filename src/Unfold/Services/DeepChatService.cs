using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;
using Unfold.Providers;
using Unfold.Storage;

namespace Unfold.Services;

public sealed class DeepChatService
{
    private readonly SettingsStore _settings;
    private readonly ProviderRouter _router;
    private readonly DebugLogStore _debug;

    public DeepChatService(SettingsStore settingsStore, ProviderRouter providerRouter, DebugLogStore debugLogStore)
    {
        _settings = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _router = providerRouter ?? throw new ArgumentNullException(nameof(providerRouter));
        _debug = debugLogStore ?? throw new ArgumentNullException(nameof(debugLogStore));
    }

    public DeepChatSession CreateSession(DeepChatContext context, IReadOnlyList<DeepChatTurn>? initialHistory = null) =>
        new(context ?? throw new ArgumentNullException(nameof(context)), _settings, _router, _debug, initialHistory);

    public static string BuildClipboardPrompt(DeepChatContext context, IReadOnlyList<DeepChatTurn> turns) =>
        DeepChatCodexRunner.BuildClipboardPrompt(context, turns);
}

public sealed class DeepChatSession : IDisposable
{
    private const int MaxStderr = 40;
    private static readonly TimeSpan TurnTimeout = TimeSpan.FromSeconds(60);

    private readonly DeepChatContext _ctx;
    private readonly SettingsStore _settings;
    private readonly ProviderRouter _router;
    private readonly DebugLogStore _debug;
    private readonly SemaphoreSlim _turnGate = new(1, 1);
    private readonly CancellationTokenSource _sessionCts = new();
    private readonly object _lock = new();
    private readonly List<DeepChatTurn> _history = new();
    private readonly Queue<string> _stderr = new(MaxStderr);
    private Process? _claudeProc;
    private Process? _codexProc;
    private string? _claudeModel;
    private string? _claudeEffort;
    private string? _claudeSys;
    private string? _fastPath;
    private SpeedTierKind _claudeSpeed;
    private bool _claudeAllowWebSearch;
    private bool _claudeNeedsHistoryReplay;
    private int _disposed;

    internal DeepChatSession(DeepChatContext ctx, SettingsStore settings, ProviderRouter router, DebugLogStore debug, IReadOnlyList<DeepChatTurn>? initialHistory = null)
    {
        _ctx = ctx;
        _settings = settings;
        _router = router;
        _debug = debug;
        if (initialHistory is { Count: > 0 })
        {
            foreach (DeepChatTurn turn in initialHistory)
            {
                if (turn is not null && HasText(turn.Text)) _history.Add(new DeepChatTurn(turn.IsUser, turn.Text.Trim()));
            }
        }
    }

    public DeepChatContext Context => _ctx;

    public IReadOnlyList<DeepChatTurn> History
    {
        get { lock (_lock) { return _history.Count == 0 ? [] : _history.ToArray(); } }
    }

    public async Task<DeepChatReplyResult> SendTurnAsync(string userMessage, Action<string>? onDelta, CancellationToken ct)
    {
        if (!HasText(userMessage)) throw new ArgumentException("Message cannot be empty.", nameof(userMessage));

        ThrowDisposed();

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _sessionCts.Token);
        CancellationToken turnCt = linkedCts.Token;
        turnCt.ThrowIfCancellationRequested();

        string trimmed = userMessage.Trim();
        long startTs = Stopwatch.GetTimestamp();
        await _turnGate.WaitAsync(turnCt).ConfigureAwait(false);
        try
        {
            turnCt.ThrowIfCancellationRequested();
            ThrowDisposed();
            long queueMs = ElapsedMs(startTs);
            AppSettings settings = _settings.Current;
            string sys = string.Empty, provName = string.Empty, model = string.Empty, effort = string.Empty;
            string tier = settings.SpeedTier.ToString(), logPrompt = trimmed;
            long provTs = 0;

            void LogTurn(bool ok, string? err, long provMs, TokenUsage? usage, string raw)
            {
                if (!_debug.IsEnabled) { _debug.RecordUsageOnly("Chat", usage, false, ok); return; }
                TokenUsage u = usage ?? TokenUsage.Unknown;
                _debug.Record(new DebugRequestRecord(
                    Guid.NewGuid(), DateTimeOffset.UtcNow, "Chat", _ctx.Term, _ctx.SourceAppTitle, "DeepChat",
                    provName, model, effort, tier, false, ok, err, 0, queueMs, provMs, ElapsedMs(startTs),
                    u.InputTokens, u.CacheReadTokens, u.CacheWriteTokens, u.OutputTokens, u.CostUsd, u.IsExact, sys, logPrompt, raw));
            }

            try
            {
                IUnfoldProvider prov = _router.ResolveActiveProvider(settings);
                provName = prov.DisplayName;
                bool allowWebSearch = settings.AllowWebSearch && prov.SupportsWebSearch;
                sys = DeepChatCodexRunner.BuildSystemPrompt(_ctx, settings, allowWebSearch);
                provTs = Stopwatch.GetTimestamp();

                string reply;
                TokenUsage? rawUsage;
                if (prov.Kind == AiProviderKind.ClaudeCli)
                {
                    string normalizedModel = ClaudeCliProtocol.NormalizeModel(settings.ClaudeModel);
                    effort = ClaudeCliProtocol.NormalizeEffort(settings.EffortLevel);
                    model = normalizedModel.Length == 0 ? "default" : normalizedModel;
                    (reply, rawUsage, logPrompt) = await RunClaudeAsync(
                        trimmed, sys, normalizedModel, effort, settings.SpeedTier, allowWebSearch, onDelta, turnCt).ConfigureAwait(false);
                }
                else if (prov.Kind == AiProviderKind.LocalMiniAi)
                {
                    LocalMiniAiProvider local = _router.LocalMiniAiProvider
                        ?? throw new InvalidOperationException("Local Mini AI is not registered.");
                    effort = tier = "local";
                    (reply, rawUsage, string localModel) = await local.StreamChatAsync(
                        sys, SnapshotWithUser(trimmed), settings, onDelta, turnCt).ConfigureAwait(false);
                    model = HasText(localModel) ? localModel : "local-mini-ai";
                }
                else if (prov.Kind == AiProviderKind.CodexCli)
                {
                    string normalizedModel = ClaudeCliProtocol.NormalizeModel(settings.CodexModel);
                    effort = DeepChatCodexRunner.NormalizeEffort(settings.EffortLevel);
                    model = normalizedModel.Length == 0 ? "default" : normalizedModel;
                    var request = new CodexTurnRequest(
                        trimmed, History, sys, normalizedModel, effort, settings.SpeedTier, allowWebSearch,
                        TurnTimeout, onDelta, RegisterCodexProcess, UnregisterCodexProcess);
                    (reply, rawUsage, logPrompt) = await DeepChatCodexRunner.SendCodexTurnAsync(request, turnCt).ConfigureAwait(false);
                }
                else
                {
                    throw new NotSupportedException($"Deep chat unsupported for '{prov.Kind}'.");
                }

                long provMs = ElapsedMs(provTs);
                if (IsSessionCancelled()) throw new OperationCanceledException(turnCt);
                string clean = reply.Trim();
                if (clean.Length == 0) throw new InvalidOperationException($"{provName} returned an empty reply.");

                lock (_lock)
                {
                    if (IsSessionCancelled())
                    {
                        throw new OperationCanceledException(turnCt);
                    }

                    _history.Add(new DeepChatTurn(true, trimmed));
                    _history.Add(new DeepChatTurn(false, clean));
                }

                TokenUsage usage = rawUsage ?? TokenUsage.Unknown;

                LogTurn(true, null, provMs, usage, clean);
                return new DeepChatReplyResult(clean, provName, model, effort, tier, provMs, usage);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or IOException or InvalidOperationException && IsSessionCancelled())
            {
                throw new OperationCanceledException("Deep chat session was disposed.", ex, turnCt);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogTurn(false, ex.Message, provTs == 0 ? 0 : ElapsedMs(provTs), null, string.Empty);
                throw;
            }
        }
        finally
        {
            _turnGate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try { _sessionCts.Cancel(); }
        catch (ObjectDisposedException) { }

        TearDownClaude();
        Process? codex;
        string? fastPath;
        lock (_lock)
        {
            codex = _codexProc;
            _codexProc = null;
            fastPath = _fastPath;
            _fastPath = null;
        }

        DeepChatCodexRunner.KillProcess(codex, dispose: false);
        DeepChatCodexRunner.TryDeleteFile(fastPath);
    }

    private async Task<(string Reply, TokenUsage? Usage, string LogPrompt)> RunClaudeAsync(
        string msg, string sys, string model, string effort, SpeedTierKind tier, bool allowWebSearch, Action<string>? onDelta, CancellationToken ct)
    {
        Process proc;
        string prompt;
        try
        {
            proc = EnsureClaude(model, effort, tier, allowWebSearch, sys, out bool needsReplay);
            prompt = needsReplay ? DeepChatCodexRunner.BuildTranscript(History, msg) : msg;
        }
        catch (ObjectDisposedException ex) when (IsSessionCancelled())
        {
            throw new OperationCanceledException("Deep chat session was disposed.", ex, ct);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TurnTimeout);

        try
        {
            await proc.StandardInput.WriteLineAsync(ClaudeCliProtocol.SerializeUserTurn(prompt).AsMemory(), cts.Token).ConfigureAwait(false);
            await proc.StandardInput.FlushAsync(cts.Token).ConfigureAwait(false);

            var buf = new StringBuilder();
            bool emittedDelta = false;
            bool separateNextDelta = false;
            while (true)
            {
                string? line = await proc.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    if (IsSessionCancelled())
                    {
                        throw new OperationCanceledException(ct);
                    }

                    string err;
                    lock (_lock) { err = string.Join(Environment.NewLine, _stderr); }
                    throw new InvalidOperationException(HasText(err)
                        ? $"Claude CLI exited: {err}"
                        : "Claude CLI exited before returning a result.");
                }

                if (!HasText(line)) continue;

                int prevLen = buf.Length;
                if (ClaudeCliProtocol.TryProcessStreamLine(line, buf, out bool appended, out bool toolUseStarted, out string? res, out bool isErr, out TokenUsage? usage))
                {
                    if (isErr) throw new InvalidOperationException(HasText(res) ? $"Claude CLI error: {res}" : "Claude CLI error.");

                    string final = HasText(res) ? res! : buf.ToString();
                    if (buf.Length == 0 && final.Length > 0)
                    {
                        onDelta?.Invoke(emittedDelta ? "\n\n" + final : final);
                    }

                    lock (_lock) { _claudeNeedsHistoryReplay = false; }
                    return (final, usage, prompt);
                }

                // DeepChatWindow.OnStreamDelta is append-only; separate post-tool text if pre-tool chatter was emitted.
                if (toolUseStarted && emittedDelta)
                {
                    separateNextDelta = true;
                }

                if (appended && onDelta is not null && buf.Length > prevLen)
                {
                    string delta = buf.ToString(prevLen, buf.Length - prevLen);
                    if (separateNextDelta)
                    {
                        delta = "\n\n" + delta;
                        separateNextDelta = false;
                    }

                    emittedDelta = true;
                    onDelta(delta);
                }
            }
        }
        catch (Exception ex) when ((ex is ObjectDisposedException or IOException) && IsSessionCancelled())
        {
            TearDownClaude();
            throw new OperationCanceledException("Deep chat session was disposed.", ex, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TearDownClaude();
            throw new TimeoutException($"Claude CLI timed out after {(int)TurnTimeout.TotalSeconds}s.");
        }
        catch
        {
            TearDownClaude();
            throw;
        }
    }

    private Process EnsureClaude(string model, string effort, SpeedTierKind tier, bool allowWebSearch, string sys, out bool needsReplay)
    {
        lock (_lock)
        {
            if (_claudeProc is not null && !_claudeProc.HasExited &&
                _claudeModel == model && _claudeEffort == effort && _claudeSpeed == tier &&
                _claudeAllowWebSearch == allowWebSearch && _claudeSys == sys)
            {
                needsReplay = _claudeNeedsHistoryReplay;
                return _claudeProc;
            }
        }

        TearDownClaude();
        string exe = CliExecutableResolver.Resolve("claude", @"%USERPROFILE%\.local\bin\claude.exe")
            ?? throw new InvalidOperationException(@"Claude CLI not found on PATH or in %USERPROFILE%\.local\bin.");

        lock (_lock) { _stderr.Clear(); }

        ProcessStartInfo si = ClaudeCliProtocol.BuildStartInfo(exe, model, effort, tier, EnsureFastFile, allowWebSearch: allowWebSearch, allowWebFetch: allowWebSearch);
        DeepChatCodexRunner.ApplySystemPrompt(si, sys);

        var proc = new Process { StartInfo = si };
        if (!proc.Start())
        {
            proc.Dispose();
            throw new InvalidOperationException("Failed to start Claude CLI.");
        }

        ChildProcessJob.TryAssign(proc);

        lock (_lock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                DeepChatCodexRunner.KillProcess(proc, dispose: true);
                throw new ObjectDisposedException(nameof(DeepChatSession));
            }

            _claudeProc = proc;
            _claudeModel = model;
            _claudeEffort = effort;
            _claudeSpeed = tier;
            _claudeAllowWebSearch = allowWebSearch;
            _claudeSys = sys;
            _claudeNeedsHistoryReplay = _history.Count > 0;
            needsReplay = _claudeNeedsHistoryReplay;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                while (await proc.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    if (!HasText(line)) continue;
                    lock (_lock)
                    {
                        if (_stderr.Count >= MaxStderr) _stderr.Dequeue();
                        _stderr.Enqueue(line.Trim());
                    }
                }
            }
            catch { }
        });

        return proc;
    }

    private void RegisterCodexProcess(Process proc)
    {
        lock (_lock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                DeepChatCodexRunner.KillProcess(proc, dispose: false);
                throw new ObjectDisposedException(nameof(DeepChatSession));
            }

            _codexProc = proc;
        }
    }

    private void UnregisterCodexProcess(Process proc)
    {
        lock (_lock) { if (ReferenceEquals(_codexProc, proc)) _codexProc = null; }
    }

    private DeepChatTurn[] SnapshotWithUser(string msg)
    {
        lock (_lock)
        {
            var result = new DeepChatTurn[_history.Count + 1];
            _history.CopyTo(result, 0);
            result[_history.Count] = new DeepChatTurn(true, msg);
            return result;
        }
    }

    private string EnsureFastFile()
    {
        lock (_lock)
        {
            ThrowDisposed();
            if (HasText(_fastPath) && File.Exists(_fastPath)) return _fastPath!;
            string path = Path.Combine(Path.GetTempPath(), $"unfold-claude-chat-{Guid.NewGuid():N}.json");
            File.WriteAllText(path, ClaudeCliProtocol.FastModeSettingsJson, ClaudeCliProtocol.Utf8NoBom);
            return _fastPath = path;
        }
    }

    private void TearDownClaude()
    {
        Process? proc;
        lock (_lock)
        {
            proc = _claudeProc;
            _claudeProc = null;
            _claudeModel = null;
            _claudeEffort = null;
            _claudeSys = null;
            _claudeSpeed = SpeedTierKind.Default;
            _claudeAllowWebSearch = false;
            _claudeNeedsHistoryReplay = false;
        }

        DeepChatCodexRunner.KillProcess(proc, dispose: true);
    }

    private bool IsSessionCancelled() => Volatile.Read(ref _disposed) != 0 || _sessionCts.IsCancellationRequested;

    private void ThrowDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private static bool HasText(string? value) => !string.IsNullOrWhiteSpace(value);

    private static long ElapsedMs(long startTimestamp) => (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
}
