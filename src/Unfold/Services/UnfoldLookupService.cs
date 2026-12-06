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
    private const int MaxConcurrentPreloads = 1;
    private const int MaxPreloadTermsPerDefinition = 2;

    private readonly SettingsStore _settingsStore;
    private readonly KnownWordsStore _knownWordsStore;
    private readonly DefinitionCacheStore _cacheStore;
    private readonly ProviderRouter _providerRouter;
    private readonly DebugLogStore _debugLogStore;
    private readonly CliRateLimiter _rateLimiter = new();
    private readonly ConcurrentDictionary<string, InFlightLookupEntry> _inFlight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _preloadGate = new(MaxConcurrentPreloads, MaxConcurrentPreloads);
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;

    public UnfoldLookupService(
        SettingsStore settingsStore,
        KnownWordsStore knownWordsStore,
        DefinitionCacheStore cacheStore,
        ProviderRouter providerRouter,
        DebugLogStore debugLogStore)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _knownWordsStore = knownWordsStore ?? throw new ArgumentNullException(nameof(knownWordsStore));
        _cacheStore = cacheStore ?? throw new ArgumentNullException(nameof(cacheStore));
        _providerRouter = providerRouter ?? throw new ArgumentNullException(nameof(providerRouter));
        _debugLogStore = debugLogStore ?? throw new ArgumentNullException(nameof(debugLogStore));
    }

    public Task WarmUpAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _providerRouter.WarmUpActiveAsync(_settingsStore.Current, cancellationToken);
    }

    public async Task<UnfoldDefinition> LookupAsync(
        CaptureContext context,
        CancellationToken cancellationToken,
        Action<string>? onPartialSummary = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        CancellationToken serviceToken = GetServiceToken();
        cancellationToken.ThrowIfCancellationRequested();

        AppSettings settings = _settingsStore.Current;
        if (!string.IsNullOrWhiteSpace(context.TopicHint))
        {
            long cacheStart = Stopwatch.GetTimestamp();
            UnfoldDefinition? cached = _cacheStore.TryGet(
                context.Term, context.TopicHint, settings.ShowQuickExample,
                settings.ShowOfficialDocsLink, settings.ShowAskDeeperButton, settings.OutputLanguage);

            if (cached is not null)
            {
                long cacheMs = (long)Stopwatch.GetElapsedTime(cacheStart).TotalMilliseconds;
                LookupDebugRecorder.RecordCacheHit(_debugLogStore, context, settings, cached, cacheMs);

                return cached;
            }
        }

        InFlightLookupEntry entry = GetOrStartInFlight(context, settings, serviceToken, isPreload: false, onPartialSummary);
        return await entry.WaitAsync(onPartialSummary, cancellationToken).ConfigureAwait(false);
    }

    public void PreloadRelatedTerms(UnfoldDefinition parentDefinition, string sourceAppTitle)
    {
        ArgumentNullException.ThrowIfNull(parentDefinition);
        if (Volatile.Read(ref _disposed) != 0) return;

        AppSettings settings = _settingsStore.Current;
        if (!settings.PreloadNestedTerms ||
            parentDefinition.RelatedTerms is null ||
            parentDefinition.RelatedTerms.Count == 0)
        {
            return;
        }

        if (!TryGetServiceToken(out CancellationToken serviceToken) || serviceToken.IsCancellationRequested) return;
        if (!_rateLimiter.HasPreloadBudget()) return;

        var candidates = new List<string>(MaxPreloadTermsPerDefinition);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string cleanSourceAppTitle = sourceAppTitle ?? string.Empty;

        foreach (string rawTerm in parentDefinition.RelatedTerms)
        {
            string normalized = KnownWordsStore.NormalizeTerm(rawTerm);
            if (normalized.Length == 0 || !seen.Add(normalized) || _knownWordsStore.IsKnown(rawTerm)) continue;

            if (_cacheStore.TryGet(
                    rawTerm, parentDefinition.Topic, settings.ShowQuickExample,
                    settings.ShowOfficialDocsLink, settings.ShowAskDeeperButton, settings.OutputLanguage) is not null)
            {
                continue;
            }

            candidates.Add(rawTerm.Trim());
            if (candidates.Count >= MaxPreloadTermsPerDefinition) break;
        }

        foreach (string term in candidates)
        {
            var preloadContext = new CaptureContext(
                term, parentDefinition.Summary, cleanSourceAppTitle,
                new ScreenPoint(0, 0), CaptureTriggerKind.NestedTerm, parentDefinition.Topic);

            _ = Task.Run(() => PreloadTermAsync(preloadContext, settings, serviceToken), serviceToken);
        }
    }

    public IReadOnlyList<ProviderAvailability> GetProviderAvailabilities()
        => _providerRouter.GetAvailabilities();

    public bool IsCurrentEngineWarm()
        => _providerRouter.IsEngineWarm(_settingsStore.Current);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _disposeCts.Cancel();
        _disposeCts.Dispose();
    }

    private InFlightLookupEntry GetOrStartInFlight(
        CaptureContext context,
        AppSettings settings,
        CancellationToken serviceToken,
        bool isPreload,
        Action<string>? onPartialSummary)
    {
        string topicScope = string.IsNullOrWhiteSpace(context.TopicHint)
            ? context.SourceAppTitle
            : context.TopicHint;

        string key = DefinitionCacheStore.BuildKey(
            context.Term, topicScope, settings.ShowQuickExample,
            settings.ShowOfficialDocsLink, settings.ShowAskDeeperButton, settings.OutputLanguage);

        while (true)
        {
            serviceToken.ThrowIfCancellationRequested();

            if (_inFlight.TryGetValue(key, out InFlightLookupEntry? existing))
            {
                if (existing.TryAttachWaiter(
                        isPreload,
                        onPartialSummary,
                        out InFlightLookupEntry.PartialListener? attachedListener,
                        out string? replayPartial))
                {
                    if (attachedListener is not null && !string.IsNullOrEmpty(replayPartial))
                    {
                        attachedListener.Deliver(replayPartial);
                    }

                    return existing;
                }

                _inFlight.TryRemove(KeyValuePair.Create(key, existing));
                continue;
            }

            // Track active waiters so abandoned lookups cancel when zero waiters remain.
            var created = new InFlightLookupEntry(serviceToken, isPreload, onPartialSummary);
            if (_inFlight.TryAdd(key, created))
            {
                _ = RunInFlightAsync(key, context, settings, created);
                return created;
            }

            created.EntryCts.Dispose();
        }
    }

    private async Task RunInFlightAsync(string key, CaptureContext context, AppSettings settings, InFlightLookupEntry entry)
    {
        try
        {
            UnfoldDefinition result = await ExecuteLookupAsync(
                    context, settings, entry.TryAbortIfPreloadOnly, entry.NotifyPartialSummary, entry.EntryCts.Token)
                .ConfigureAwait(false);
            entry.Tcs.TrySetResult(result);
        }
        catch (OperationCanceledException ex)
        {
            entry.Tcs.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            entry.Tcs.TrySetException(ex);
        }
        finally
        {
            _inFlight.TryRemove(KeyValuePair.Create(key, entry));
            entry.DisposeEntry();
        }
    }

    private async Task<UnfoldDefinition> ExecuteLookupAsync(
        CaptureContext context,
        AppSettings settings,
        Func<bool> tryAbortIfPreloadOnly,
        Action<string> onPartialSummary,
        CancellationToken cancellationToken)
    {
        long lookupStart = Stopwatch.GetTimestamp();
        long queueWaitMs = 0;
        long providerStart = 0;
        (string ProviderName, string ModelName)? targetProvider = null;

        try
        {
            ProviderExecutionResult execution = await _rateLimiter.ExecuteAsync(
                    tryAbortIfPreloadOnly,
                    (measuredQueueWaitMs, token) =>
                    {
                        queueWaitMs = measuredQueueWaitMs;
                        if (_debugLogStore.IsEnabled)
                        {
                            targetProvider = LookupDebugRecorder.ResolveProviderAndModel(_providerRouter, settings);
                        }

                        providerStart = Stopwatch.GetTimestamp();
                        return _providerRouter.ExplainAsync(context, settings, onPartialSummary, token);
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            UnfoldDefinition definition = execution.Definition;
            TryCacheDefinition(definition, settings);

            if (!string.IsNullOrWhiteSpace(context.TopicHint))
            {
                string normalizedHint = KnownWordsStore.NormalizeTerm(context.TopicHint);
                string normalizedReturnedTopic = KnownWordsStore.NormalizeTerm(definition.Topic);
                if (normalizedHint.Length > 0 &&
                    !string.Equals(normalizedHint, normalizedReturnedTopic, StringComparison.Ordinal))
                {
                    TryCacheDefinition(definition with { Topic = context.TopicHint.Trim() }, settings);
                }
            }

            long totalMs = context.CaptureMs + (long)Stopwatch.GetElapsedTime(lookupStart).TotalMilliseconds;
            LookupDebugRecorder.RecordAiSuccess(_debugLogStore, context, execution, queueWaitMs, totalMs);

            return definition;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            long elapsedMs = (long)Stopwatch.GetElapsedTime(lookupStart).TotalMilliseconds;
            long effectiveQueueWaitMs = providerStart == 0 ? elapsedMs : queueWaitMs;
            long providerMs = providerStart == 0
                ? 0
                : (long)Stopwatch.GetElapsedTime(providerStart).TotalMilliseconds;
            (string providerName, string modelName) = targetProvider
                ?? (_debugLogStore.IsEnabled
                    ? LookupDebugRecorder.ResolveProviderAndModel(_providerRouter, settings)
                    : (string.Empty, string.Empty));
            LookupDebugRecorder.RecordAiFailure(
                _debugLogStore, context, settings, providerName, modelName,
                ex.Message, effectiveQueueWaitMs, providerMs, context.CaptureMs + elapsedMs);

            throw;
        }
    }

    private async Task PreloadTermAsync(CaptureContext context, AppSettings settings, CancellationToken serviceToken)
    {
        bool acquired = false;
        try
        {
            await _preloadGate.WaitAsync(serviceToken).ConfigureAwait(false);
            acquired = true;

            if (serviceToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;

            if (!string.IsNullOrWhiteSpace(context.TopicHint) &&
                _cacheStore.TryGet(
                    context.Term, context.TopicHint, settings.ShowQuickExample,
                    settings.ShowOfficialDocsLink, settings.ShowAskDeeperButton, settings.OutputLanguage) is not null)
            {
                return;
            }

            if (!_rateLimiter.HasPreloadBudget()) return;

            InFlightLookupEntry entry = GetOrStartInFlight(
                context, settings, serviceToken, isPreload: true, onPartialSummary: null);
            await entry.WaitAsync(onPartialSummary: null, serviceToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            // Background preloads are best-effort; never surface unhandled exceptions.
        }
        finally
        {
            if (acquired) _preloadGate.Release();
        }
    }

    private void TryCacheDefinition(UnfoldDefinition definition, AppSettings settings)
    {
        try
        {
            _cacheStore.Put(
                definition,
                settings.ShowQuickExample,
                settings.ShowOfficialDocsLink,
                settings.ShowAskDeeperButton,
                settings.OutputLanguage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Caching is best-effort; transient disk locks must not fail a completed lookup.
        }
    }

    private CancellationToken GetServiceToken() =>
        TryGetServiceToken(out CancellationToken token)
            ? token
            : throw new ObjectDisposedException(nameof(UnfoldLookupService));

    private bool TryGetServiceToken(out CancellationToken token)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            token = default;
            return false;
        }

        try
        {
            token = _disposeCts.Token;
            return true;
        }
        catch (ObjectDisposedException)
        {
            token = default;
            return false;
        }
    }
}
