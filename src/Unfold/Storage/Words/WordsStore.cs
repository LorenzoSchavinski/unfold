using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unfold.Models;
using Unfold.Services;

namespace Unfold.Storage;

public sealed partial class WordsStore : IDisposable
{
    public static readonly TimeSpan RecentRetentionWindow = TimeSpan.FromDays(14);

    private static readonly TimeSpan PruneThrottleInterval = TimeSpan.FromMinutes(60);
    private static readonly WordsWriteResult LoadFailedResult = WordsWriteResult.Fail("Could not access saved words file.");
    private static readonly TimeSpan CompactionRetryCooldown = TimeSpan.FromMinutes(5);
    private const int CompactionDeadOpsThreshold = 200;

    private readonly object _gate = new();
    private readonly string _directoryPath;
    private readonly string _indexPath;
    private readonly string? _legacyKnownWordsPath;
    private readonly string? _legacyCachePath;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<bool> _isExpirationEnabled;

    private readonly Dictionary<string, WordRecordHeader> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<(UnfoldMode Mode, WordCollectionKind Collection, string DedupeKey), string> _byDedupeKey = new();
    private readonly WordsSearchIndex _searchIndex = new();

    private int _activePayloadGen;
    private int _totalOps;
    private int _deadOpsCount;
    private bool _loadFailed;
    private DateTime? _lastPruneCheckUtc;
    private DateTime? _lastCompactFailureUtc;

    public event Action<WordsChangedEventArgs>? Changed;

    public WordsStore(
        string? directoryPath = null, Func<DateTime>? utcNow = null, Func<bool>? isExpirationEnabled = null,
        string? legacyKnownWordsPath = null, string? legacyCachePath = null)
    {
        bool useDefaultDirectory = string.IsNullOrWhiteSpace(directoryPath);
        _directoryPath = useDefaultDirectory ? Path.Combine(JsonFileStore.AppDataDirectory, "words") : Path.GetFullPath(directoryPath!);
        _indexPath = Path.Combine(_directoryPath, "index.jsonl");
        _utcNow = utcNow ?? (static () => DateTime.UtcNow);
        _isExpirationEnabled = isExpirationEnabled ?? (static () => true);

        _legacyKnownWordsPath = ResolveLegacyPath(legacyKnownWordsPath, useDefaultDirectory, "known-words.json");
        _legacyCachePath = ResolveLegacyPath(legacyCachePath, useDefaultDirectory, "definition-cache.json");

        _loadFailed = !TryLoadLocked();
        if (_loadFailed) return;

        try
        {
            TryPruneExpiredRecent();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppErrorLog.Write("WordsStore.Init", ex);
        }
    }

    public bool IsExplainTermSaved(string term)
    {
        string normalized = WordsJournalCodec.NormalizeTerm(term);
        if (normalized.Length == 0) return false;

        lock (_gate)
        {
            return _searchIndex.IsExplainTermSaved(normalized);
        }
    }

    public bool HasMatchingSave(UnfoldMode mode, string dedupeKey)
        => FindMatchingSave(mode, dedupeKey) is not null;

    public WordRecordHeader? FindMatchingSave(UnfoldMode mode, string dedupeKey)
    {
        if (string.IsNullOrWhiteSpace(dedupeKey)) return null;

        lock (_gate)
        {
            return _byDedupeKey.TryGetValue((mode, WordCollectionKind.Saved, dedupeKey), out string? id)
                ? _byId.GetValueOrDefault(id)
                : null;
        }
    }

    public int GetCount(UnfoldMode mode, WordCollectionKind collection)
    {
        DateTime? minLastSeenUtc = GetMinLastSeenUtc(collection);
        lock (_gate)
        {
            return _searchIndex.GetCount(mode, collection, minLastSeenUtc);
        }
    }

    public IReadOnlyList<WordRecordHeader> Query(
        UnfoldMode mode, WordCollectionKind collection, string? searchText = null, int maxResults = 0)
    {
        DateTime? minLastSeenUtc = GetMinLastSeenUtc(collection);
        lock (_gate)
        {
            return _searchIndex.Search(mode, collection, searchText, maxResults, minLastSeenUtc);
        }
    }

