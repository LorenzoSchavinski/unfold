using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unfold.Models;

namespace Unfold.Storage;

public sealed class DefinitionCacheStore
{
    private const int MaxContextKeysPerEntry = 8;

    private readonly object _gate = new object();
    private readonly string _filePath;
    private readonly int _maxEntries;
    private Dictionary<string, (CachedDefinitionEntry Entry, long Sequence)> _entries =
        new Dictionary<string, (CachedDefinitionEntry Entry, long Sequence)>(StringComparer.Ordinal);
    private Dictionary<string, string> _byContextKey =
        new Dictionary<string, string>(StringComparer.Ordinal);
    private long _sequence;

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

        List<CachedDefinitionEntry> ordered = _entries.Values
            .OrderByDescending(static item => item.Entry.SavedAtUtc)
            .ThenByDescending(static item => item.Sequence)
            .Select(static item => item.Entry)
            .ToList();
        _byContextKey = BuildContextIndex(ordered);
    }

    public static string BuildKey(
        string term,
        string topic,
        bool includeExample,
        bool includeDocs,
        bool includeFollowUp,
        string outputLanguage = "English")
    {
        string normalizedTerm = KnownWordsStore.NormalizeTerm(term);
        string normalizedTopic = KnownWordsStore.NormalizeTerm(topic);
        string normalizedLanguage = NormalizeOutputLanguage(outputLanguage);
        return $"{normalizedTerm}|{normalizedTopic}|{(includeExample ? '1' : '0')}{(includeDocs ? '1' : '0')}{(includeFollowUp ? '1' : '0')}|{normalizedLanguage}";
    }

    public UnfoldDefinition? TryGet(
        string term,
        string topic,
        bool includeExample,
        bool includeDocs,
        bool includeFollowUp,
        string outputLanguage = "English")
    {
        if (KnownWordsStore.NormalizeTerm(term).Length == 0)
        {
            return null;
        }

        string key = BuildKey(term, topic, includeExample, includeDocs, includeFollowUp, outputLanguage);

        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out (CachedDefinitionEntry Entry, long Sequence) existing))
            {
                return null;
            }

            CachedDefinitionEntry refreshed = existing.Entry with { SavedAtUtc = DateTimeOffset.UtcNow };
            _entries[key] = (refreshed, ++_sequence);

            return WithFromCache(existing.Entry.Definition, fromCache: true);
        }
    }

    public bool TryGetByContext(
        string term,
        string? contextKey,
        bool includeExample,
        bool includeDocs,
        bool includeFollowUp,
        string outputLanguage,
        out UnfoldDefinition? definition)
    {
        definition = null;
        if (KnownWordsStore.NormalizeTerm(term).Length == 0 || string.IsNullOrWhiteSpace(contextKey))
        {
            return false;
        }

        string contextScopedKey = BuildKey(
            term,
            contextKey,
            includeExample,
            includeDocs,
            includeFollowUp,
            outputLanguage);

        lock (_gate)
        {
            if (!_byContextKey.TryGetValue(contextScopedKey, out string? canonicalKey) ||
                !_entries.TryGetValue(canonicalKey, out (CachedDefinitionEntry Entry, long Sequence) existing))
            {
                return false;
            }

            CachedDefinitionEntry refreshed = existing.Entry with { SavedAtUtc = DateTimeOffset.UtcNow };
            _entries[canonicalKey] = (refreshed, ++_sequence);
            definition = WithFromCache(existing.Entry.Definition, fromCache: true);
            return true;
        }
    }

    public void Put(
        UnfoldDefinition definition,
        bool includeExample,
        bool includeDocs,
        bool includeFollowUp,
        string outputLanguage = "English",
        string? contextKey = null,
        string? lookupTerm = null,
        IReadOnlyList<string>? extraContextKeys = null)
    {
        if (definition is null)
        {
            throw new ArgumentNullException(nameof(definition));
        }

        string key = BuildKey(definition.Term, definition.Topic, includeExample, includeDocs, includeFollowUp, outputLanguage);
        UnfoldDefinition storedDefinition = WithFromCache(definition, fromCache: false);

        lock (_gate)
        {
            IReadOnlyList<string>? existingContextKeys =
                _entries.TryGetValue(key, out (CachedDefinitionEntry Entry, long Sequence) existing)
                    ? existing.Entry.ContextKeys
                    : null;

            IReadOnlyList<string>? mergedContextKeys = MergeContextKeys(
                existingContextKeys,
                extraContextKeys,
                storedDefinition.Term,
                lookupTerm,
                contextKey);

            CachedDefinitionEntry entry = new CachedDefinitionEntry(
                key,
                storedDefinition,
                DateTimeOffset.UtcNow,
                mergedContextKeys);

            long nextSequence = _sequence + 1;
            var nextEntries = new Dictionary<string, (CachedDefinitionEntry Entry, long Sequence)>(_entries, StringComparer.Ordinal)
            {
                [key] = (entry, nextSequence)
            };

            if (nextEntries.Count > _maxEntries)
            {
                List<string> evictKeys = nextEntries.Values
                    .OrderBy(static item => item.Entry.SavedAtUtc)
                    .ThenBy(static item => item.Sequence)
                    .Take(nextEntries.Count - _maxEntries)
                    .Select(static item => item.Entry.CacheKey)
                    .ToList();

                foreach (string evictKey in evictKeys)
                {
                    nextEntries.Remove(evictKey);
                }
            }

            List<CachedDefinitionEntry> snapshot = nextEntries.Values
                .OrderByDescending(static item => item.Entry.SavedAtUtc)
                .ThenByDescending(static item => item.Sequence)
                .Select(static item => item.Entry)
                .ToList();
            Dictionary<string, string> nextByContextKey = BuildContextIndex(snapshot);

            JsonFileStore.SaveAtomic(_filePath, snapshot);
            _entries = nextEntries;
            _byContextKey = nextByContextKey;
            _sequence = nextSequence;
        }

        Changed?.Invoke();
    }

    public IReadOnlyList<CachedDefinitionEntry> GetRecentEntries(int maxCount = 100)
    {
        if (maxCount <= 0)
        {
            return Array.Empty<CachedDefinitionEntry>();
        }

        lock (_gate)
        {
            List<CachedDefinitionEntry> results = new List<CachedDefinitionEntry>(Math.Min(maxCount, _entries.Count));
            HashSet<(string Term, string Topic)> seen = new HashSet<(string Term, string Topic)>();

            foreach ((CachedDefinitionEntry entry, long _) in _entries.Values
                .OrderByDescending(static item => item.Entry.SavedAtUtc)
                .ThenByDescending(static item => item.Sequence))
            {
                (string Term, string Topic) dedupeKey = (
                    KnownWordsStore.NormalizeTerm(entry.Definition.Term),
                    NormalizePart(entry.Definition.Topic));

                if (!seen.Add(dedupeKey))
                {
                    continue;
                }

                results.Add(entry);
                if (results.Count >= maxCount)
                {
                    break;
                }
            }

            return results.AsReadOnly();
        }
    }

    public CachedDefinitionEntry? TryFindLatestForTerm(string term)
    {
        string normalizedTerm = KnownWordsStore.NormalizeTerm(term);
        if (normalizedTerm.Length == 0)
        {
            return null;
        }

        lock (_gate)
        {
            CachedDefinitionEntry? bestEntry = null;
            long bestSequence = -1;

            foreach ((CachedDefinitionEntry entry, long sequence) in _entries.Values)
            {
                if (!string.Equals(
                    KnownWordsStore.NormalizeTerm(entry.Definition.Term),
                    normalizedTerm,
                    StringComparison.Ordinal))
                {
                    continue;
                }

                if (bestEntry is null ||
                    entry.SavedAtUtc > bestEntry.SavedAtUtc ||
                    (entry.SavedAtUtc == bestEntry.SavedAtUtc && sequence > bestSequence))
                {
                    bestEntry = entry;
                    bestSequence = sequence;
                }
            }

            return bestEntry;
        }
    }

    public IReadOnlyList<string>? Remove(
        string term,
        string topic,
        bool includeExample,
        bool includeDocs,
        bool includeFollowUp,
        string outputLanguage = "English")
    {
        string key = BuildKey(term, topic, includeExample, includeDocs, includeFollowUp, outputLanguage);
        IReadOnlyList<string>? removedContextKeys = null;
        bool removed = false;

        lock (_gate)
        {
            if (_entries.TryGetValue(key, out (CachedDefinitionEntry Entry, long Sequence) existing))
            {
                List<CachedDefinitionEntry> snapshot = _entries
                    .Where(kvp => !string.Equals(kvp.Key, key, StringComparison.Ordinal))
                    .OrderByDescending(static kvp => kvp.Value.Entry.SavedAtUtc)
                    .ThenByDescending(static kvp => kvp.Value.Sequence)
                    .Select(static kvp => kvp.Value.Entry)
                    .ToList();

                JsonFileStore.SaveAtomic(_filePath, snapshot);
                _entries.Remove(key);
                _byContextKey = BuildContextIndex(snapshot);
                removedContextKeys = existing.Entry.ContextKeys;
                removed = true;
            }
        }

        if (removed)
        {
            Changed?.Invoke();
        }

        return removedContextKeys;
    }

    public void ClearAll()
    {
        lock (_gate)
        {
            JsonFileStore.SaveAtomic(_filePath, new List<CachedDefinitionEntry>());
            _entries.Clear();
            _byContextKey.Clear();
            _sequence = 0;
        }

        Changed?.Invoke();
    }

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
            string defTerm = KnownWordsStore.NormalizeTerm(definitionTerm);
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

        string normalizedTerm = KnownWordsStore.NormalizeTerm(token.Substring(0, sep));
        string normalizedContextKey = KnownWordsStore.NormalizeTerm(token.Substring(sep + 1));
        if (normalizedTerm.Length == 0 || normalizedContextKey.Length == 0)
        {
            return false;
        }

        contextScopedKey = $"{normalizedTerm}|{normalizedContextKey}{suffix}";
        return true;
    }

    private static string NormalizePart(string? value)
        => KnownWordsStore.NormalizeTerm(value ?? string.Empty);

    private static string NormalizeOutputLanguage(string? outputLanguage)
    {
        string normalized = NormalizePart(outputLanguage);
        return normalized.Length == 0 ? "english" : normalized;
    }

    private static UnfoldDefinition WithFromCache(UnfoldDefinition definition, bool fromCache)
        => definition with { FromCache = fromCache };
}
