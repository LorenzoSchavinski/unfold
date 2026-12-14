using System;
using System.Collections.Generic;

namespace Unfold.Dictionary;

public readonly record struct DeinflectCandidate(string Lemma, uint RequiredPosMask, IReadOnlyList<string> Reasons);

public sealed record DictionaryTermMatch(
    string MatchedSurface,
    string Expression,
    string Reading,
    IReadOnlyList<string> Glosses,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> InflectionReasons,
    string PackId,
    string PackTitle,
    string PackAttribution,
    string PackSourceLanguage,
    string PackTargetLanguage,
    int Score,
    int SpanLength,
    IReadOnlyList<string>? DefinitionTags = null,
    IReadOnlyList<string>? TermTags = null,
    int Sequence = 0,
    DictionaryEntryFlags Flags = DictionaryEntryFlags.None)
{
    public IReadOnlyList<string> DefinitionTags { get; init; } = DefinitionTags ?? Array.Empty<string>();

    public IReadOnlyList<string> TermTags { get; init; } = TermTags ?? Array.Empty<string>();
}

public sealed record DictionaryPackMatch(
    string PackId,
    string PackTitle,
    string PackAttribution,
    string PackSourceLanguage,
    string PackTargetLanguage,
    IReadOnlyDictionary<string, DictionaryTagInfo>? TagMetadata = null,
    string? Author = null,
    string? SourceHomeUrl = null)
{
    private static readonly IReadOnlyDictionary<string, DictionaryTagInfo> EmptyTagMetadata =
        new Dictionary<string, DictionaryTagInfo>(0, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, DictionaryTagInfo> TagMetadata { get; init; } =
        TagMetadata ?? EmptyTagMetadata;
}

public sealed record DictionaryKanjiMatch(DictionaryKanjiEntry Entry, string PackId, string PackTitle, string PackAttribution);

public sealed record DictionaryLookupResult(
    string QueryDisplay,
    IReadOnlyList<DictionaryTermMatch> Matches,
    IReadOnlyList<string> CandidateSurfaces,
    DictionaryKanjiMatch? HoveredKanji,
    bool HasEnabledPacks,
    long LookupMs,
    IReadOnlyDictionary<string, DictionaryPackMatch>? Packs = null)
{
    private static readonly IReadOnlyDictionary<string, DictionaryPackMatch> EmptyPacks =
        new Dictionary<string, DictionaryPackMatch>(0, StringComparer.Ordinal);

    public IReadOnlyDictionary<string, DictionaryPackMatch> Packs { get; init; } = Packs ?? EmptyPacks;

    public bool HasAnyResult => Matches.Count > 0 || HoveredKanji is not null;

    public static DictionaryLookupResult NoPacks(string queryDisplay) =>
        new(queryDisplay, Array.Empty<DictionaryTermMatch>(), Array.Empty<string>(), null, false, 0);
}