    public WordRecordPayload? TryLoadPayload(WordRecordHeader header)
    {
        if (header is null) return null;

        lock (_gate)
        {
            return _byId.TryGetValue(header.Id, out WordRecordHeader? live) ? ReadPayloadLocked(live) : null;
        }
    }

    public int CountExpiredRecent(DateTime? nowUtc = null)
    {
        DateTime cutoff = GetRecentCutoff(nowUtc);
        lock (_gate)
        {
            return _byId.Values.Count(h => IsExpiredRecent(h, cutoff));
        }
    }

    public string ComputeDedupeKey(WordUpsertRequest request) => WordsJournalCodec.ComputeDedupeKey(request);

    public WordsWriteResult TrySave(WordUpsertRequest request)
    {
        if (request is null) return WordsWriteResult.Fail("Request is required.");

        return TryUpsertCore(request with { Collection = WordCollectionKind.Saved });
    }

    public WordsWriteResult TrySaveFromRecent(string recentRecordId)
    {
        if (!EnsureLoaded()) return LoadFailedResult;

        WordUpsertRequest request;
        lock (_gate)
        {
            if (!_byId.TryGetValue(recentRecordId, out WordRecordHeader? recent) ||
                recent.Collection != WordCollectionKind.Recent)
            {
                return WordsWriteResult.Fail("Recent entry is no longer available.");
            }

            WordRecordPayload? payload = ReadPayloadLocked(recent);
            if (recent.HasPayload && payload is null)
            {
                return WordsWriteResult.Fail("Could not read saved details. Please try again.");
            }

            request = new WordUpsertRequest(
                recent.Mode, WordCollectionKind.Saved, recent.Term, recent.Reading, recent.Topic,
                recent.Snippet, recent.SourceAppTitle, payload, ExplicitDedupeKey: recent.DedupeKey);
        }

        return TryUpsertCore(request);
    }

    public WordsWriteResult TryRecordRecent(WordUpsertRequest request)
    {
        if (request is null) return WordsWriteResult.Fail("Request is required.");

        WordsWriteResult result = TryUpsertCore(request with { Collection = WordCollectionKind.Recent });
        if (result.Succeeded) TryPruneExpiredRecent();

        return result;
    }

    public WordsWriteResult TryRemove(string recordId)
    {
        if (string.IsNullOrWhiteSpace(recordId)) return WordsWriteResult.Fail("Record id is required.");

        if (!EnsureLoaded()) return LoadFailedResult;

        WordRecordHeader? existing;
        lock (_gate)
        {
            if (!_byId.TryGetValue(recordId, out existing)) return WordsWriteResult.Ok(recordId);

            WordsWriteResult appended = AppendJournalLocked(new[] { WordsJournalCodec.SerializeDelete(recordId) });
            if (!appended.Succeeded) return appended;

            RemoveLocked(existing);
            _totalOps++;
            _deadOpsCount += 2;
            TryCompactLocked();
        }

        Changed?.Invoke(new WordsChangedEventArgs(existing.Mode, existing.Collection));
        return WordsWriteResult.Ok(recordId);
    }

    public WordsWriteResult TryClearCollection(UnfoldMode mode, WordCollectionKind collection)
    {
        if (!EnsureLoaded()) return LoadFailedResult;

        lock (_gate)
        {
            List<WordRecordHeader> removed = _byId.Values
                .Where(h => h.Mode == mode && h.Collection == collection)
                .ToList();
            if (removed.Count == 0) return WordsWriteResult.Ok();

            WordsWriteResult appended = AppendJournalLocked(new[] { WordsJournalCodec.SerializeClear(mode, collection) });
            if (!appended.Succeeded) return appended;

            removed.ForEach(RemoveLocked);
            _totalOps++;
            _deadOpsCount += removed.Count + 1;
            TryCompactLocked();
        }

        Changed?.Invoke(new WordsChangedEventArgs(mode, collection));
        return WordsWriteResult.Ok();
    }

