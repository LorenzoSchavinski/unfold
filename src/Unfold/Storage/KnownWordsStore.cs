using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Unfold.Models;

namespace Unfold.Storage;

public sealed class KnownWordsStore
{
    private readonly object _gate = new object();
    private readonly string _filePath;
    private Dictionary<string, KnownWordEntry> _entries = new Dictionary<string, KnownWordEntry>(StringComparer.Ordinal);

    public event Action? Changed;

    public KnownWordsStore(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? Path.Combine(JsonFileStore.AppDataDirectory, "known-words.json")
            : filePath;

        List<KnownWordEntry> loaded = JsonFileStore.LoadOrDefault(
            _filePath,
            static () => new List<KnownWordEntry>());

        foreach (KnownWordEntry entry in loaded)
        {
            if (entry is null)
            {
                continue;
            }

            string normalized = NormalizeTerm(entry.NormalizedTerm);
            if (normalized.Length == 0)
            {
                normalized = NormalizeTerm(entry.DisplayTerm);
            }

            if (normalized.Length == 0)
            {
                continue;
            }

            if (!_entries.TryGetValue(normalized, out KnownWordEntry? existing) ||
                entry.MarkedKnownAtUtc >= existing.MarkedKnownAtUtc)
            {
                _entries[normalized] = new KnownWordEntry(
                    normalized,
                    entry.DisplayTerm,
                    entry.Topic,
                    entry.MarkedKnownAtUtc);
            }
        }
    }

    public static string NormalizeTerm(string term)
    {
        string collapsed = CollapseWhitespace(term);
        return collapsed.Length == 0 ? string.Empty : collapsed.Normalize(NormalizationForm.FormC).ToLowerInvariant();
    }

    public bool IsKnown(string term)
    {
        string normalized = NormalizeTerm(term);
        if (normalized.Length == 0)
        {
            return false;
        }

        lock (_gate)
        {
            return _entries.ContainsKey(normalized);
        }
    }

    public IReadOnlyList<KnownWordEntry> GetAll()
    {
        lock (_gate)
        {
            return GetOrderedEntries(_entries).AsReadOnly();
        }
    }

    public void MarkKnown(string term, string topic)
    {
        string displayTerm = CollapseWhitespace(term);
        if (displayTerm.Length == 0)
        {
            return;
        }

        string normalized = NormalizeTerm(term);
        string cleanTopic = CollapseWhitespace(topic);
        var entry = new KnownWordEntry(
            normalized,
            displayTerm,
            cleanTopic,
            DateTimeOffset.UtcNow);

        lock (_gate)
        {
            var nextEntries = new Dictionary<string, KnownWordEntry>(_entries, StringComparer.Ordinal)
            {
                [normalized] = entry
            };

            try
            {
                JsonFileStore.SaveAtomic(_filePath, GetOrderedEntries(nextEntries));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }

            _entries = nextEntries;
        }

        Changed?.Invoke();
    }

    public bool Remove(string term)
    {
        string normalized = NormalizeTerm(term);
        if (normalized.Length == 0)
        {
            return false;
        }

        lock (_gate)
        {
            if (!_entries.ContainsKey(normalized))
            {
                return false;
            }

            var nextEntries = new Dictionary<string, KnownWordEntry>(_entries, StringComparer.Ordinal);
            nextEntries.Remove(normalized);

            try
            {
                JsonFileStore.SaveAtomic(_filePath, GetOrderedEntries(nextEntries));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }

            _entries = nextEntries;
        }

        Changed?.Invoke();
        return true;
    }

    public void ClearAll()
    {
        lock (_gate)
        {
            try
            {
                JsonFileStore.SaveAtomic(_filePath, new List<KnownWordEntry>());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }

            _entries.Clear();
        }

        Changed?.Invoke();
    }

    private static List<KnownWordEntry> GetOrderedEntries(Dictionary<string, KnownWordEntry> entries)
    {
        return entries.Values
            .OrderByDescending(static entry => entry.MarkedKnownAtUtc)
            .ThenBy(static entry => entry.NormalizedTerm, StringComparer.Ordinal)
            .ToList();
    }

    private static string CollapseWhitespace(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string[] parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', parts);
    }
}
