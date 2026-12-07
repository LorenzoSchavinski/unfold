using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;
using Unfold.Providers;
using Unfold.Storage;

namespace Unfold.Services;

public sealed class UnfoldLookupService : IDisposable
{
    private const int MaxPreloadConcurrency = 1;
    private const int MaxPreloadTerms = 2;

    private readonly SettingsStore _settings;
    private readonly KnownWordsStore _known;
    private readonly DefinitionCacheStore _cache;
    private readonly ProviderRouter _router;
    private readonly DebugLogStore _debug;
    private readonly CliRateLimiter _limiter = new();
    private readonly ConcurrentDictionary<string, InFlightLookupEntry> _inFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<InFlightLookupEntry, Action<string>> _status = new();
    private readonly SemaphoreSlim _preloadGate = new(MaxPreloadConcurrency, MaxPreloadConcurrency);
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;

    public UnfoldLookupService(
        SettingsStore settingsStore, KnownWordsStore knownWordsStore,
        DefinitionCacheStore cacheStore, ProviderRouter providerRouter, DebugLogStore debugLogStore)
    {
        _settings = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _known = knownWordsStore ?? throw new ArgumentNullException(nameof(knownWordsStore));
        _cache = cacheStore ?? throw new ArgumentNullException(nameof(cacheStore));
        _router = providerRouter ?? throw new ArgumentNullException(nameof(providerRouter));
        _debug = debugLogStore ?? throw new ArgumentNullException(nameof(debugLogStore));
    }