    public WordsWriteResult TryPruneExpiredRecent(bool force = false, DateTime? nowUtc = null)
    {
        if (!EnsureLoaded()) return LoadFailedResult;

        lock (_gate)
        {
            DateTime now = EnsureUtc(nowUtc ?? _utcNow());
            if (!force &&
                (!_isExpirationEnabled() ||
                 (_lastPruneCheckUtc.HasValue && (now - _lastPruneCheckUtc.Value) < PruneThrottleInterval)))
            {
                return WordsWriteResult.Ok();
            }

            DateTime cutoff = GetRecentCutoff(now);
            List<WordRecordHeader> expired = _byId.Values.Where(h => IsExpiredRecent(h, cutoff)).ToList();
            if (expired.Count == 0)
            {
                _lastPruneCheckUtc = now;
                return WordsWriteResult.Ok();
            }

            WordsWriteResult appended = AppendJournalLocked(
                expired.Select(static h => WordsJournalCodec.SerializeDelete(h.Id)).ToList());
            if (!appended.Succeeded) return appended;

            expired.ForEach(RemoveLocked);
            _totalOps += expired.Count;
            _deadOpsCount += expired.Count * 2;
            _lastPruneCheckUtc = now;
            TryCompactLocked();
        }

        // Expired entries can span modes, so listeners refresh everything.
        Changed?.Invoke(new WordsChangedEventArgs(null, null));
        return WordsWriteResult.Ok();
    }

    public void Dispose() { }

    private WordsWriteResult TryUpsertCore(WordUpsertRequest request)
    {
        string displayTerm = WordsJournalCodec.CollapseWhitespace(request.Term);
        string normalizedTerm = WordsJournalCodec.NormalizeTerm(displayTerm);
        if (normalizedTerm.Length == 0) return WordsWriteResult.Fail("Term is required.");

        if (!EnsureLoaded()) return LoadFailedResult;

        string dedupeKey = WordsJournalCodec.ComputeDedupeKey(request);
        string recordId;
        lock (_gate)
        {
            DateTime now = EnsureUtc(_utcNow());
            WordRecordHeader? existing = _byDedupeKey.TryGetValue((request.Mode, request.Collection, dedupeKey), out string? existingId)
                ? _byId.GetValueOrDefault(existingId)
                : null;
            recordId = existing?.Id ?? Guid.NewGuid().ToString("N");

            WordRecordHeader nextHeader;
            try
            {
                PayloadRef? payloadRef = ResolvePayloadLocked(request.Payload, existing);
                nextHeader = new WordRecordHeader(
                    Id: recordId,
                    DedupeKey: dedupeKey,
                    Mode: request.Mode,
                    Collection: request.Collection,
                    Term: displayTerm,
                    NormalizedTerm: normalizedTerm,
                    Reading: NormalizeOptional(request.Reading),
                    Topic: NormalizeOptional(request.Topic),
                    Snippet: WordsJournalCodec.CollapseWhitespace(request.Snippet),
                    SourceAppTitle: NormalizeOptional(request.SourceAppTitle),
                    LastSeenAtUtc: now,
                    CreatedAtUtc: existing?.CreatedAtUtc ?? now,
                    PayloadOffset: payloadRef?.Offset ?? 0,
                    PayloadLength: payloadRef?.Length ?? 0,
                    HasPayload: payloadRef.HasValue,
                    PayloadGen: payloadRef?.Gen ?? 0,
                    PayloadHash: payloadRef?.Hash ?? string.Empty);
                WordsJournalCodec.AppendJournalLine(_indexPath, WordsJournalCodec.SerializeUpsert(nextHeader));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return WordsWriteResult.Fail(ex.Message);
            }

            if (existing is not null) _deadOpsCount++;

            IndexLocked(nextHeader);
            _totalOps++;
            TryCompactLocked();
        }

        Changed?.Invoke(new WordsChangedEventArgs(request.Mode, request.Collection));
        return WordsWriteResult.Ok(recordId);
    }

    // Caller must hold _gate. Identical payload bytes already on disk are reused instead of appended again.
    private PayloadRef? ResolvePayloadLocked(WordRecordPayload? payload, WordRecordHeader? existing)
    {
        PayloadRef? existingRef = existing is { HasPayload: true }
            ? new PayloadRef(existing.PayloadGen, existing.PayloadOffset, existing.PayloadLength, existing.PayloadHash)
            : null;
        if (payload is null) return existingRef;

        string payloadHash = WordsJournalCodec.ComputePayloadHash(payload);
        if (existingRef is PayloadRef reusable &&
            string.Equals(reusable.Hash, payloadHash, StringComparison.Ordinal) &&
            File.Exists(WordsJournalCodec.GetPayloadFilePath(_directoryPath, reusable.Gen)))
        {
            return reusable;
        }

        string payloadsPath = WordsJournalCodec.GetPayloadFilePath(_directoryPath, _activePayloadGen);
        WordsJournalCodec.AppendPayload(payloadsPath, payload, out long offset, out int length, out _);
        return new PayloadRef(_activePayloadGen, offset, length, payloadHash);
    }

