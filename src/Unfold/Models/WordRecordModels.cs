using System;
using System.Collections.Generic;

namespace Unfold.Models;

public enum WordCollectionKind
{
    Recent = 0,
    Saved = 1,
}

public sealed record WordsChangedEventArgs(UnfoldMode? Mode, WordCollectionKind? Collection);

public readonly record struct WordsWriteResult(
    bool Succeeded,
    string? ErrorMessage = null,
    string? RecordId = null)
{
    public static WordsWriteResult Ok(string? recordId = null)
        => new(true, null, recordId);

    public static WordsWriteResult Fail(string error)
        => new(false, string.IsNullOrWhiteSpace(error) ? "Write failed." : error, null);
}

public sealed record SavedDictionarySense(
    string Gloss,
    IReadOnlyList<string> Warnings);

public sealed record SavedDictionaryGroup(
    string? Expression,
    string? Reading,
    string? Heading,
    IReadOnlyList<SavedDictionarySense> Senses);

public sealed record SavedKanjiSnapshot(
    string Character,
    IReadOnlyList<string> Meanings,
    IReadOnlyList<string> OnReadings,
    IReadOnlyList<string> KunReadings,
    int? StrokeCount,
    int? Grade,
    int? FrequencyRank,
    string PackTitle,
    string? Attribution,
    IReadOnlyList<string>? Tags = null,
    string? PackId = null);

public sealed record ExplainSnapshotPayload(
    UnfoldDefinition DisplayedDefinition,
    UnfoldDefinition? OriginalDefinition,
    bool IsShowingWebDefinition,
    string? TranslatedSummary,
    string? TranslatedExample,
    string? TargetLanguageCode,
    bool IsShowingTranslation,
    string? SurroundingContext,
    string? SourceAppTitle,
    string? TopicHint,
    string? AlternateSummary = null,
    string? AlternateExample = null,
    bool AlternateIsWeb = false);

public sealed record DictionarySnapshotPayload(
    string Query,
    string Expression,
    string? Reading,
    string? PackId,
    string PackTitle,
    string? SourceLanguage,
    string? TargetLanguage,
    string? Author,
    string? Attribution,
    string? SourceHomeUrl,
    string? InflectionSurface,
    IReadOnlyList<string>? InflectionReasons,
    IReadOnlyList<SavedDictionaryGroup> Groups,
    SavedKanjiSnapshot? Kanji,
    string? ContextLine,
    string? SourceAppTitle,
    SavedKanjiSnapshot? KanjiTab = null);

public sealed record WordRecordPayload(
    ExplainSnapshotPayload? Explain = null,
    DictionarySnapshotPayload? Dictionary = null);

public sealed record WordRecordHeader(
    string Id,
    string DedupeKey,
    UnfoldMode Mode,
    WordCollectionKind Collection,
    string Term,
    string NormalizedTerm,
    string? Reading,
    string? Topic,
    string Snippet,
    string? SourceAppTitle,
    DateTime LastSeenAtUtc,
    DateTime CreatedAtUtc,
    long PayloadOffset,
    int PayloadLength,
    bool HasPayload = true,
    int PayloadGen = 0,
    string PayloadHash = "");

public sealed record WordUpsertRequest(
    UnfoldMode Mode,
    WordCollectionKind Collection,
    string Term,
    string? Reading,
    string? Topic,
    string Snippet,
    string? SourceAppTitle,
    WordRecordPayload? Payload,
    string? ExplicitDedupeKey = null);
