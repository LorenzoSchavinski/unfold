using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Unfold.Models;

namespace Unfold.Storage;

public sealed record WordsJournalReplayResult(
    Dictionary<string, WordRecordHeader> Headers,
    int TotalOps,
    int DeadOps,
    int MaxPayloadGen);

public static class WordsJournalCodec
{
    private const char HashSeparator = '\u001F';
    private const int MaxContextSnippetLength = 160;
    private const int PayloadHashBytes = 8;
    private const string PayloadFilePrefix = "payloads.";
    private const string TempSuffix = ".tmp";

    private static readonly JsonSerializerOptions CompactOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string NormalizeTerm(string term)
    {
        string collapsed = CollapseWhitespace(term);
        return collapsed.Length == 0
            ? string.Empty
            : collapsed.Normalize(NormalizationForm.FormC).ToLowerInvariant();
    }

    public static string CollapseWhitespace(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        string[] parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', parts);
    }

    public static string GetPayloadFilePath(string directoryPath, int payloadGen)
        => Path.Combine(directoryPath, payloadGen <= 0 ? "payloads.jsonl" : $"{PayloadFilePrefix}{payloadGen}.jsonl");

    public static string ComputePayloadHash(WordRecordPayload payload)
        => HashPayloadBytes(JsonSerializer.SerializeToUtf8Bytes(payload, CompactOptions));

    public static string ComputeDedupeKey(WordUpsertRequest req)
    {
        ArgumentNullException.ThrowIfNull(req);
        if (!string.IsNullOrWhiteSpace(req.ExplicitDedupeKey))
        {
            return req.ExplicitDedupeKey.Trim();
        }

        string normalizedTerm = NormalizeTerm(req.Term);
        if (req.Mode == UnfoldMode.Explain)
        {
            // Translations and web views share the original definition.
            ExplainSnapshotPayload? explain = req.Payload?.Explain;
            string? topic = explain?.OriginalDefinition?.Topic;
            if (string.IsNullOrWhiteSpace(topic)) topic = req.Topic ?? explain?.DisplayedDefinition.Topic;
            string explainMaterial = string.Join(
                HashSeparator,
                "explain",
                normalizedTerm,
                NormalizeTerm(topic ?? string.Empty),
                NormalizeTerm(explain?.OriginalDefinition?.Summary ?? explain?.DisplayedDefinition.Summary ?? req.Snippet),
                NormalizeContextSnippet(explain?.SurroundingContext));

            return "exp_" + HashHexPrefix(explainMaterial);
        }

        return DictionaryIdentity.ComputeKey(req);
    }

    public static string SerializeUpsert(WordRecordHeader header)
        => JsonSerializer.Serialize(new JournalOp("upsert", header, null, null, null), CompactOptions);

    public static string SerializeDelete(string id)
        => JsonSerializer.Serialize(new JournalOp("delete", null, id, null, null), CompactOptions);

    public static string SerializeClear(UnfoldMode mode, WordCollectionKind collection)
        => JsonSerializer.Serialize(new JournalOp("clear", null, null, mode, collection), CompactOptions);

    public static void AppendPayload(string payloadsPath, WordRecordPayload payload, out long offset, out int length, out string payloadHash)
    {
        EnsureParentDirectory(payloadsPath);
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, CompactOptions);
        payloadHash = HashPayloadBytes(jsonBytes);

