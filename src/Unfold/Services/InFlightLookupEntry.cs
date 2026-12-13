using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;
using Unfold.Providers;
using Unfold.Storage;

namespace Unfold.Services;

internal sealed class InFlightLookupEntry
{
    private readonly object _gate = new();
    private List<PartialListener>? _partialListeners;
    private List<Action<UnfoldDefinition>>? _preliminaryListeners;
    private int _activeUserWaiters;
    private int _activePreloadWaiters;
    private bool _isPreloadOnly;
    private bool _pass1Started;
    private bool _pass2Started;
    private bool _isCanceled;
    private bool _isDisposed;
    private string? _latestPartialSummary;
    private UnfoldDefinition? _preliminaryDefinition;

    public InFlightLookupEntry(
        CancellationToken serviceToken,
        bool isPreloadOnly,
        Action<string>? initialListener,
        Action<UnfoldDefinition>? initialPreliminaryListener = null)
    {
        Tcs = new TaskCompletionSource<UnfoldDefinition>(TaskCreationOptions.RunContinuationsAsynchronously);
        EntryCts = CancellationTokenSource.CreateLinkedTokenSource(serviceToken);
        if (isPreloadOnly) _activePreloadWaiters = 1;
        else _activeUserWaiters = 1;
        _isPreloadOnly = isPreloadOnly;
        if (initialListener is not null)
        {
            _partialListeners = new List<PartialListener>(1) { new PartialListener(initialListener) };
        }

        if (initialPreliminaryListener is not null)
        {
            _preliminaryListeners = new List<Action<UnfoldDefinition>>(1) { initialPreliminaryListener };
        }
    }

    public TaskCompletionSource<UnfoldDefinition> Tcs { get; }
    public CancellationTokenSource EntryCts { get; }
    public bool IsPreloadOnly { get { lock (_gate) return _isPreloadOnly; } }
    public bool HasActiveWaiters { get { lock (_gate) return _activeUserWaiters + _activePreloadWaiters > 0; } }
    public bool HasActiveUserWaiters { get { lock (_gate) return _activeUserWaiters > 0; } }

    public bool TryAttachWaiter(
        bool isPreload,
        Action<string>? onPartialSummary,
        Action<UnfoldDefinition>? onPreliminaryDefinition,
        out PartialListener? attachedListener,
        out string? replayPartial,
        out UnfoldDefinition? replayPreliminary)
    {
        attachedListener = null;
        replayPartial = null;
        replayPreliminary = null;

        lock (_gate)
        {
            if (_isDisposed || _isCanceled || EntryCts.IsCancellationRequested)
            {
                return false;
            }

            if (isPreload)
            {
                _activePreloadWaiters++;
            }
            else
            {
                _activeUserWaiters++;
                _isPreloadOnly = false;
            }
            if (onPartialSummary is not null)
            {
                attachedListener = new PartialListener(onPartialSummary);
                (_partialListeners ??= new List<PartialListener>(1)).Add(attachedListener);
                replayPartial = _latestPartialSummary;
            }

            if (onPreliminaryDefinition is not null)
            {
                if (_preliminaryDefinition is not null)
                {
                    replayPreliminary = _preliminaryDefinition;
                }
                else
                {
                    (_preliminaryListeners ??= new List<Action<UnfoldDefinition>>(1)).Add(onPreliminaryDefinition);
                }
            }

            return true;
        }
    }

    public async Task<UnfoldDefinition> WaitAsync(
        Action<string>? onPartialSummary,
        Action<UnfoldDefinition>? onPreliminaryDefinition,
        CancellationToken callerCancellationToken,
        bool isPreload = false)
    {
        try
        {
            return await Tcs.Task.WaitAsync(callerCancellationToken).ConfigureAwait(false);
        }
        finally
        {
            DetachWaiter(isPreload, onPartialSummary, onPreliminaryDefinition);
        }
    }

    public void DisposeEntry()
    {
        lock (_gate)
        {
            _partialListeners?.Clear();
            _preliminaryListeners?.Clear();
            _isDisposed = true;
            EntryCts.Dispose();
        }
    }

