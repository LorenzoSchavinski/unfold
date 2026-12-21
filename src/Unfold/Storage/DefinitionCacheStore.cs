using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Unfold.Models;

namespace Unfold.Storage;

public sealed class DefinitionCacheStore : IDisposable
{
    private const int MaxContextKeysPerEntry = 8;

    // Rapid hover lookups each Put a definition; debouncing avoids rewriting the whole cache file per lookup.
    private const int SaveDebounceMs = 1500;

    private readonly object _gate = new object();
    private readonly object _saveGate = new object();
    private readonly string _filePath;
    private readonly int _maxEntries;
    private readonly Timer _saveTimer;
    private Dictionary<string, (CachedDefinitionEntry Entry, long Sequence)> _entries =
        new Dictionary<string, (CachedDefinitionEntry Entry, long Sequence)>(StringComparer.Ordinal);
    private Dictionary<string, string> _byContextKey =
        new Dictionary<string, string>(StringComparer.Ordinal);
    private long _sequence;
    private long _changeVersion;
    private long _persistedVersion;
    private bool _disposed;

    public event Action? Changed;

    public DefinitionCacheStore(string? filePath = null, int maxEntries = 500)
    {
        if (maxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Max entries must be positive.");
        }

        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? Path.Combine(JsonFileStore.AppDataDirectory, "definition-cache.json")
            : filePath;
        _maxEntries = maxEntries;

        List<CachedDefinitionEntry> loaded = JsonFileStore.LoadOrDefault(
            _filePath,
            static () => new List<CachedDefinitionEntry>());

        // Disk list is persisted newest-first, so reverse-iterating preserves recency order across equal timestamps.
        for (int i = loaded.Count - 1; i >= 0; i--)
        {
            CachedDefinitionEntry entry = loaded[i];
            if (entry is null || entry.Definition is null || string.IsNullOrWhiteSpace(entry.CacheKey))
            {
                continue;
            }

            if (!_entries.TryGetValue(entry.CacheKey, out (CachedDefinitionEntry Entry, long Sequence) existing) ||
                entry.SavedAtUtc >= existing.Entry.SavedAtUtc)
            {
                _entries[entry.CacheKey] = (entry, ++_sequence);
            }
        }

        _byContextKey = BuildContextIndex(BuildNewestFirst());
        _saveTimer = new Timer(OnSaveTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);
    }

    public static string BuildKey(
        string term, string topic, bool includeExample, bool includeDocs, bool includeFollowUp, string outputLanguage = "English") =>
        $"{WordsJournalCodec.NormalizeTerm(term)}|{WordsJournalCodec.NormalizeTerm(topic)}{BuildSuffix(includeExample, includeDocs, includeFollowUp, outputLanguage)}";

    private static string BuildSuffix(bool includeExample, bool includeDocs, bool includeFollowUp, string outputLanguage) =>
        $"|{(includeExample ? '1' : '0')}{(includeDocs ? '1' : '0')}{(includeFollowUp ? '1' : '0')}|{NormalizeOutputLanguage(outputLanguage)}";