        using var fs = new FileStream(payloadsPath, FileMode.Append, FileAccess.Write, FileShare.Read);
        long initialLength = fs.Length;
        offset = initialLength;
        length = jsonBytes.Length;
        try
        {
            fs.Write(jsonBytes, 0, jsonBytes.Length);
            fs.WriteByte((byte)'\n');
            fs.Flush(flushToDisk: true);
        }
        catch
        {
            TryTruncate(fs, initialLength);
            throw;
        }
    }

    public static WordRecordPayload? ReadPayloadAt(string payloadsPath, long offset, int length)
    {
        if (offset < 0 || length <= 0 || !File.Exists(payloadsPath))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(payloadsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (offset + length > stream.Length)
            {
                return null;
            }

            stream.Seek(offset, SeekOrigin.Begin);
            byte[] buffer = new byte[length];
            stream.ReadExactly(buffer);
            return JsonSerializer.Deserialize<WordRecordPayload>(buffer, CompactOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or EndOfStreamException)
        {
            return null;
        }
    }

    public static void AppendJournalLine(string indexPath, string jsonLine)
        => AppendJournalLines(indexPath, new[] { jsonLine });

    public static void AppendJournalLines(string indexPath, IReadOnlyList<string> jsonLines)
    {
        if (jsonLines.Count == 0)
        {
            return;
        }

        EnsureParentDirectory(indexPath);
        using var fs = new FileStream(indexPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        long initialLength = fs.Length;

        // A torn final line from a crash must not glue onto the next op.
        bool needsSeparator = false;
        if (initialLength > 0)
        {
            fs.Seek(initialLength - 1, SeekOrigin.Begin);
            needsSeparator = fs.ReadByte() != '\n';
        }

        fs.Seek(initialLength, SeekOrigin.Begin);
        try
        {
            if (needsSeparator)
            {
                fs.WriteByte((byte)'\n');
            }

            WriteLines(fs, jsonLines);
            fs.Flush(flushToDisk: true);
        }
        catch
        {
            TryTruncate(fs, initialLength);
            throw;
        }
    }

    public static WordsJournalReplayResult ReplayJournal(string indexPath)
    {
        var headers = new Dictionary<string, WordRecordHeader>(StringComparer.Ordinal);
        string directory = Path.GetDirectoryName(Path.GetFullPath(indexPath))!;
        var dedupeToId = new Dictionary<(UnfoldMode, WordCollectionKind, string), string>();
        int totalOps = 0;
        int deadOps = 0;

        bool RemoveLive(string id)
        {
            if (!headers.Remove(id, out WordRecordHeader? removed))
            {
                return false;
            }

            dedupeToId.Remove((removed.Mode, removed.Collection, removed.DedupeKey));
            return true;
        }

        if (!File.Exists(indexPath))
        {
            return new WordsJournalReplayResult(headers, 0, 0, 0);
        }

        using (var stream = new FileStream(indexPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream, Utf8NoBom))
        {
            while (reader.ReadLine() is string line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                totalOps++;
                JournalOp? op = TryParseOp(line);
                if (op is null)
                {
                    deadOps++;
                    continue;
                }

                switch (op.Op)
                {
                    case "upsert" when op.Header is { } header &&
                        !string.IsNullOrWhiteSpace(header.Id) &&
                        !string.IsNullOrWhiteSpace(header.DedupeKey) &&
                        !string.IsNullOrWhiteSpace(header.Term):
                        header = DictionaryIdentity.Upgrade(directory, header);
                        var dedupeTuple = (header.Mode, header.Collection, header.DedupeKey);
                        if (RemoveLive(header.Id))
                        {
                            deadOps++;
                        }

                        if (dedupeToId.TryGetValue(dedupeTuple, out string? existingId) && RemoveLive(existingId))
                        {
                            deadOps++;
                        }

                        headers[header.Id] = header;
                        dedupeToId[dedupeTuple] = header.Id;
                        break;
                    case "delete":
                        deadOps++;
                        if (!string.IsNullOrWhiteSpace(op.Id) && RemoveLive(op.Id))
                        {
                            deadOps++;
                        }

                        break;
                    case "clear" when op.Mode is UnfoldMode mode && op.Collection is WordCollectionKind collection:
                        deadOps++;
                        foreach (string id in headers.Values
                            .Where(h => h.Mode == mode && h.Collection == collection)
                            .Select(static h => h.Id)
                            .ToList())
                        {
                            RemoveLive(id);
                            deadOps++;
                        }

                        break;
                    default:
                        deadOps++;
                        break;
                }
            }
        }

        int maxPayloadGen = headers.Count == 0 ? 0 : headers.Values.Max(static h => h.PayloadGen);
        return new WordsJournalReplayResult(headers, totalOps, deadOps, maxPayloadGen);
    }

    private static JournalOp? TryParseOp(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<JournalOp>(line, CompactOptions);
        }
        catch (JsonException)
        {
            // Truncated or corrupt lines left by an abrupt power-loss crash count as dead ops.
            return null;
        }
    }

    public static void CompactAtomically(
        string directoryPath,
        string indexPath,
        IReadOnlyList<WordRecordHeader> liveHeaders,
        int nextPayloadGen,
        out IReadOnlyList<WordRecordHeader> compactedHeaders)
    {
        // The new generation must never alias a file live headers still point at,
        // otherwise failure cleanup would delete live data.
        if (nextPayloadGen < 1 || liveHeaders.Any(h => h.HasPayload && h.PayloadGen >= nextPayloadGen))
        {
            throw new ArgumentOutOfRangeException(nameof(nextPayloadGen), nextPayloadGen, "Must be at least 1 and exceed every live payload generation.");
        }

        Directory.CreateDirectory(directoryPath);
        string newPayloadsPath = GetPayloadFilePath(directoryPath, nextPayloadGen);
        string payloadsTempPath = newPayloadsPath + TempSuffix;
        string indexTempPath = indexPath + TempSuffix;
        var updatedHeaders = new List<WordRecordHeader>(liveHeaders.Count);

        try
        {
            if (WriteCompactedPayloads(directoryPath, liveHeaders, nextPayloadGen, payloadsTempPath, updatedHeaders))
            {
                File.Move(payloadsTempPath, newPayloadsPath, overwrite: true);
            }

            using (var newIndex = new FileStream(indexTempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                WriteLines(newIndex, updatedHeaders.Select(SerializeUpsert));
                newIndex.Flush(flushToDisk: true);
            }

            File.Move(indexTempPath, indexPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(payloadsTempPath);
            TryDeleteFile(newPayloadsPath);
            TryDeleteFile(indexTempPath);
            throw;
        }

        compactedHeaders = updatedHeaders;
        DeleteStalePayloadFiles(directoryPath, nextPayloadGen);
    }

    private static bool WriteCompactedPayloads(
        string directoryPath,
        IReadOnlyList<WordRecordHeader> liveHeaders,
        int nextPayloadGen,
        string payloadsTempPath,
        List<WordRecordHeader> updatedHeaders)
    {
        var sources = new Dictionary<int, FileStream?>();
        FileStream? newPayloads = null;
        try
        {
            for (int i = 0; i < liveHeaders.Count; i++)
            {
                WordRecordHeader header = liveHeaders[i];
                if (!header.HasPayload)
                {
                    updatedHeaders.Add(header with { PayloadOffset = 0, PayloadLength = 0, PayloadGen = 0, PayloadHash = string.Empty });
                    continue;
                }

                // Never drop a live payload; an unreadable one aborts compaction.
                byte[] rawPayload = ReadRawPayload(sources, directoryPath, header)
                    ?? throw new IOException($"Payload of word record {header.Id} is unreadable.");

                newPayloads ??= new FileStream(payloadsTempPath, FileMode.Create, FileAccess.Write, FileShare.None);
                long newOffset = newPayloads.Position;
                newPayloads.Write(rawPayload, 0, rawPayload.Length);
                newPayloads.WriteByte((byte)'\n');

                updatedHeaders.Add(header with { PayloadOffset = newOffset, PayloadLength = rawPayload.Length, PayloadGen = nextPayloadGen });
            }

            newPayloads?.Flush(flushToDisk: true);
            return newPayloads is not null;
        }
        finally
        {
            newPayloads?.Dispose();
            foreach (FileStream? source in sources.Values)
            {
                source?.Dispose();
            }
        }
    }

    private static byte[]? ReadRawPayload(Dictionary<int, FileStream?> sources, string directoryPath, WordRecordHeader header)
    {
        if (header.PayloadOffset < 0 || header.PayloadLength <= 0)
        {
            return null;
        }

        int gen = Math.Max(header.PayloadGen, 0);
        if (!sources.TryGetValue(gen, out FileStream? source))
        {
            string path = GetPayloadFilePath(directoryPath, gen);
            source = File.Exists(path)
                ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)
                : null;
            sources[gen] = source;
        }

        if (source is null || header.PayloadOffset + header.PayloadLength > source.Length)
        {
            return null;
        }

        source.Seek(header.PayloadOffset, SeekOrigin.Begin);
        byte[] rawPayload = new byte[header.PayloadLength];
        source.ReadExactly(rawPayload);
        return rawPayload;
    }

    // Runs only after the new index is in place, so every other payloads.* file (legacy, older
    // generations, temps) is unreferenced. Leftovers are harmless and retried next compaction.
    private static void DeleteStalePayloadFiles(string directoryPath, int keepGen)
    {
        string keepName = Path.GetFileName(GetPayloadFilePath(directoryPath, keepGen));
        string[] candidates;
        try
        {
            candidates = Directory.GetFiles(directoryPath, PayloadFilePrefix + "*");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (string path in candidates)
        {
            if (!string.Equals(Path.GetFileName(path), keepName, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(path);
            }
        }
    }

    private static void WriteLines(FileStream fs, IEnumerable<string> jsonLines)
    {
        foreach (string jsonLine in jsonLines)
        {
            byte[] lineBytes = Utf8NoBom.GetBytes(jsonLine);
            fs.Write(lineBytes, 0, lineBytes.Length);
            fs.WriteByte((byte)'\n');
        }
    }

    private static string NormalizeContextSnippet(string? context)
    {
        string normalized = NormalizeTerm(context ?? string.Empty);
        return normalized.Length <= MaxContextSnippetLength ? normalized : normalized[..MaxContextSnippetLength];
    }

    private static string HashHexPrefix(string input)
        => Convert.ToHexString(SHA256.HashData(Utf8NoBom.GetBytes(input)), 0, 16).ToLowerInvariant();

    private static string HashPayloadBytes(byte[] payloadBytes)
        => Convert.ToHexString(SHA256.HashData(payloadBytes), 0, PayloadHashBytes).ToLowerInvariant();

    private static void EnsureParentDirectory(string filePath)
    {
        string? directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    // Rollback is best-effort; the caller rethrows the original write failure.
    private static void TryTruncate(FileStream fs, long length)
    {
        try
        {
            fs.SetLength(length);
            fs.Flush(flushToDisk: true);
        }
        catch
        {
        }
    }

    internal static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
        }
    }

    private sealed record JournalOp(
        string Op,
        WordRecordHeader? Header,
        string? Id,
        UnfoldMode? Mode,
        WordCollectionKind? Collection);
}
