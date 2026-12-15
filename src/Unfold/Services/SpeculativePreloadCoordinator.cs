using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;
using Unfold.Storage;

namespace Unfold.Services;

/// <summary>
/// Decides whether speculative nested-term preloads may run, serializes them, and gives each its own
/// cancellation source so obsolete preloads are cancelled without touching a shared in-flight lookup.
/// </summary>
internal sealed class SpeculativePreloadCoordinator : IDisposable
{
    private readonly SettingsStore _settings;
    private readonly WordsStore _words;
    private readonly DefinitionCacheStore _cache;
    private readonly object _gate = new();
    private readonly Dictionary<long, (string Term, CancellationTokenSource Cts)> _active = new();
    // Never disposed: preloads still holding a turn release it after service disposal.
    private readonly SemaphoreSlim _preloadGate = new(1, 1);
    private long _nextId;
    private bool _disposed;

    public SpeculativePreloadCoordinator(SettingsStore settings, WordsStore words, DefinitionCacheStore cache)
    {
        _settings = settings;
        _words = words;
        _cache = cache;
        _settings.SettingsChanged += OnSettingsChanged;
        _words.Changed += OnWordsChanged;
    }

    /// <summary>Callers must pass live settings, never a snapshot taken when the preload was queued.</summary>
    public bool IsEligible(string term, AppSettings cfg) =>
        !Volatile.Read(ref _disposed) && cfg.PreloadNestedTerms
        && cfg.ActiveMode == UnfoldMode.Explain && !_words.IsExplainTermSaved(term);

    public bool ShouldStart(CaptureContext ctx, AppSettings cfg) => IsEligible(ctx.Term, cfg) && !IsCached(ctx, cfg);

    public Registration? TryRegister(string term, CancellationToken serviceToken)
    {
        string normalized = WordsJournalCodec.NormalizeTerm(term);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(serviceToken);
        lock (_gate)
        {
            if (!_disposed)
            {
                long id = ++_nextId;
                _active.Add(id, (normalized, cts));
                return new Registration(this, id, cts);
            }
        }

        cts.Dispose();
        return null;
    }

    public void CancelAll() => CancelForTerms(static _ => true);

    public void CancelForTerm(string term)
    {
        string normalized = WordsJournalCodec.NormalizeTerm(term);
        CancelForTerms(t => string.Equals(t, normalized, StringComparison.Ordinal));
    }

    /// <param name="shouldCancel">Receives the normalized term of each active preload.</param>
    public void CancelForTerms(Func<string, bool> shouldCancel)
    {
        List<CancellationTokenSource> matches = new();
        lock (_gate)
        {
            foreach ((string term, CancellationTokenSource cts) in _active.Values)
            {
                if (shouldCancel(term)) matches.Add(cts);
            }
        }

        // Cancel outside the lock: cancellation callbacks can run preload cleanup inline, which unregisters.
        foreach (CancellationTokenSource cts in matches)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { } // the preload finished and unregistered after the snapshot
        }
    }

    public Task WaitTurnAsync(CancellationToken ct) => _preloadGate.WaitAsync(ct);

    public void ReleaseTurn() => _preloadGate.Release();

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Volatile.Write(ref _disposed, true);
        }

        _settings.SettingsChanged -= OnSettingsChanged;
        _words.Changed -= OnWordsChanged;
        CancelAll();
    }

    // Mirrors LookupContextKeyHelper.TryGetCachedCore without recording a debug cache hit.
    private bool IsCached(CaptureContext ctx, AppSettings cfg)
    {
        if (!string.IsNullOrWhiteSpace(ctx.TopicHint))
            return _cache.TryGet(ctx.Term, ctx.TopicHint, cfg.ShowQuickExample, cfg.ShowOfficialDocsLink, cfg.ShowAskDeeperButton, cfg.OutputLanguage) is not null;

        string? key = LookupContextKeyHelper.GetExternalContextKey(ctx);
        return key is not null && _cache.TryGetByContext(
            ctx.Term, key, cfg.ShowQuickExample, cfg.ShowOfficialDocsLink, cfg.ShowAskDeeperButton, cfg.OutputLanguage, out _);
    }

    private void OnSettingsChanged(AppSettings cfg)
    {
        if (!cfg.PreloadNestedTerms || cfg.ActiveMode != UnfoldMode.Explain) CancelAll();
    }

    private void OnWordsChanged(WordsChangedEventArgs e)
    {
        if (e.Collection == WordCollectionKind.Recent || e.Mode == UnfoldMode.Dictionary) return;
        CancelForTerms(_words.IsExplainTermSaved);
    }

    private void Unregister(long id)
    {
        lock (_gate) _active.Remove(id);
    }

    internal sealed class Registration : IDisposable
    {
        private readonly SpeculativePreloadCoordinator _owner;
        private readonly long _id;
        private readonly CancellationTokenSource _cts;

        public Registration(SpeculativePreloadCoordinator owner, long id, CancellationTokenSource cts)
        {
            _owner = owner;
            _id = id;
            _cts = cts;
            Token = cts.Token;
        }

        public CancellationToken Token { get; }

        public void Dispose()
        {
            _owner.Unregister(_id);
            _cts.Dispose();
        }
    }
}