    public void NotifyPreliminaryDefinition(UnfoldDefinition definition)
    {
        Action<UnfoldDefinition>? singleListener = null;
        Action<UnfoldDefinition>[]? snapshot = null;

        lock (_gate)
        {
            if (_isDisposed || _isCanceled) return;
            _preliminaryDefinition = definition;
            if (_preliminaryListeners is null || _preliminaryListeners.Count == 0) return;

            if (_preliminaryListeners.Count == 1) singleListener = _preliminaryListeners[0];
            else snapshot = _preliminaryListeners.ToArray();

            _preliminaryListeners.Clear();
        }

        if (singleListener is not null)
        {
            try { singleListener(definition); }
            catch (Exception) { }
            return;
        }

        foreach (Action<UnfoldDefinition> listener in snapshot!)
        {
            try { listener(definition); }
            catch (Exception) { }
        }
    }

    public void NotifyPartialSummary(string partialText)
    {
        if (string.IsNullOrEmpty(partialText)) return;

        PartialListener? singleListener = null;
        PartialListener[]? snapshot = null;
        lock (_gate)
        {
            if (_isDisposed || _isCanceled) return;
            _latestPartialSummary = partialText;
            if (_partialListeners is null || _partialListeners.Count == 0) return;

            if (_partialListeners.Count == 1) singleListener = _partialListeners[0];
            else snapshot = _partialListeners.ToArray();
        }

        if (singleListener is not null)
        {
            singleListener.Deliver(partialText);
            return;
        }

        foreach (PartialListener listener in snapshot!)
        {
            listener.Deliver(partialText);
        }
    }

    public bool TryAbortIfPreloadOnly()
    {
        lock (_gate)
        {
            if (!_isPreloadOnly) return false;
            _isCanceled = true;
            return true;
        }
    }

