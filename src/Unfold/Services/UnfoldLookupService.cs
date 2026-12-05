using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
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
    private const int MaxCliRequestsPerMinute = 15;
    private const int MinRemainingSlotsForPreload = 5;
    private const long CliRollingWindowMs = 60_000;
    private const int MinCliSpacingMs = 400;
    private const string RateLimitExceededMessage =
        "Pausing briefly to stay well within your AI plan limits. Try again in a few seconds.";

    private readonly SettingsStore _settingsStore;
    private readonly KnownWordsStore _knownWordsStore;
    private readonly DefinitionCacheStore _cacheStore;
    private readonly ProviderRouter _providerRouter;
    private readonly ConcurrentDictionary<string, InFlightEntry> _inFlight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _preloadGate = new(MaxConcurrentPreloads, MaxConcurrentPreloads);
    private readonly SemaphoreSlim _cliGate = new(1, 1);
    private readonly object _rateLock = new();
    private readonly Queue<long> _cliRequestTimestamps = new(MaxCliRequestsPerMinute);
    private readonly CancellationTokenSource _disposeCts = new();
    private long _lastCliCallCompletedTick;
    private bool _hasCompletedCliCall;
    private int _disposed;

    public UnfoldLookupService(
        SettingsStore settingsStore,
        KnownWordsStore knownWordsStore,
        DefinitionCacheStore cacheStore,
        ProviderRouter providerRouter)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _knownWordsStore = knownWordsStore ?? throw new ArgumentNullException(nameof(knownWordsStore));
        _cacheStore = cacheStore ?? throw new ArgumentNullException(nameof(cacheStore));
        _providerRouter = providerRouter ?? throw new ArgumentNullException(nameof(providerRouter));
    }

    public Task WarmUpAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _providerRouter.WarmUpActiveAsync(_settingsStore.Current, cancellationToken);
    }

    public async Task<UnfoldDefinition> LookupAsync(CaptureContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        CancellationToken serviceToken = GetServiceToken();
        cancellationToken.ThrowIfCancellationRequested();

        AppSettings settings = _settingsStore.Current;
        if (!string.IsNullOrWhiteSpace(context.TopicHint))
        {
            UnfoldDefinition? cached = _cacheStore.TryGet(
                context.Term, context.TopicHint, settings.ShowQuickExample,
                settings.ShowOfficialDocsLink, settings.ShowAskDeeperButton);

            if (cached is not null)
            {
                return cached;
            }
        }

        InFlightEntry entry = GetOrStartInFlight(context, settings, serviceToken, isPreload: false);
        return await WaitForEntryAsync(entry, cancellationToken).ConfigureAwait(false);
    }

    public void PreloadRelatedTerms(UnfoldDefinition parentDefinition, string sourceAppTitle)
    {
        ArgumentNullException.ThrowIfNull(parentDefinition);

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        AppSettings settings = _settingsStore.Current;
        if (!settings.PreloadNestedTerms ||
            parentDefinition.RelatedTerms is null ||
            parentDefinition.RelatedTerms.Count == 0)
        {
            return;
        }

        if (!TryGetServiceToken(out CancellationToken serviceToken) || serviceToken.IsCancellationRequested)
        {
            return;
        }

        if (!HasPreloadBudget())
        {
            return;
        }

        var candidates = new List<string>(MaxPreloadTermsPerDefinition);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string cleanSourceAppTitle = sourceAppTitle ?? string.Empty;

        foreach (string rawTerm in parentDefinition.RelatedTerms)
        {
            string normalized = KnownWordsStore.NormalizeTerm(rawTerm);
            if (normalized.Length == 0 || !seen.Add(normalized) || _knownWordsStore.IsKnown(rawTerm))
            {
                continue;
            }

            if (_cacheStore.TryGet(
                    rawTerm, parentDefinition.Topic, settings.ShowQuickExample,
                    settings.ShowOfficialDocsLink, settings.ShowAskDeeperButton) is not null)
            {
                continue;
            }

            candidates.Add(rawTerm.Trim());
            if (candidates.Count >= MaxPreloadTermsPerDefinition)
            {
                break;
            }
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _disposeCts.Cancel();
        _disposeCts.Dispose();
    }

    private InFlightEntry GetOrStartInFlight(
        CaptureContext context,
        AppSettings settings,
        CancellationToken serviceToken,
        bool isPreload)
    {
        string topicScope = string.IsNullOrWhiteSpace(context.TopicHint)
            ? context.SourceAppTitle
            : context.TopicHint;

        string key = DefinitionCacheStore.BuildKey(
            context.Term, topicScope, settings.ShowQuickExample,
            settings.ShowOfficialDocsLink, settings.ShowAskDeeperButton);

        while (true)
        {
            serviceToken.ThrowIfCancellationRequested();

            if (_inFlight.TryGetValue(key, out InFlightEntry? existing))
            {
                bool attached = false;
                lock (existing.Gate)
                {
                    if (!existing.IsDisposed && !existing.IsCanceled && !existing.EntryCts.IsCancellationRequested)
                    {
                        existing.ActiveWaiters++;
                        if (!isPreload)
                        {
                            existing.IsPreloadOnly = false;
                        }

                        attached = true;
                    }
                }

                if (attached)
                {
                    return existing;
                }

                _inFlight.TryRemove(KeyValuePair.Create(key, existing));
                continue;
            }

            // Track active waiters so abandoned lookups cancel when zero waiters remain.
            var created = new InFlightEntry(serviceToken, isPreload);
            if (_inFlight.TryAdd(key, created))
            {
                _ = RunInFlightAsync(key, context, settings, created);
                return created;
            }

            created.EntryCts.Dispose();
        }
    }

    private static async Task<UnfoldDefinition> WaitForEntryAsync(
        InFlightEntry entry,
        CancellationToken callerCancellationToken)
    {
        try
        {
            return await entry.Tcs.Task.WaitAsync(callerCancellationToken).ConfigureAwait(false);
        }
        finally
        {
            DetachWaiter(entry);
        }
    }

    private static void DetachWaiter(InFlightEntry entry)
    {
        bool shouldCancel = false;
        lock (entry.Gate)
        {
            entry.ActiveWaiters--;
            if (entry.ActiveWaiters == 0 && !entry.Tcs.Task.IsCompleted && !entry.IsCanceled && !entry.IsDisposed)
            {
                entry.IsCanceled = true;
                shouldCancel = true;
            }
        }

        if (shouldCancel)
        {
            try
            {
                entry.EntryCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task RunInFlightAsync(
        string key,
        CaptureContext context,
        AppSettings settings,
        InFlightEntry entry)
    {
        try
        {
            UnfoldDefinition result = await ExecuteLookupAsync(
                    context, settings, entry.TryAbortIfPreloadOnly, entry.EntryCts.Token)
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
            lock (entry.Gate)
            {
                entry.IsDisposed = true;
                entry.EntryCts.Dispose();
            }
        }
    }

    private async Task<UnfoldDefinition> ExecuteLookupAsync(
        CaptureContext context,
        AppSettings settings,
        Func<bool> tryAbortIfPreloadOnly,
        CancellationToken cancellationToken)
    {
        string[] knownTerms = _knownWordsStore.GetAll()
            .Select(static entry => entry.NormalizedTerm)
            .ToArray();

        UnfoldDefinition definition = await ExplainWithRateGuardAsync(
                context, settings, knownTerms, tryAbortIfPreloadOnly, cancellationToken)
            .ConfigureAwait(false);

        _cacheStore.Put(
            definition, settings.ShowQuickExample,
            settings.ShowOfficialDocsLink, settings.ShowAskDeeperButton);

        if (!string.IsNullOrWhiteSpace(context.TopicHint))
        {
            string normalizedHint = KnownWordsStore.NormalizeTerm(context.TopicHint);
            string normalizedReturnedTopic = KnownWordsStore.NormalizeTerm(definition.Topic);
            if (normalizedHint.Length > 0 &&
                !string.Equals(normalizedHint, normalizedReturnedTopic, StringComparison.Ordinal))
            {
                _cacheStore.Put(
                    definition with { Topic = context.TopicHint.Trim() },
                    settings.ShowQuickExample, settings.ShowOfficialDocsLink, settings.ShowAskDeeperButton);
            }
        }

        return definition;
    }

    private async Task PreloadTermAsync(
        CaptureContext context,
        AppSettings settings,
        CancellationToken serviceToken)
    {
        bool acquired = false;
        try
        {
            await _preloadGate.WaitAsync(serviceToken).ConfigureAwait(false);
            acquired = true;

            if (serviceToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(context.TopicHint) &&
                _cacheStore.TryGet(
                    context.Term, context.TopicHint, settings.ShowQuickExample,
                    settings.ShowOfficialDocsLink, settings.ShowAskDeeperButton) is not null)
            {
                return;
            }

            if (!HasPreloadBudget())
            {
                return;
            }

            InFlightEntry entry = GetOrStartInFlight(context, settings, serviceToken, isPreload: true);
            await WaitForEntryAsync(entry, serviceToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // Background preloads are best-effort; never surface unhandled exceptions.
        }
        finally
        {
            if (acquired)
            {
                _preloadGate.Release();
            }
        }
    }

    private async Task<UnfoldDefinition> ExplainWithRateGuardAsync(
        CaptureContext context,
        AppSettings settings,
        string[] knownTerms,
        Func<bool> tryAbortIfPreloadOnly,
        CancellationToken cancellationToken)
    {
        bool gateAcquired = false;
        bool callStarted = false;
        try
        {
            await _cliGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateAcquired = true;

            int delayMs = PrepareCliCallSlot();
            while (delayMs > 0)
            {
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
                delayMs = GetRemainingSpacingMs();
            }

            RecordCliCallStart(tryAbortIfPreloadOnly);
            callStarted = true;

            return await _providerRouter
                .ExplainAsync(context, settings, knownTerms, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            if (callStarted)
            {
                lock (_rateLock)
                {
                    _lastCliCallCompletedTick = Environment.TickCount64;
                    _hasCompletedCliCall = true;
                }
            }

            if (gateAcquired)
            {
                _cliGate.Release();
            }
        }
    }

    private int PrepareCliCallSlot()
    {
        lock (_rateLock)
        {
            long now = Environment.TickCount64;
            PruneExpiredTimestampsLocked(now);
            if (_cliRequestTimestamps.Count >= MaxCliRequestsPerMinute)
            {
                throw new InvalidOperationException(RateLimitExceededMessage);
            }

            return GetRemainingSpacingMsLocked(now);
        }
    }

    private int GetRemainingSpacingMs()
    {
        lock (_rateLock)
        {
            return GetRemainingSpacingMsLocked(Environment.TickCount64);
        }
    }

    private int GetRemainingSpacingMsLocked(long now)
    {
        if (!_hasCompletedCliCall)
        {
            return 0;
        }

        long elapsed = now - _lastCliCallCompletedTick;
        return elapsed >= MinCliSpacingMs ? 0 : (int)(MinCliSpacingMs - elapsed);
    }

    private void RecordCliCallStart(Func<bool> tryAbortIfPreloadOnly)
    {
        lock (_rateLock)
        {
            long now = Environment.TickCount64;
            PruneExpiredTimestampsLocked(now);
            int remaining = MaxCliRequestsPerMinute - _cliRequestTimestamps.Count;
            if (remaining < MinRemainingSlotsForPreload && tryAbortIfPreloadOnly())
            {
                throw new OperationCanceledException();
            }

            if (remaining <= 0)
            {
                throw new InvalidOperationException(RateLimitExceededMessage);
            }

            _cliRequestTimestamps.Enqueue(now);
        }
    }

    private bool HasPreloadBudget()
    {
        lock (_rateLock)
        {
            PruneExpiredTimestampsLocked(Environment.TickCount64);
            int remainingSlots = MaxCliRequestsPerMinute - _cliRequestTimestamps.Count;
            return remainingSlots >= MinRemainingSlotsForPreload;
        }
    }

    private void PruneExpiredTimestampsLocked(long now)
    {
        while (_cliRequestTimestamps.Count > 0 && now - _cliRequestTimestamps.Peek() >= CliRollingWindowMs)
        {
            _cliRequestTimestamps.Dequeue();
        }
    }

    private CancellationToken GetServiceToken()
    {
        if (!TryGetServiceToken(out CancellationToken token))
        {
            throw new ObjectDisposedException(nameof(UnfoldLookupService));
        }

        return token;
    }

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

    private sealed class InFlightEntry
    {
        public InFlightEntry(CancellationToken serviceToken, bool isPreloadOnly)
        {
            Tcs = new TaskCompletionSource<UnfoldDefinition>(TaskCreationOptions.RunContinuationsAsynchronously);
            EntryCts = CancellationTokenSource.CreateLinkedTokenSource(serviceToken);
            Gate = new object();
            ActiveWaiters = 1;
            IsPreloadOnly = isPreloadOnly;
        }

        public TaskCompletionSource<UnfoldDefinition> Tcs { get; }
        public CancellationTokenSource EntryCts { get; }
        public object Gate { get; }
        public int ActiveWaiters;
        public bool IsPreloadOnly;
        public bool IsCanceled;
        public bool IsDisposed;

        public bool TryAbortIfPreloadOnly()
        {
            lock (Gate)
            {
                if (!IsPreloadOnly)
                {
                    return false;
                }

                IsCanceled = true;
                return true;
            }
        }
    }
}
