using System;
using System.Security.Cryptography;
using System.Text.Json;
using Unfold.Models;

namespace Unfold.Storage;

internal static class DictionaryIdentity
{
    // Context, inflections and the optional companion tab describe the lookup, not the definition.
    internal static string ComputeKey(WordUpsertRequest request)
    {
        var snapshot = request.Payload?.Dictionary;
        var kanji = snapshot?.Kanji;
        var definition = new
        {
            Term = WordsJournalCodec.NormalizeTerm(request.Term),
            Reading = WordsJournalCodec.NormalizeTerm(request.Reading ?? snapshot?.Reading ?? string.Empty),
            Source = snapshot?.PackId ?? snapshot?.PackTitle,
            snapshot?.SourceLanguage,
            snapshot?.TargetLanguage,
            snapshot?.Groups,
            Kanji = kanji is null ? null : kanji with { PackId = null, Tags = kanji.Tags ?? [] },
        };
        return "dic3_" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(definition)));
    }

    // Upgrade before replay resolves collisions. Opening a journal never requires a write.
    // The next upsert or compaction persists the new key.
    internal static WordRecordHeader Upgrade(string directory, WordRecordHeader header)
    {
        if (header.Mode != UnfoldMode.Dictionary || !header.HasPayload ||
            !(header.DedupeKey.StartsWith("dic_", StringComparison.Ordinal) ||
              header.DedupeKey.StartsWith("dic2_", StringComparison.Ordinal))) return header;

        string path = WordsJournalCodec.GetPayloadFilePath(directory, header.PayloadGen);
        var payload = WordsJournalCodec.ReadPayloadAt(path, header.PayloadOffset, header.PayloadLength);
        if (payload?.Dictionary is null) return header;

        var request = new WordUpsertRequest(header.Mode, header.Collection, header.Term, header.Reading,
            header.Topic, header.Snippet, header.SourceAppTitle, payload);
        return header with { DedupeKey = ComputeKey(request) };
    }
}