    public Task WarmUpAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _router.WarmUpActiveAsync(_settings.Current, cancellationToken);
    }

    public async Task<UnfoldDefinition> LookupAsync(
        CaptureContext context, CancellationToken cancellationToken,
        Action<string>? onPartialSummary = null, Action<string>? onStatusChanged = null,
        Action<UnfoldDefinition>? onPreliminaryDefinition = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        CancellationToken svcCt = GetServiceToken();
        cancellationToken.ThrowIfCancellationRequested();

        var cfg = _settings.Current;
        if (!string.IsNullOrWhiteSpace(context.TopicHint))
        {
            long t0 = Stopwatch.GetTimestamp();
            var cached = TryGetCached(context.Term, context.TopicHint, cfg);
            if (cached is not null)
            {
                LookupDebugRecorder.RecordCacheHit(_debug, context, cfg, cached, (long)Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                return cached;
            }
        }

        var entry = GetOrStartInFlight(context, cfg, svcCt, false, onPartialSummary, onStatusChanged, onPreliminaryDefinition);
        try { return await entry.WaitAsync(onPartialSummary, onPreliminaryDefinition, cancellationToken).ConfigureAwait(false); }
        finally { DetachStatus(entry, onStatusChanged); }
    }

    public async Task<UnfoldDefinition> SearchWebAsync(
        CaptureContext context, CancellationToken cancellationToken,
        Action<string>? onPartialSummary = null, Action<string>? onStatusChanged = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        CancellationToken svcCt = GetServiceToken();
        cancellationToken.ThrowIfCancellationRequested();

        var cfg = _settings.Current;
        if (!_router.SupportsWebSearch(cfg))
            throw new InvalidOperationException("Web search is only available with Claude or Codex.");

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, svcCt);
        onStatusChanged?.Invoke("Searching web...");

        var exec = await RunProviderAsync(
            context, cfg, web: true, static () => false, onPartial: null, onStatusChanged, linkedCts.Token).ConfigureAwait(false);

        var def = exec.Definition with { UsedWebSearch = true };
        if (def.FoundWebInfo)
        {
            CacheResult(def, context.TopicHint, cfg);
            PreloadRelatedTerms(def, context.SourceAppTitle);
        }

        return def;
    }

    public void SavePreferredDefinition(UnfoldDefinition preferred, string? topicHint = null, UnfoldDefinition? superseded = null)
    {
        ArgumentNullException.ThrowIfNull(preferred);
        var cfg = _settings.Current;
        var toSave = preferred with { FromCache = false, NeedsWebSearch = false };
        if (superseded is not null)
        {
            static bool Eq(string a, string b) =>
                string.Equals(KnownWordsStore.NormalizeTerm(a), KnownWordsStore.NormalizeTerm(b), StringComparison.Ordinal);

            bool dt = !Eq(superseded.Term, toSave.Term);
            if (dt || !Eq(superseded.Topic, toSave.Topic))
                TryCacheIo(() => _cache.Remove(superseded.Term, superseded.Topic, cfg.ShowQuickExample, cfg.ShowOfficialDocsLink, cfg.ShowAskDeeperButton, cfg.OutputLanguage));
            if (dt && !string.IsNullOrWhiteSpace(topicHint))
                TryCacheIo(() => _cache.Remove(superseded.Term, topicHint, cfg.ShowQuickExample, cfg.ShowOfficialDocsLink, cfg.ShowAskDeeperButton, cfg.OutputLanguage));
        }
        CacheResult(toSave, topicHint, cfg);
    }

    public void PreloadRelatedTerms(UnfoldDefinition parentDefinition, string sourceAppTitle)
    {
        ArgumentNullException.ThrowIfNull(parentDefinition);
        if (Volatile.Read(ref _disposed) != 0) return;

        var cfg = _settings.Current;
        var rel = parentDefinition.RelatedTerms;
        if (!cfg.PreloadNestedTerms || rel is null || rel.Count == 0) return;
        if (!TryGetServiceToken(out CancellationToken svcCt) || svcCt.IsCancellationRequested || !_limiter.HasPreloadBudget())
            return;

        var terms = new List<string>(MaxPreloadTerms);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string app = sourceAppTitle ?? "", topic = parentDefinition.Topic;

        foreach (string raw in rel)
        {
            string norm = KnownWordsStore.NormalizeTerm(raw);
            if (norm.Length == 0 || !seen.Add(norm) || _known.IsKnown(raw)) continue;
            if (TryGetCached(raw, topic, cfg) is not null) continue;
            terms.Add(raw.Trim());
            if (terms.Count >= MaxPreloadTerms) break;
        }

        foreach (string term in terms)
        {
            var ctx = new CaptureContext(term, parentDefinition.Summary, app, new ScreenPoint(0, 0), CaptureTriggerKind.NestedTerm, topic);
            _ = Task.Run(() => PreloadTermAsync(ctx, cfg, svcCt), svcCt);
        }
    }

    public IReadOnlyList<ProviderAvailability> GetProviderAvailabilities() => _router.GetAvailabilities();
    public bool IsCurrentEngineWarm() => _router.IsEngineWarm(_settings.Current);
    public bool SupportsWebSearch() => _router.SupportsWebSearch(_settings.Current);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _disposeCts.Cancel();
        _disposeCts.Dispose();
    }

    private InFlightLookupEntry GetOrStartInFlight(
        CaptureContext ctx, AppSettings cfg, CancellationToken svcCt,
        bool preload, Action<string>? onPartial, Action<string>? onStatus, Action<UnfoldDefinition>? onPreliminary)
    {
        string topic = string.IsNullOrWhiteSpace(ctx.TopicHint) ? ctx.SourceAppTitle : ctx.TopicHint;
        string key = DefinitionCacheStore.BuildKey(
            ctx.Term, topic, cfg.ShowQuickExample, cfg.ShowOfficialDocsLink, cfg.ShowAskDeeperButton, cfg.OutputLanguage);

        while (true)
        {
            svcCt.ThrowIfCancellationRequested();

            if (_inFlight.TryGetValue(key, out InFlightLookupEntry? cur))
            {
                if (cur.TryAttachWaiter(preload, onPartial, onPreliminary, out var listener, out string? replayPartial, out UnfoldDefinition? replayPreliminary))
                {
                    if (replayPreliminary is not null)
                    {
                        try { onPreliminary!(replayPreliminary); }
                        catch (Exception) { }
                    }
                    else if (listener is not null && !string.IsNullOrEmpty(replayPartial))
                    {
                        listener.Deliver(replayPartial);
                    }

                    if (onStatus is not null) _status.AddOrUpdate(cur, onStatus, (_, c) => c + onStatus);
                    return cur;
                }

                _inFlight.TryRemove(KeyValuePair.Create(key, cur));
                continue;
            }

            // Track active waiters so abandoned lookups cancel when zero waiters remain.
            var entry = new InFlightLookupEntry(svcCt, preload, onPartial, onPreliminary);
            if (onStatus is not null) _status.AddOrUpdate(entry, onStatus, (_, c) => c + onStatus);

            if (_inFlight.TryAdd(key, entry))
            {
                _ = RunInFlightAsync(key, ctx, cfg, entry);
                return entry;
            }

            _status.TryRemove(entry, out _);
            entry.EntryCts.Dispose();
        }
    }

    private async Task RunInFlightAsync(string key, CaptureContext ctx, AppSettings cfg, InFlightLookupEntry entry)
    {
        try
        {
            UnfoldDefinition res = await ExecuteLookupAsync(ctx, cfg, entry, entry.EntryCts.Token).ConfigureAwait(false);
            entry.Tcs.TrySetResult(res);
        }
        catch (OperationCanceledException ex) { entry.Tcs.TrySetCanceled(ex.CancellationToken); }
        catch (Exception ex) { entry.Tcs.TrySetException(ex); }
        finally
        {
            _inFlight.TryRemove(KeyValuePair.Create(key, entry));
            _status.TryRemove(entry, out _);
            entry.DisposeEntry();
        }
    }

    private async Task<UnfoldDefinition> ExecuteLookupAsync(
        CaptureContext ctx, AppSettings cfg, InFlightLookupEntry entry, CancellationToken ct)
    {
        void Notify(string s)
        {
            if (string.IsNullOrEmpty(s) || !_status.TryGetValue(entry, out Action<string>? cb)) return;
            try { cb(s); } catch (Exception) { }
        }

        var pass1 = await RunProviderAsync(
            ctx, cfg, web: false, entry.TryAbortIfPreloadOnly, entry.NotifyPartialSummary, Notify, ct).ConfigureAwait(false);

        var pass1Def = pass1.Definition;
        string term = !string.IsNullOrWhiteSpace(pass1Def.Term) ? pass1Def.Term : ctx.Term;
        bool shouldAutoSearch = pass1Def.NeedsWebSearch && cfg.AllowWebSearch
            && _router.SupportsWebSearch(cfg) && !IsTrivialNoiseTerm(term) && !entry.IsPreloadOnly;

        if (!shouldAutoSearch)
        {
            if (!pass1Def.NeedsWebSearch) CacheResult(pass1Def, ctx.TopicHint, cfg);
            return pass1Def;
        }

        entry.NotifyPreliminaryDefinition(pass1Def);
        Notify("Searching web...");
        try
        {
            var pass2 = await RunProviderAsync(
                ctx with { Term = term }, cfg, web: true, entry.TryAbortIfPreloadOnly,
                onPartial: null, Notify, ct).ConfigureAwait(false);

            var pass2Def = pass2.Definition;
            if (pass2Def.FoundWebInfo)
            {
                var webDef = pass2Def with { UsedWebSearch = true, FoundWebInfo = true, NeedsWebSearch = false };
                CacheResult(webDef, ctx.TopicHint, cfg);
                PreloadRelatedTerms(webDef, ctx.SourceAppTitle);
                return webDef;
            }

            var contextDef = pass1Def with { NeedsWebSearch = false, UsedWebSearch = true, FoundWebInfo = false };
            PreloadRelatedTerms(contextDef, ctx.SourceAppTitle);
            return contextDef;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            return pass1Def with { NeedsWebSearch = false, UsedWebSearch = true, FoundWebInfo = false };
        }
    }

    private async Task<ProviderExecutionResult> RunProviderAsync(
        CaptureContext ctx, AppSettings cfg, bool web, Func<bool> tryAbort,
        Action<string>? onPartial, Action<string>? onStatus, CancellationToken ct)
    {
        long t0 = Stopwatch.GetTimestamp(), qMs = 0, p0 = 0;
        (string P, string M)? info = null;

        try
        {
            var exec = await _limiter.ExecuteAsync(tryAbort, (w, token) =>
            {
                qMs = w;
                if (_debug.IsEnabled) info = LookupDebugRecorder.ResolveProviderAndModel(_router, cfg);
                p0 = Stopwatch.GetTimestamp();
                return _router.ExplainAsync(ctx, cfg, onPartial, token, web, onStatus);
            }, ct).ConfigureAwait(false);

            long ms = (long)Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            if (!web) LookupDebugRecorder.RecordAiSuccess(_debug, ctx, exec, qMs, ctx.CaptureMs + ms);
            else RecordWebSearch(ctx, cfg, exec, "", "", null, qMs, exec.ProviderMs, ms);
            return exec;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            long ms = (long)Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            long wMs = p0 == 0 ? ms : qMs, pMs = p0 == 0 ? 0 : (long)Stopwatch.GetElapsedTime(p0).TotalMilliseconds;
            (string p, string m) = info ?? (_debug.IsEnabled
                ? LookupDebugRecorder.ResolveProviderAndModel(_router, cfg) : ("", ""));

            if (!web) LookupDebugRecorder.RecordAiFailure(_debug, ctx, cfg, p, m, ex.Message, wMs, pMs, ctx.CaptureMs + ms);
            else RecordWebSearch(ctx, cfg, null, p, m, ex.Message, wMs, pMs, ms);
            throw;
        }
    }

    private void RecordWebSearch(
        CaptureContext ctx, AppSettings cfg, ProviderExecutionResult? exec,
        string p, string m, string? err, long qMs, long pMs, long tMs)
    {
        bool ok = exec is not null;
        var u = exec is null ? TokenUsage.ZeroExact : exec.Usage ?? new TokenUsage(
            DebugLogStore.EstimateTokens(exec.SystemPrompt) + DebugLogStore.EstimateTokens(exec.UserPrompt),
            0, 0, DebugLogStore.EstimateTokens(exec.RawResponse), null, false);

        if (!_debug.IsEnabled) { _debug.RecordUsageOnly("WebSearch", u, false, ok); return; }

        _debug.Record(new DebugRequestRecord(
            Guid.NewGuid(), DateTimeOffset.UtcNow, "WebSearch", ctx.Term, ctx.SourceAppTitle, ctx.CaptureSource,
            exec?.Definition.ProviderUsed ?? p, exec?.ModelUsed ?? m,
            exec?.EffortUsed ?? cfg.EffortLevel, exec?.SpeedTierUsed ?? cfg.SpeedTier.ToString(),
            false, ok, err, 0, qMs, exec?.ProviderMs ?? pMs, tMs,
            u.InputTokens, u.CacheReadTokens, u.CacheWriteTokens, u.OutputTokens, u.CostUsd, u.IsExact,
            exec?.SystemPrompt ?? "", exec?.UserPrompt ?? "", exec?.RawResponse ?? ""));
    }

    private UnfoldDefinition? TryGetCached(string term, string topic, AppSettings cfg) =>
        _cache.TryGet(term, topic, cfg.ShowQuickExample, cfg.ShowOfficialDocsLink, cfg.ShowAskDeeperButton, cfg.OutputLanguage);

    private void CacheResult(UnfoldDefinition def, string? hint, AppSettings cfg)
    {
        // Caching is best-effort; transient disk locks must not fail a completed lookup.
        void Put(UnfoldDefinition d) =>
            TryCacheIo(() => _cache.Put(d, cfg.ShowQuickExample, cfg.ShowOfficialDocsLink, cfg.ShowAskDeeperButton, cfg.OutputLanguage));

        Put(def);
        if (string.IsNullOrWhiteSpace(hint)) return;
        string nh = KnownWordsStore.NormalizeTerm(hint);
        if (nh.Length > 0 && !string.Equals(nh, KnownWordsStore.NormalizeTerm(def.Topic), StringComparison.Ordinal))
            Put(def with { Topic = hint.Trim() });
    }

    private static void TryCacheIo(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsTrivialNoiseTerm(string? term)
    {
        if (string.IsNullOrWhiteSpace(term)) return true;
        string s = term.Trim();
        if (s.Length < 2) return true;
        for (int i = 0; i < s.Length; i++)
            if (char.IsLetter(s[i])) return false;
        return true;
    }

    private async Task PreloadTermAsync(CaptureContext ctx, AppSettings cfg, CancellationToken svcCt)
    {
        bool held = false;
        try
        {
            await _preloadGate.WaitAsync(svcCt).ConfigureAwait(false);
            held = true;
            if (svcCt.IsCancellationRequested) return;
            if (!string.IsNullOrWhiteSpace(ctx.TopicHint) && TryGetCached(ctx.Term, ctx.TopicHint, cfg) is not null) return;
            if (!_limiter.HasPreloadBudget()) return;

            var entry = GetOrStartInFlight(ctx, cfg, svcCt, preload: true, null, null, null);
            await entry.WaitAsync(null, null, svcCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
        finally { if (held) _preloadGate.Release(); }
    }

    private void DetachStatus(InFlightLookupEntry entry, Action<string>? cb)
    {
        if (cb is null) return;
        while (_status.TryGetValue(entry, out Action<string>? cur))
        {
            Action<string>? next = cur - cb;
            if (next is null) { if (_status.TryRemove(KeyValuePair.Create(entry, cur))) return; }
            else if (_status.TryUpdate(entry, next, cur)) return;
        }
    }

    private CancellationToken GetServiceToken() =>
        TryGetServiceToken(out CancellationToken token) ? token : throw new ObjectDisposedException(nameof(UnfoldLookupService));

    private bool TryGetServiceToken(out CancellationToken token)
    {
        if (Volatile.Read(ref _disposed) != 0) { token = default; return false; }
        try { token = _disposeCts.Token; return true; }
        catch (ObjectDisposedException) { token = default; return false; }
    }
}