    public bool TryAbortPass1BeforeStartOrMarkStarted()
    {
        bool shouldCancel = false;
        lock (_gate)
        {
            if (_isCanceled) return true;
            if (_pass1Started) return false;
            if (_activeUserWaiters == 0 && _activePreloadWaiters == 0)
            {
                _isCanceled = true;
                shouldCancel = !_isDisposed;
            }
            else
            {
                _pass1Started = true;
                return false;
            }
        }

        if (shouldCancel)
        {
            try { EntryCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        return true;
    }

    public bool TryAbortPass2BeforeStartOrMarkStarted()
    {
        lock (_gate)
        {
            if (_isCanceled) return true;
            if (_pass2Started) return false;
            if (_activeUserWaiters == 0)
            {
                _isCanceled = true;
                return true;
            }

            _pass2Started = true;
            return false;
        }
    }

    private void DetachWaiter(bool isPreload, Action<string>? onPartialSummary, Action<UnfoldDefinition>? onPreliminaryDefinition)
    {
        bool shouldCancel = false;
        lock (_gate)
        {
            if (onPartialSummary is not null) RemoveListenerLocked(onPartialSummary);
            if (onPreliminaryDefinition is not null) RemovePreliminaryListenerLocked(onPreliminaryDefinition);

            if (isPreload)
            {
                if (_activePreloadWaiters > 0) _activePreloadWaiters--;
            }
            else if (_activeUserWaiters > 0)
            {
                _activeUserWaiters--;
            }

            // Cancel preload-only lookups or any queued lookup that has not yet started Pass 1;
            // once Pass 1 has started, keep non-preload user requests running so they finish and cache.
            int totalWaiters = _activeUserWaiters + _activePreloadWaiters;
            if (totalWaiters == 0 && !Tcs.Task.IsCompleted && !_isCanceled && !_isDisposed && (_isPreloadOnly || !_pass1Started))
            {
                _isCanceled = true;
                shouldCancel = true;
            }
        }

        if (shouldCancel)
        {
            try { EntryCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void RemoveListenerLocked(Action<string> callback)
    {
        if (_partialListeners is null) return;
        for (int i = _partialListeners.Count - 1; i >= 0; i--)
        {
            if (Equals(_partialListeners[i].Callback, callback))
            {
                _partialListeners.RemoveAt(i);
                return;
            }
        }
    }

    private void RemovePreliminaryListenerLocked(Action<UnfoldDefinition> callback)
    {
        if (_preliminaryListeners is null) return;
        for (int i = _preliminaryListeners.Count - 1; i >= 0; i--)
        {
            if (Equals(_preliminaryListeners[i], callback))
            {
                _preliminaryListeners.RemoveAt(i);
                return;
            }
        }
    }

    internal sealed class PartialListener
    {
        private readonly object _deliveryGate = new();
        private int _lastLength;

        public PartialListener(Action<string> callback)
        {
            Callback = callback;
        }

        public Action<string> Callback { get; }

        public void Deliver(string partialText)
        {
            if (string.IsNullOrEmpty(partialText)) return;

            // Serialize replay and live chunks per listener so partial summaries never regress.
            lock (_deliveryGate)
            {
                if (partialText.Length <= _lastLength) return;
                _lastLength = partialText.Length;
                try { Callback(partialText); }
                catch (Exception) { }
            }
        }
    }
}

internal static class LookupDebugRecorder
{
    public static (string ProviderName, string ModelName) ResolveProviderAndModel(
        ProviderRouter providerRouter,
        AppSettings settings)
    {
        AiProviderKind resolvedKind = settings.Provider;
        try
        {
            resolvedKind = providerRouter.ResolveActiveProvider(settings).Kind;
        }
        catch (Exception)
        {
            // Keep configured settings.Provider if no active provider can be resolved.
        }

        string model = resolvedKind switch
        {
            AiProviderKind.ClaudeCli => settings.ClaudeModel,
            AiProviderKind.CodexCli => settings.CodexModel,
            AiProviderKind.LocalMiniAi => "local-mini-ai",
            _ => string.Empty,
        };

        return (resolvedKind.ToString(), model);
    }

    public static void RecordCacheHit(
        DebugLogStore debugLogStore,
        CaptureContext context,
        AppSettings settings,
        UnfoldDefinition cached,
        long cacheMs)
    {
        if (!debugLogStore.IsEnabled)
        {
            debugLogStore.RecordUsageOnly("AI", TokenUsage.ZeroExact, fromCache: true, succeeded: true);
            return;
        }

        debugLogStore.Record(new DebugRequestRecord(
            Guid.NewGuid(), DateTimeOffset.UtcNow, "Cache Hit", context.Term, context.SourceAppTitle,
            context.CaptureSource, cached.ProviderUsed, string.Empty, settings.EffortLevel.ToString(),
            settings.SpeedTier.ToString(), true, true, null, context.CaptureMs, 0, 0,
            context.CaptureMs + cacheMs, 0, 0, 0, 0, null, true,
            string.Empty, string.Empty, string.Empty));
    }

    public static void RecordAiSuccess(
        DebugLogStore debugLogStore,
        CaptureContext context,
        ProviderExecutionResult execution,
        long queueWaitMs,
        long totalMs)
    {
        TokenUsage usage = execution.Usage ?? TokenUsage.Unknown;

        if (!debugLogStore.IsEnabled)
        {
            debugLogStore.RecordUsageOnly("AI", usage, fromCache: false, succeeded: true);
            return;
        }

        debugLogStore.Record(new DebugRequestRecord(
            Guid.NewGuid(), DateTimeOffset.UtcNow, "AI Lookup", context.Term, context.SourceAppTitle,
            context.CaptureSource, execution.Definition.ProviderUsed, execution.ModelUsed,
            execution.EffortUsed, execution.SpeedTierUsed, false, true, null,
            context.CaptureMs, queueWaitMs, execution.ProviderMs, totalMs,
            usage.InputTokens, usage.CacheReadTokens, usage.CacheWriteTokens, usage.OutputTokens,
            usage.CostUsd, usage.IsExact,
            execution.SystemPrompt, execution.UserPrompt, execution.RawResponse));
    }

    public static void RecordAiFailure(
        DebugLogStore debugLogStore,
        CaptureContext context,
        AppSettings settings,
        string providerName,
        string modelName,
        string errorMessage,
        long queueWaitMs,
        long providerMs,
        long totalMs,
        bool providerStarted = true)
    {
        TokenUsage usage = providerStarted ? TokenUsage.Unknown : TokenUsage.ZeroExact;
        if (!debugLogStore.IsEnabled)
        {
            debugLogStore.RecordUsageOnly("AI", usage, fromCache: false, succeeded: false);
            return;
        }

        debugLogStore.Record(new DebugRequestRecord(
            Guid.NewGuid(), DateTimeOffset.UtcNow, "AI Lookup", context.Term, context.SourceAppTitle,
            context.CaptureSource, providerName, modelName, settings.EffortLevel.ToString(),
            settings.SpeedTier.ToString(), false, false, errorMessage, context.CaptureMs, queueWaitMs,
            providerMs, totalMs, usage.InputTokens, usage.CacheReadTokens, usage.CacheWriteTokens,
            usage.OutputTokens, usage.CostUsd, usage.IsExact,
            string.Empty, string.Empty, string.Empty));
    }
}
