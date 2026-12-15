using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Unfold.Models;
using Unfold.Services;

namespace Unfold.Storage;

public static class WordsLegacyMigrator
{
    private const string LegacyNoSnapshotSnippet = "Saved before offline snapshots were added.";
    private const int MigratedPayloadGen = 1;
    private const string TempSuffix = ".tmp";
    private const string CorruptBackupSuffix = ".corrupt.bak";

    public static void MigrateIfNeeded(
        string directoryPath,
        string indexPath,
        string? legacyKnownWordsPath,
        string? legacyCachePath,
        DateTime nowUtc,
        bool expirationEnabled)
    {
        if (File.Exists(indexPath))
        {
            return;
        }

        // Unreadable files throw before index.jsonl exists, so the next startup retries.
        List<KnownWordEntry> knownWords = ReadLegacyList<KnownWordEntry>(legacyKnownWordsPath);
        List<CachedDefinitionEntry> cachedEntries = ReadLegacyList<CachedDefinitionEntry>(legacyCachePath);
        if (knownWords.Count == 0 && cachedEntries.Count == 0)
        {
            return;
        }

        Directory.CreateDirectory(directoryPath);
        string payloadsPath = WordsJournalCodec.GetPayloadFilePath(directoryPath, MigratedPayloadGen);
        string payloadsTempPath = payloadsPath + TempSuffix;
        string indexTempPath = indexPath + TempSuffix;

        try
        {
            // Stale temps from an interrupted run would otherwise be appended to.
            File.Delete(payloadsTempPath);
            File.Delete(indexTempPath);

            Dictionary<string, List<CachedDefinitionEntry>> cacheByTerm = BuildCacheLookup(cachedEntries);
            var journalLines = new List<string>(knownWords.Count + cachedEntries.Count);
            MigrateKnownWords(knownWords, cacheByTerm, payloadsTempPath, journalLines);
            MigrateRecentCache(cachedEntries, payloadsTempPath, nowUtc, expirationEnabled, journalLines);

            if (journalLines.Count == 0)
            {
                WordsJournalCodec.TryDeleteFile(payloadsTempPath);
                return;
            }

            if (File.Exists(payloadsTempPath))
            {
                File.Move(payloadsTempPath, payloadsPath, overwrite: true);
            }

            WordsJournalCodec.AppendJournalLines(indexTempPath, journalLines);
            File.Move(indexTempPath, indexPath, overwrite: true);
        }
        catch
        {
            WordsJournalCodec.TryDeleteFile(payloadsTempPath);
            WordsJournalCodec.TryDeleteFile(payloadsPath);
            WordsJournalCodec.TryDeleteFile(indexTempPath);
            throw;
        }
    }

