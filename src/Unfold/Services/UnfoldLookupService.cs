using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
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

    public bool TryGetCached(CaptureContext context, out UnfoldDefinition? definition)
    {
        ArgumentNullException.ThrowIfNull(context);
        return LookupContextKeyHelper.TryGetCachedCore(_cache, _debug, context, _settings.Current, out definition);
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
        if (LookupContextKeyHelper.TryGetCachedCore(_cache, _debug, context, cfg, out UnfoldDefinition? cached))
            return cached!;

        var entry = GetOrStartInFlight(
            LookupContextKeyHelper.BuildInFlightKey(context, cfg),
            svcCt, false, onPartialSummary, onStatusChanged, onPreliminaryDefinition,
            (e, ct) => ExecuteLookupAsync(context, cfg, e, ct));
        try { return await entry.WaitAsync(onPartialSummary, onPreliminaryDefinition, cancellationToken).ConfigureAwait(false); }
        finally { DetachStatus(entry, onStatusChanged); }
    }

    public async Task<UnfoldDefinition> SearchWebAsync(
        CaptureContext context, CancellationToken cancellationToken,
        Action<string>? onPartialSummary = null, Action<string>? onStatusChanged = null,
        UnfoldDefinition? fallbackPass1 = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        CancellationToken svcCt = GetServiceToken();
        cancellationToken.ThrowIfCancellationRequested();

        var cfg = _settings.Current;
        if (!_router.SupportsWebSearch(cfg))
            throw new InvalidOperationException("Web search is only available with Claude or Codex.");

        onStatusChanged?.Invoke("Searching web...");
        var entry = GetOrStartInFlight(
            LookupContextKeyHelper.BuildInFlightKey(context, cfg, isWebSearch: true),
            svcCt, false, onPartialSummary, onStatusChanged, null,
            (e, ct) => ExecuteWebSearchAsync(context, cfg, e, fallbackPass1, ct));
        try { return await entry.WaitAsync(onPartialSummary, null, cancellationToken).ConfigureAwait(false); }
        finally { DetachStatus(entry, onStatusChanged); }
    }

    public void SavePreferredDefinition(UnfoldDefinition preferred, string? topicHint = null, UnfoldDefinition? superseded = null)
    {
        ArgumentNullException.ThrowIfNull(preferred);
        LookupContextKeyHelper.SavePreferredDefinition(_cache, _settings.Current, preferred, topicHint, superseded);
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

    public bool ShouldAutoUpgradeCached(UnfoldDefinition cached) =>
        LookupContextKeyHelper.ShouldAutoUpgradeCached(cached, _settings.Current, SupportsWebSearch());

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _disposeCts.Cancel();
        _disposeCts.Dispose();
    }

    private InFlightLookupEntry GetOrStartInFlight(
        string key, CancellationToken svcCt, bool preload,
        Action<string>? onPartial, Action<string>? onStatus, Action<UnfoldDefinition>? onPreliminary,
        Func<InFlightLookupEntry, CancellationToken, Task<UnfoldDefinition>> execute)
    {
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

            var entry = new InFlightLookupEntry(svcCt, preload, onPartial, onPreliminary);
            if (onStatus is not null) _status.AddOrUpdate(entry, onStatus, (_, c) => c + onStatus);

            if (_inFlight.TryAdd(key, entry))
            {
                _ = RunInFlightAsync(key, entry, execute);
                return entry;
            }

            _status.TryRemove(entry, out _);
            entry.EntryCts.Dispose();
        }
    }

    private async Task RunInFlightAsync(
        string key, InFlightLookupEntry entry,
        Func<InFlightLookupEntry, CancellationToken, Task<UnfoldDefinition>> execute)
    {
        try
        {
            UnfoldDefinition res = await execute(entry, entry.EntryCts.Token).ConfigureAwait(false);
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
        void Notify(string s) => NotifyStatus(entry, s);
        string? contextKey = LookupContextKeyHelper.GetExternalContextKey(ctx);

        var pass1 = await RunProviderAsync(
            ctx, cfg, web: false, entry.TryAbortIfPreloadOnly, entry.TryAbortPass1BeforeStartOrMarkStarted,
            entry.NotifyPartialSummary, Notify, ct).ConfigureAwait(false);

        var pass1Def = pass1.Definition;
        string term = !string.IsNullOrWhiteSpace(pass1Def.Term) ? pass1Def.Term : ctx.Term;
        bool shouldAutoSearch = pass1Def.NeedsWebSearch && cfg.AllowWebSearch
            && _router.SupportsWebSearch(cfg) && !LookupContextKeyHelper.IsTrivialNoiseTerm(term)
            && !entry.IsPreloadOnly && entry.HasActiveUserWaiters;

        if (!shouldAutoSearch)
        {
            LookupContextKeyHelper.CacheResult(_cache, pass1Def, ctx.TopicHint, contextKey, cfg, ctx.Term);
            return pass1Def;
        }

        entry.NotifyPreliminaryDefinition(pass1Def);
        Notify("Searching web...");
        try
        {
            var pass2 = await RunProviderAsync(
                ctx with { Term = term }, cfg, web: true, entry.TryAbortIfPreloadOnly, entry.TryAbortPass2BeforeStartOrMarkStarted,
                onPartial: null, Notify, ct).ConfigureAwait(false);

            var pass2Def = pass2.Definition;
            if (pass2Def.FoundWebInfo)
            {
                var webDef = pass2Def with { UsedWebSearch = true, FoundWebInfo = true, NeedsWebSearch = false };
                LookupContextKeyHelper.CacheResult(_cache, webDef, ctx.TopicHint, contextKey, cfg, ctx.Term);
                PreloadRelatedTerms(webDef, ctx.SourceAppTitle);
                return webDef;
            }

            var contextDef = pass1Def with { NeedsWebSearch = false, UsedWebSearch = true, FoundWebInfo = false };
            LookupContextKeyHelper.CacheResult(_cache, contextDef, ctx.TopicHint, contextKey, cfg, ctx.Term);
            PreloadRelatedTerms(contextDef, ctx.SourceAppTitle);
            return contextDef;
        }
        catch (Exception) when (!_disposeCts.IsCancellationRequested)
        {
            LookupContextKeyHelper.CacheResult(_cache, pass1Def, ctx.TopicHint, contextKey, cfg, ctx.Term);
            return pass1Def;
        }
    }

    private async Task<UnfoldDefinition> ExecuteWebSearchAsync(
        CaptureContext ctx, AppSettings cfg, InFlightLookupEntry entry, UnfoldDefinition? fallbackPass1, CancellationToken ct)
    {
        void Notify(string s) => NotifyStatus(entry, s);
        CaptureContext promptCtx = fallbackPass1 is not null && !string.IsNullOrWhiteSpace(fallbackPass1.Term)
            ? ctx with { Term = fallbackPass1.Term }
            : ctx;

        var exec = await RunProviderAsync(
            promptCtx, cfg, web: true, static () => false, entry.TryAbortPass1BeforeStartOrMarkStarted,
            onPartial: null, Notify, ct).ConfigureAwait(false);

        var def = exec.Definition with { UsedWebSearch = true, NeedsWebSearch = false };
        if (def.FoundWebInfo)
        {
            string? contextKey = LookupContextKeyHelper.GetExternalContextKey(ctx);
            List<string>? extraKeys = LookupContextKeyHelper.RemoveSupersededContextKeys(_cache, cfg, def, ctx.TopicHint, fallbackPass1);
            LookupContextKeyHelper.CacheResult(_cache, def, ctx.TopicHint, contextKey, cfg, ctx.Term, extraKeys);
            PreloadRelatedTerms(def, ctx.SourceAppTitle);
        }
        else if (fallbackPass1 is not null)
        {
            string? contextKey = LookupContextKeyHelper.GetExternalContextKey(ctx);
            var unmatched = fallbackPass1 with { NeedsWebSearch = false, UsedWebSearch = true, FoundWebInfo = false };
            LookupContextKeyHelper.CacheResult(_cache, unmatched, ctx.TopicHint, contextKey, cfg, ctx.Term);
        }

        return def;
    }

    private async Task<ProviderExecutionResult> RunProviderAsync(
        CaptureContext ctx, AppSettings cfg, bool web,
        Func<bool> tryAbortIfPreloadOnly, Func<bool> tryAbortBeforeStart,
        Action<string>? onPartial, Action<string>? onStatus, CancellationToken ct)
    {
        long t0 = Stopwatch.GetTimestamp(), qMs = 0, p0 = 0;
        bool providerStarted = false;
        (string P, string M)? info = null;

        try
        {
            IUnfoldProvider provider = _router.ResolveActiveProvider(cfg);
            var exec = await _limiter.ExecuteAsync(tryAbortIfPreloadOnly, tryAbortBeforeStart, (w, token) =>
            {
                providerStarted = true;
                qMs = w;
                if (_debug.IsEnabled) info = LookupDebugRecorder.ResolveProviderAndModel(_router, cfg);
                p0 = Stopwatch.GetTimestamp();
                return provider.ExplainAsync(ctx, cfg, onPartial, token, web, onStatus);
            }, ct).ConfigureAwait(false);

            long ms = (long)Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            if (!web) LookupDebugRecorder.RecordAiSuccess(_debug, ctx, exec, qMs, ctx.CaptureMs + ms);
            else LookupContextKeyHelper.RecordWebSearch(_debug, ctx, cfg, exec, "", "", null, qMs, exec.ProviderMs, ms);
            return exec;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            long ms = (long)Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            long wMs = p0 == 0 ? ms : qMs, pMs = p0 == 0 ? 0 : (long)Stopwatch.GetElapsedTime(p0).TotalMilliseconds;
            (string p, string m) = info ?? (_debug.IsEnabled
                ? LookupDebugRecorder.ResolveProviderAndModel(_router, cfg) : ("", ""));

            if (!web) LookupDebugRecorder.RecordAiFailure(_debug, ctx, cfg, p, m, ex.Message, wMs, pMs, ctx.CaptureMs + ms, providerStarted);
            else LookupContextKeyHelper.RecordWebSearch(_debug, ctx, cfg, null, p, m, ex.Message, wMs, pMs, ms, providerStarted);
            throw;
        }
    }

    private UnfoldDefinition? TryGetCached(string term, string topic, AppSettings cfg) =>
        _cache.TryGet(term, topic, cfg.ShowQuickExample, cfg.ShowOfficialDocsLink, cfg.ShowAskDeeperButton, cfg.OutputLanguage);

    private void NotifyStatus(InFlightLookupEntry entry, string status)
    {
        if (string.IsNullOrEmpty(status) || !_status.TryGetValue(entry, out Action<string>? cb)) return;
        try { cb(status); } catch (Exception) { }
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

            var entry = GetOrStartInFlight(
                LookupContextKeyHelper.BuildInFlightKey(ctx, cfg),
                svcCt, preload: true, null, null, null,
                (e, ct) => ExecuteLookupAsync(ctx, cfg, e, ct));
            await entry.WaitAsync(null, null, svcCt, isPreload: true).ConfigureAwait(false);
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