    public UnfoldDefinition? TryGet(
        string term, string topic, bool includeExample, bool includeDocs, bool includeFollowUp, string outputLanguage = "English")
    {
        if (WordsJournalCodec.NormalizeTerm(term).Length == 0) return null;
        string key = BuildKey(term, topic, includeExample, includeDocs, includeFollowUp, outputLanguage);

        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out (CachedDefinitionEntry Entry, long Sequence) existing)) return null;
            _entries[key] = (existing.Entry with { SavedAtUtc = DateTimeOffset.UtcNow }, ++_sequence);
            return WithFromCache(existing.Entry.Definition, fromCache: true);
        }
    }

    public bool TryGetByContext(
        string term, string? contextKey, bool includeExample, bool includeDocs, bool includeFollowUp, string outputLanguage,
        out UnfoldDefinition? definition)
    {
        definition = null;
        if (WordsJournalCodec.NormalizeTerm(term).Length == 0 || string.IsNullOrWhiteSpace(contextKey)) return false;

        string contextScopedKey = BuildKey(term, contextKey, includeExample, includeDocs, includeFollowUp, outputLanguage);

        lock (_gate)
        {
            if (!_byContextKey.TryGetValue(contextScopedKey, out string? canonicalKey) ||
                !_entries.TryGetValue(canonicalKey, out (CachedDefinitionEntry Entry, long Sequence) existing))
                return false;

            _entries[canonicalKey] = (existing.Entry with { SavedAtUtc = DateTimeOffset.UtcNow }, ++_sequence);
            definition = WithFromCache(existing.Entry.Definition, fromCache: true);
            return true;
        }
    }

    public bool TryGetByAnchor(
        string term, ContextAnchor anchor, Func<ContextAnchor, ContextAnchor, bool> isCompatible,
        bool includeExample, bool includeDocs, bool includeFollowUp, string outputLanguage,
        out UnfoldDefinition? definition)
    {
        definition = null;
        string normalizedTerm = WordsJournalCodec.NormalizeTerm(term);
        if (normalizedTerm.Length == 0 || anchor is null || string.IsNullOrWhiteSpace(anchor.TitleHash))
            return false;

        string termPrefix = normalizedTerm + "|";
        string suffix = BuildSuffix(includeExample, includeDocs, includeFollowUp, outputLanguage);

        lock (_gate)
        {
            string? bestKey = null;
            CachedDefinitionEntry? bestEntry = null;
            long bestSeq = 0;

            foreach (var (key, (entry, seq)) in _entries)
            {
                if (entry.ContextAnchor is not { } cachedAnchor
                    || !entry.CacheKey.EndsWith(suffix, StringComparison.Ordinal)
                    || !EntryMatchesTerm(entry, termPrefix)
                    || !isCompatible(cachedAnchor, anchor))
                    continue;

                if (bestEntry is null || entry.SavedAtUtc > bestEntry.SavedAtUtc
                    || (entry.SavedAtUtc == bestEntry.SavedAtUtc && seq > bestSeq))
                    (bestKey, bestEntry, bestSeq) = (key, entry, seq);
            }

            if (bestKey is null || bestEntry is null) return false;
            _entries[bestKey] = (bestEntry with { SavedAtUtc = DateTimeOffset.UtcNow }, ++_sequence);
            definition = WithFromCache(bestEntry.Definition, fromCache: true);
            return true;
        }
    }

    public void Put(
        UnfoldDefinition definition, bool includeExample, bool includeDocs, bool includeFollowUp,
        string outputLanguage = "English", string? contextKey = null, string? lookupTerm = null,
        IReadOnlyList<string>? extraContextKeys = null, ContextAnchor? contextAnchor = null)
    {
        ArgumentNullException.ThrowIfNull(definition);

        string key = BuildKey(definition.Term, definition.Topic, includeExample, includeDocs, includeFollowUp, outputLanguage);
        UnfoldDefinition storedDefinition = WithFromCache(definition, fromCache: false);

        lock (_gate)
        {
            // A different summary under the same key is a different meaning, so the old entry's
            // sentence keys would resolve to the wrong definition. Keys passed to this call are still kept.
            bool preserveExisting =
                _entries.TryGetValue(key, out (CachedDefinitionEntry Entry, long Sequence) existing) &&
                string.Equals(existing.Entry.Definition.Summary, storedDefinition.Summary, StringComparison.Ordinal);

            IReadOnlyList<string>? mergedContextKeys = MergeContextKeys(
                preserveExisting ? existing.Entry.ContextKeys : null,
                extraContextKeys,
                storedDefinition.Term,
                lookupTerm,
                contextKey);

            ContextAnchor? storedAnchor = contextAnchor is { TitleHash.Length: > 0 }
                ? contextAnchor
                : (preserveExisting ? existing.Entry.ContextAnchor : null);

            CachedDefinitionEntry entry = new CachedDefinitionEntry(
                key,
                storedDefinition,
                DateTimeOffset.UtcNow,
                mergedContextKeys,
                storedAnchor);

            _entries[key] = (entry, ++_sequence);

            if (_entries.Count > _maxEntries)
            {
                List<string> evictKeys = _entries.Values
                    .OrderBy(static item => item.Entry.SavedAtUtc)
                    .ThenBy(static item => item.Sequence)
                    .Take(_entries.Count - _maxEntries)
                    .Select(static item => item.Entry.CacheKey)
                    .ToList();

                foreach (string evictKey in evictKeys)
                {
                    _entries.Remove(evictKey);
                }
            }

            _byContextKey = BuildContextIndex(BuildNewestFirst());
            _changeVersion++;
            if (!_disposed)
            {
                _saveTimer.Change(SaveDebounceMs, Timeout.Infinite);
            }
        }

        Changed?.Invoke();
    }

    public IReadOnlyList<string>? Remove(
        string term, string topic, bool includeExample, bool includeDocs, bool includeFollowUp, string outputLanguage = "English")
    {
        string key = BuildKey(term, topic, includeExample, includeDocs, includeFollowUp, outputLanguage);
        IReadOnlyList<string>? removedContextKeys;

        lock (_gate)
        {
            if (!_entries.Remove(key, out (CachedDefinitionEntry Entry, long Sequence) existing)) return null;

            _byContextKey = BuildContextIndex(BuildNewestFirst());
            removedContextKeys = existing.Entry.ContextKeys;
            MarkChangedForImmediateSave();
        }

        PersistNowAndNotify();
        return removedContextKeys;
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }

        PersistPending();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        try
        {
            PersistPending();
        }
        catch
        {
            // Keep Dispose non-throwing during shutdown; explicit callers use Flush().
        }

        _saveTimer.Dispose();
    }

    private void MarkChangedForImmediateSave()
    {
        _changeVersion++;
        if (!_disposed)
        {
            _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private void PersistNowAndNotify()
    {
        try
        {
            PersistPending();
        }
        finally
        {
            // In-memory state already changed, so listeners must refresh even if the disk write failed.
            Changed?.Invoke();
        }
    }

    private void OnSaveTimerElapsed(object? state)
    {
        try
        {
            PersistPending();
        }
        catch
        {
            // Versions stay unequal so a later Put, Flush, or Dispose retries without crashing the timer thread.
        }
    }

    private void PersistPending()
    {
        lock (_saveGate)
        {
            while (true)
            {
                List<CachedDefinitionEntry> snapshot;
                long snapshotVersion;
                lock (_gate)
                {
                    if (_changeVersion == _persistedVersion)
                    {
                        break;
                    }

                    snapshot = BuildNewestFirst();
                    snapshotVersion = _changeVersion;
                }

                JsonFileStore.SaveAtomic(_filePath, snapshot);

                lock (_gate)
                {
                    _persistedVersion = snapshotVersion;
                }
            }
        }
    }

    // Caller must hold _gate.
    private List<CachedDefinitionEntry> BuildNewestFirst()
        => _entries.Values
            .OrderByDescending(static item => item.Entry.SavedAtUtc)
            .ThenByDescending(static item => item.Sequence)
            .Select(static item => item.Entry)
            .ToList();

    private static IReadOnlyList<string>? MergeContextKeys(
        IReadOnlyList<string>? existingKeys,
        IReadOnlyList<string>? extraKeys,
        string definitionTerm,
        string? lookupTerm,
        string? contextKey)
    {
        var merged = new List<string>(MaxContextKeysPerEntry);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddToken(string? rawToken)
        {
            if (merged.Count >= MaxContextKeysPerEntry || string.IsNullOrWhiteSpace(rawToken))
            {
                return;
            }

            string trimmed = rawToken.Trim();
            if (seen.Add(trimmed))
            {
                merged.Add(trimmed);
            }
        }

        string normalizedContextKey = NormalizePart(contextKey);
        if (normalizedContextKey.Length > 0)
        {
            string defTerm = WordsJournalCodec.NormalizeTerm(definitionTerm);
            if (defTerm.Length > 0)
            {
                AddToken($"{defTerm}|{normalizedContextKey}");
            }

            string rawLookupTerm = NormalizePart(lookupTerm);
            if (rawLookupTerm.Length > 0 && !string.Equals(rawLookupTerm, defTerm, StringComparison.Ordinal))
            {
                AddToken($"{rawLookupTerm}|{normalizedContextKey}");
            }
        }

        if (existingKeys is not null)
        {
            foreach (string existing in existingKeys)
            {
                AddToken(existing);
            }
        }

        if (extraKeys is not null)
        {
            foreach (string extra in extraKeys)
            {
                AddToken(extra);
            }
        }

        return merged.Count > 0 ? merged.AsReadOnly() : null;
    }

    private static bool EntryMatchesTerm(CachedDefinitionEntry entry, string termPrefix) =>
        entry.CacheKey.StartsWith(termPrefix, StringComparison.Ordinal)
        || (entry.ContextKeys is { Count: > 0 } keys && keys.Any(k => k.StartsWith(termPrefix, StringComparison.Ordinal)));

    private static Dictionary<string, string> BuildContextIndex(IReadOnlyList<CachedDefinitionEntry> newestFirst)
    {
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < newestFirst.Count; i++)
        {
            CachedDefinitionEntry entry = newestFirst[i];
            IReadOnlyList<string>? contextKeys = entry.ContextKeys;
            if (contextKeys is null || contextKeys.Count == 0 || !TryExtractKeySuffix(entry.CacheKey, out string suffix))
            {
                continue;
            }

            for (int j = 0; j < contextKeys.Count; j++)
            {
                if (TryBuildContextScopedKey(contextKeys[j], suffix, out string contextScopedKey))
                {
                    index.TryAdd(contextScopedKey, entry.CacheKey);
                }
            }
        }

        return index;
    }

    private static bool TryExtractKeySuffix(string canonicalKey, out string suffix)
    {
        suffix = string.Empty;
        int lastSep = canonicalKey.LastIndexOf('|');
        if (lastSep <= 0)
        {
            return false;
        }

        int flagsSep = canonicalKey.LastIndexOf('|', lastSep - 1);
        if (flagsSep < 0)
        {
            return false;
        }

        suffix = canonicalKey.Substring(flagsSep);
        return true;
    }

    private static bool TryBuildContextScopedKey(string? token, string suffix, out string contextScopedKey)
    {
        contextScopedKey = string.Empty;
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        int sep = token.LastIndexOf('|');
        if (sep <= 0 || sep >= token.Length - 1)
        {
            return false;
        }

        string normalizedTerm = WordsJournalCodec.NormalizeTerm(token.Substring(0, sep));
        string normalizedContextKey = WordsJournalCodec.NormalizeTerm(token.Substring(sep + 1));
        if (normalizedTerm.Length == 0 || normalizedContextKey.Length == 0)
        {
            return false;
        }

        contextScopedKey = $"{normalizedTerm}|{normalizedContextKey}{suffix}";
        return true;
    }

    private static string NormalizePart(string? value)
        => WordsJournalCodec.NormalizeTerm(value ?? string.Empty);

    private static string NormalizeOutputLanguage(string? outputLanguage)
    {
        string normalized = NormalizePart(outputLanguage);
        return normalized.Length == 0 ? "english" : normalized;
    }

    private static UnfoldDefinition WithFromCache(UnfoldDefinition definition, bool fromCache)
        => definition with { FromCache = fromCache };
}