    // Missing reads as empty, IO and access failures propagate, corrupt JSON is logged,
    // backed up, and read as empty so one bad file cannot block startup forever.
    private static List<T> ReadLegacyList<T>(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return new List<T>();
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<List<T>>(stream, JsonFileStore.SerializerOptions) ?? new List<T>();
        }
        catch (JsonException ex)
        {
            AppErrorLog.Write($"Legacy words file is corrupt and was skipped: {path}", ex);
            BackupCorruptFile(path);
            return new List<T>();
        }
    }

    private static void BackupCorruptFile(string path)
    {
        string backupPath = path + CorruptBackupSuffix;
        try
        {
            if (!File.Exists(backupPath))
            {
                File.Copy(path, backupPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppErrorLog.Write($"Backup of corrupt legacy words file failed: {path}", ex);
        }
    }

    private static Dictionary<string, List<CachedDefinitionEntry>> BuildCacheLookup(
        List<CachedDefinitionEntry> cachedEntries)
    {
        var byTerm = new Dictionary<string, List<CachedDefinitionEntry>>(StringComparer.Ordinal);
        foreach (CachedDefinitionEntry entry in cachedEntries
            .Where(static e => e is not null && e.Definition is not null)
            .OrderByDescending(static e => e.SavedAtUtc))
        {
            string normalizedTerm = WordsJournalCodec.NormalizeTerm(entry.Definition.Term);
            if (normalizedTerm.Length == 0)
            {
                continue;
            }

            if (!byTerm.TryGetValue(normalizedTerm, out List<CachedDefinitionEntry>? list))
            {
                list = new List<CachedDefinitionEntry>();
                byTerm[normalizedTerm] = list;
            }

            list.Add(entry);
        }

        return byTerm;
    }

    private static void MigrateKnownWords(
        List<KnownWordEntry> knownWords,
        Dictionary<string, List<CachedDefinitionEntry>> cacheByTerm,
        string payloadsPath,
        List<string> journalLines)
    {
        var seenDedupeKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (KnownWordEntry entry in knownWords
            .Where(static e => e is not null)
            .OrderByDescending(static e => e.MarkedKnownAtUtc))
        {
            string normalizedTerm = WordsJournalCodec.NormalizeTerm(entry.NormalizedTerm);
            if (normalizedTerm.Length == 0)
            {
                normalizedTerm = WordsJournalCodec.NormalizeTerm(entry.DisplayTerm);
            }

            if (normalizedTerm.Length == 0)
            {
                continue;
            }

            string displayTerm = WordsJournalCodec.CollapseWhitespace(entry.DisplayTerm);
            if (displayTerm.Length == 0)
            {
                displayTerm = normalizedTerm;
            }

            string cleanTopic = WordsJournalCodec.CollapseWhitespace(entry.Topic);
            CachedDefinitionEntry? matchedCache = FindMatchingCacheEntry(normalizedTerm, cleanTopic, cacheByTerm);

            WordRecordPayload? payload = null;
            string snippet = LegacyNoSnapshotSnippet;

            if (matchedCache is not null)
            {
                UnfoldDefinition storedDef = matchedCache.Definition with { FromCache = false };
                var explainPayload = new ExplainSnapshotPayload(
                    DisplayedDefinition: storedDef,
                    OriginalDefinition: null,
                    IsShowingWebDefinition: storedDef.UsedWebSearch,
                    TranslatedSummary: null,
                    TranslatedExample: null,
                    TargetLanguageCode: null,
                    IsShowingTranslation: false,
                    SurroundingContext: null,
                    SourceAppTitle: null,
                    TopicHint: cleanTopic.Length > 0 ? cleanTopic : storedDef.Topic);

                payload = new WordRecordPayload(Explain: explainPayload);
                snippet = WordsJournalCodec.CollapseWhitespace(storedDef.Summary);
            }

            var request = new WordUpsertRequest(
                Mode: UnfoldMode.Explain,
                Collection: WordCollectionKind.Saved,
                Term: displayTerm,
                Reading: null,
                Topic: cleanTopic.Length > 0 ? cleanTopic : null,
                Snippet: snippet,
                SourceAppTitle: null,
                Payload: payload);

            string dedupeKey = WordsJournalCodec.ComputeDedupeKey(request);
            if (!seenDedupeKeys.Add(dedupeKey))
            {
                continue;
            }

            long offset = 0;
            int length = 0;
            string payloadHash = string.Empty;
            if (payload is not null)
            {
                WordsJournalCodec.AppendPayload(payloadsPath, payload, out offset, out length, out payloadHash);
            }

            DateTime seenAtUtc = entry.MarkedKnownAtUtc.UtcDateTime;
            var header = new WordRecordHeader(
                Id: Guid.NewGuid().ToString("N"),
                DedupeKey: dedupeKey,
                Mode: UnfoldMode.Explain,
                Collection: WordCollectionKind.Saved,
                Term: displayTerm,
                NormalizedTerm: normalizedTerm,
                Reading: null,
                Topic: cleanTopic.Length > 0 ? cleanTopic : null,
                Snippet: snippet,
                SourceAppTitle: null,
                LastSeenAtUtc: seenAtUtc,
                CreatedAtUtc: seenAtUtc,
                PayloadOffset: offset,
                PayloadLength: length,
                HasPayload: payload is not null,
                PayloadGen: payload is not null ? MigratedPayloadGen : 0,
                PayloadHash: payloadHash);

            journalLines.Add(WordsJournalCodec.SerializeUpsert(header));
        }
    }

    private static void MigrateRecentCache(
        List<CachedDefinitionEntry> cachedEntries,
        string payloadsPath,
        DateTime nowUtc,
        bool expirationEnabled,
        List<string> journalLines)
    {
        DateTime cutoffUtc = nowUtc - WordsStore.RecentRetentionWindow;
        var seenDedupeKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (CachedDefinitionEntry entry in cachedEntries
            .Where(static e => e is not null && e.Definition is not null)
            .OrderByDescending(static e => e.SavedAtUtc))
        {
            DateTime savedAtUtc = entry.SavedAtUtc.UtcDateTime;
            if (expirationEnabled && savedAtUtc < cutoffUtc)
            {
                continue;
            }

            string displayTerm = WordsJournalCodec.CollapseWhitespace(entry.Definition.Term);
            string normalizedTerm = WordsJournalCodec.NormalizeTerm(displayTerm);
            if (normalizedTerm.Length == 0)
            {
                continue;
            }

            string cleanTopic = WordsJournalCodec.CollapseWhitespace(entry.Definition.Topic);
            UnfoldDefinition storedDef = entry.Definition with { FromCache = false };
            string snippet = WordsJournalCodec.CollapseWhitespace(storedDef.Summary);

            var explainPayload = new ExplainSnapshotPayload(
                DisplayedDefinition: storedDef,
                OriginalDefinition: null,
                IsShowingWebDefinition: storedDef.UsedWebSearch,
                TranslatedSummary: null,
                TranslatedExample: null,
                TargetLanguageCode: null,
                IsShowingTranslation: false,
                SurroundingContext: null,
                SourceAppTitle: null,
                TopicHint: cleanTopic.Length > 0 ? cleanTopic : null);

            var payload = new WordRecordPayload(Explain: explainPayload);
            var request = new WordUpsertRequest(
                Mode: UnfoldMode.Explain,
                Collection: WordCollectionKind.Recent,
                Term: displayTerm,
                Reading: null,
                Topic: cleanTopic.Length > 0 ? cleanTopic : null,
                Snippet: snippet,
                SourceAppTitle: null,
                Payload: payload);

            string dedupeKey = WordsJournalCodec.ComputeDedupeKey(request);
            if (!seenDedupeKeys.Add(dedupeKey))
            {
                continue;
            }

            WordsJournalCodec.AppendPayload(payloadsPath, payload, out long offset, out int length, out string payloadHash);

            var header = new WordRecordHeader(
                Id: Guid.NewGuid().ToString("N"),
                DedupeKey: dedupeKey,
                Mode: UnfoldMode.Explain,
                Collection: WordCollectionKind.Recent,
                Term: displayTerm,
                NormalizedTerm: normalizedTerm,
                Reading: null,
                Topic: cleanTopic.Length > 0 ? cleanTopic : null,
                Snippet: snippet,
                SourceAppTitle: null,
                LastSeenAtUtc: savedAtUtc,
                CreatedAtUtc: savedAtUtc,
                PayloadOffset: offset,
                PayloadLength: length,
                HasPayload: true,
                PayloadGen: MigratedPayloadGen,
                PayloadHash: payloadHash);

            journalLines.Add(WordsJournalCodec.SerializeUpsert(header));
        }
    }

    // Attach a cached definition only when term and topic match exactly and every such
    // entry agrees on one summary; anything ambiguous migrates as metadata only.
    private static CachedDefinitionEntry? FindMatchingCacheEntry(
        string normalizedTerm,
        string topic,
        Dictionary<string, List<CachedDefinitionEntry>> cacheByTerm)
    {
        if (!cacheByTerm.TryGetValue(normalizedTerm, out List<CachedDefinitionEntry>? candidates))
        {
            return null;
        }

        string normalizedTopic = WordsJournalCodec.NormalizeTerm(topic);
        CachedDefinitionEntry? match = null;
        string? matchedSummary = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            CachedDefinitionEntry candidate = candidates[i];
            if (!string.Equals(
                WordsJournalCodec.NormalizeTerm(candidate.Definition.Topic),
                normalizedTopic,
                StringComparison.Ordinal))
            {
                continue;
            }

            string summary = WordsJournalCodec.NormalizeTerm(candidate.Definition.Summary);
            if (match is null)
            {
                match = candidate;
                matchedSummary = summary;
                continue;
            }

            if (!string.Equals(summary, matchedSummary, StringComparison.Ordinal))
            {
                return null;
            }
        }

        return match;
    }
}
