using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unfold.Models;

namespace Unfold.Storage;

public sealed class DefinitionCacheStore
{
    private readonly object _gate = new object();
    private readonly string _filePath;
    private readonly int _maxEntries;
    private readonly Dictionary<string, (CachedDefinitionEntry Entry, long Sequence)> _entries =
        new Dictionary<string, (CachedDefinitionEntry Entry, long Sequence)>(StringComparer.Ordinal);
    private long _sequence;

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

            CachedDefinitionEntry refreshed = new CachedDefinitionEntry(
                key,
                existing.Entry.Definition,
                DateTimeOffset.UtcNow);
            _entries[key] = (refreshed, ++_sequence);

            return WithFromCache(existing.Entry.Definition, fromCache: true);
        }
    }

    public void Put(
        UnfoldDefinition definition,
        bool includeExample,
        bool includeDocs,
        bool includeFollowUp,
        string outputLanguage = "English")
    {
        if (definition is null)
        {
            throw new ArgumentNullException(nameof(definition));
        }

        string key = BuildKey(definition.Term, definition.Topic, includeExample, includeDocs, includeFollowUp, outputLanguage);
        UnfoldDefinition storedDefinition = WithFromCache(definition, fromCache: false);
        CachedDefinitionEntry entry = new CachedDefinitionEntry(key, storedDefinition, DateTimeOffset.UtcNow);

        lock (_gate)
        {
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

            List<CachedDefinitionEntry> snapshot = _entries.Values
                .OrderByDescending(static item => item.Entry.SavedAtUtc)
                .ThenByDescending(static item => item.Sequence)
                .Select(static item => item.Entry)
                .ToList();

            JsonFileStore.SaveAtomic(_filePath, snapshot);
        }
    }

    public void ClearAll()
    {
        lock (_gate)
        {
            _entries.Clear();
            _sequence = 0;
            JsonFileStore.SaveAtomic(_filePath, new List<CachedDefinitionEntry>());
        }
    }

    private static string NormalizeOutputLanguage(string? outputLanguage)
    {
        string normalized = KnownWordsStore.NormalizeTerm(outputLanguage ?? string.Empty);
        return normalized.Length == 0 ? "english" : normalized;
    }

    private static UnfoldDefinition WithFromCache(UnfoldDefinition definition, bool fromCache)
    {
        return new UnfoldDefinition(
            definition.Term,
            definition.Topic,
            definition.Summary,
            definition.RelatedTerms,
            definition.QuickExample,
            definition.OfficialDocsLabel,
            definition.OfficialDocsUrl,
            definition.FollowUpPrompt,
            definition.ProviderUsed,
            fromCache);
    }
}