    // Caller must hold _gate.
    private WordRecordPayload? ReadPayloadLocked(WordRecordHeader live)
    {
        if (!live.HasPayload) return null;

        string payloadsPath = WordsJournalCodec.GetPayloadFilePath(_directoryPath, live.PayloadGen);
        return WordsJournalCodec.ReadPayloadAt(payloadsPath, live.PayloadOffset, live.PayloadLength);
    }

    // Caller must hold _gate.
    private WordsWriteResult AppendJournalLocked(IReadOnlyList<string> lines)
    {
        try
        {
            WordsJournalCodec.AppendJournalLines(_indexPath, lines);
            return WordsWriteResult.Ok();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return WordsWriteResult.Fail(ex.Message);
        }
    }

    // Caller must hold _gate. Replaces any indexed header with the same id.
    private void IndexLocked(WordRecordHeader header)
    {
        _byId[header.Id] = header;
        _byDedupeKey[(header.Mode, header.Collection, header.DedupeKey)] = header.Id;
        _searchIndex.Add(header);
    }

    // Caller must hold _gate.
    private void RemoveLocked(WordRecordHeader header)
    {
        _byId.Remove(header.Id);
        _byDedupeKey.Remove((header.Mode, header.Collection, header.DedupeKey));
        _searchIndex.Remove(header);
    }

    // Writes stay blocked until a load succeeds so unread data is never overwritten. Success is final.
    private bool EnsureLoaded()
    {
        lock (_gate)
        {
            if (!_loadFailed) return true;
            if (!TryLoadLocked()) return false;

            _loadFailed = false;
        }

        Changed?.Invoke(new WordsChangedEventArgs(null, null));
        return true;
    }

    // Only runs while in-memory state is empty: at construction or after a failed load.
    private bool TryLoadLocked()
    {
        WordsJournalReplayResult replay;
        try
        {
            WordsLegacyMigrator.MigrateIfNeeded(
                _directoryPath, _indexPath, _legacyKnownWordsPath, _legacyCachePath, EnsureUtc(_utcNow()), _isExpirationEnabled());
            replay = WordsJournalCodec.ReplayJournal(_indexPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppErrorLog.Write("WordsStore.Init", ex);
            return false;
        }

        _activePayloadGen = Math.Max(0, replay.MaxPayloadGen);
        _totalOps = replay.TotalOps;
        _deadOpsCount = replay.DeadOps;
        foreach (WordRecordHeader header in replay.Headers.Values)
        {
            IndexLocked(header);
        }

        return true;
    }

    private DateTime? GetMinLastSeenUtc(WordCollectionKind collection)
        => collection == WordCollectionKind.Recent && _isExpirationEnabled() ? GetRecentCutoff(null) : null;

    private DateTime GetRecentCutoff(DateTime? nowUtc)
        => EnsureUtc(nowUtc ?? _utcNow()) - RecentRetentionWindow;

    private static string? ResolveLegacyPath(string? explicitPath, bool useDefaultDirectory, string defaultFileName)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath)) return explicitPath;

        return useDefaultDirectory ? Path.Combine(JsonFileStore.AppDataDirectory, defaultFileName) : null;
    }

    private static bool IsExpiredRecent(WordRecordHeader header, DateTime cutoff)
        => header.Collection == WordCollectionKind.Recent && header.LastSeenAtUtc < cutoff;

    private static DateTime EnsureUtc(DateTime value)
        => value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };

    private static string? NormalizeOptional(string? value)
    {
        string clean = WordsJournalCodec.CollapseWhitespace(value);
        return clean.Length > 0 ? clean : null;
    }

    private readonly record struct PayloadRef(int Gen, long Offset, int Length, string Hash);
}
