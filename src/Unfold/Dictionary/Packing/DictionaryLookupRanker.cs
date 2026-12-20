using System;
using System.Collections.Generic;
using System.Text;

namespace Unfold.Dictionary;

public enum QueryCaseShape
{
    Uncased,
    Lower,
    Title,
    AllCaps,
    MixedCase,
}

public readonly record struct PreDecodeHitRankKey(
    int SurfaceLength,
    int ReasonCount,
    bool IsKanaFolded,
    QueryCaseShape QueryCase,
    DictionaryKeyPosting Posting,
    int PackIndex);

public readonly record struct DecodedHitRankKey(
    int SurfaceLength,
    int ReasonCount,
    bool IsKanaFolded,
    int CaseTier,
    int MetadataTier,
    bool IsExpressionMatch,
    bool IsCommon,
    int Score,
    int Sequence,
    long EntryOffset,
    int PackIndex)
{
    internal bool IsFallback { get; init; }
}

public static class DictionaryLookupRanker
{
    public static QueryCaseShape ClassifyQueryCase(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return QueryCaseShape.Uncased;

        int casedCount = 0;
        int upperCount = 0;
        bool firstCasedIsUpper = false;
        bool prevWasCased = false;
        bool hasInternalUpper = false;

        foreach (Rune rune in text.EnumerateRunes())
        {
            if (Rune.IsUpper(rune))
            {
                if (casedCount == 0)
                    firstCasedIsUpper = true;
                if (prevWasCased)
                    hasInternalUpper = true;

                upperCount++;
                casedCount++;
                prevWasCased = true;
            }
            else if (Rune.IsLower(rune))
            {
                casedCount++;
                prevWasCased = true;
            }
            else
            {
                prevWasCased = false;
            }
        }

        if (casedCount == 0)
            return QueryCaseShape.Uncased;

        if (upperCount == 0)
            return QueryCaseShape.Lower;

        if (upperCount == casedCount)
            return casedCount >= 2 ? QueryCaseShape.AllCaps : QueryCaseShape.Title;

        return !firstCasedIsUpper || hasInternalUpper
            ? QueryCaseShape.MixedCase
            : QueryCaseShape.Title;
    }

    public static int ComputeCaseTier(string rawQuery, string entryExpression, DictionaryEntryFlags flags)
    {
        QueryCaseShape queryCase = ClassifyQueryCase(rawQuery);
        if (queryCase == QueryCaseShape.Uncased)
            return 0;

        QueryCaseShape entryCase = string.IsNullOrEmpty(entryExpression)
            ? CaseShapeFromFlags(flags)
            : ClassifyQueryCase(entryExpression);
        if (entryCase == QueryCaseShape.Uncased)
            return 0;

        bool exactOrdinal = string.Equals(entryExpression, rawQuery, StringComparison.Ordinal);
        return ComputeCaseTierCore(queryCase, entryCase, exactOrdinal);
    }

    public static int ComputeMetadataTier(QueryCaseShape queryCase, DictionaryEntryFlags flags)
    {
        if (flags.HasFlag(DictionaryEntryFlags.NonLemma))
            return 3;

        if (flags.HasFlag(DictionaryEntryFlags.Abbreviation))
            return queryCase == QueryCaseShape.AllCaps ? 0 : 2;

        if (flags.HasFlag(DictionaryEntryFlags.ProperName))
        {
            if (queryCase == QueryCaseShape.Title && flags.HasFlag(DictionaryEntryFlags.Capitalized))
                return 1;

            return queryCase == QueryCaseShape.Lower ? 3 : 2;
        }

        if (flags.HasFlag(DictionaryEntryFlags.Specialized))
            return 2;

        return 0;
    }

    public static bool ShouldSuppressDefaultVariant(
        QueryCaseShape queryCase,
        string entryExpression,
        DictionaryEntryFlags flags,
        bool hasNormalCaseMatch)
    {
        if (queryCase == QueryCaseShape.MixedCase || !hasNormalCaseMatch)
            return false;

        return flags.HasFlag(DictionaryEntryFlags.MixedCase)
            || ClassifyQueryCase(entryExpression) == QueryCaseShape.MixedCase;
    }

    public static bool IsExpressionMatch(string entryExpression, string matchedKey, bool isKanaFolded)
    {
        if (string.IsNullOrEmpty(entryExpression) || string.IsNullOrEmpty(matchedKey))
            return false;

        string normalized = DictionaryTextNormalizer.NormalizeKey(entryExpression);
        if (isKanaFolded)
            normalized = DictionaryTextNormalizer.KatakanaToHiragana(normalized);

        return string.Equals(normalized, matchedKey, StringComparison.Ordinal);
    }

    public static int ComparePreDecode(PreDecodeHitRankKey x, PreDecodeHitRankKey y) =>
        CompareDecoded(ToPreDecodeRankKey(x), ToPreDecodeRankKey(y));

    private static DecodedHitRankKey ToPreDecodeRankKey(PreDecodeHitRankKey k)
    {
        QueryCaseShape entryCase = CaseShapeFromFlags(k.Posting.Flags);
        int caseTier = k.QueryCase == QueryCaseShape.Uncased
            ? 0
            : ComputeCaseTierCore(k.QueryCase, entryCase, exactOrdinal: k.QueryCase == QueryCaseShape.MixedCase && entryCase == QueryCaseShape.MixedCase);
        return new DecodedHitRankKey(
            k.SurfaceLength,
            k.ReasonCount,
            k.IsKanaFolded,
            caseTier,
            ComputeMetadataTier(k.QueryCase, k.Posting.Flags),
            IsExpressionMatch: false,
            k.Posting.Flags.HasFlag(DictionaryEntryFlags.Common),
            k.Posting.Score,
            k.Posting.Sequence,
            k.Posting.EntryOffset,
            k.PackIndex);
    }

    public static int CompareDecoded(DecodedHitRankKey x, DecodedHitRankKey y)
    {
        int r = y.SurfaceLength.CompareTo(x.SurfaceLength);
        if (r != 0) return r;
        r = x.IsFallback.CompareTo(y.IsFallback);
        if (r != 0) return r;
        r = (y.ReasonCount == 0).CompareTo(x.ReasonCount == 0);
        if (r != 0) return r;
        r = x.IsKanaFolded.CompareTo(y.IsKanaFolded);
        if (r != 0) return r;
        r = x.ReasonCount.CompareTo(y.ReasonCount);
        if (r != 0) return r;
        r = x.CaseTier.CompareTo(y.CaseTier);
        if (r != 0) return r;
        r = x.MetadataTier.CompareTo(y.MetadataTier);
        if (r != 0) return r;
        r = y.IsExpressionMatch.CompareTo(x.IsExpressionMatch);
        if (r != 0) return r;
        r = y.IsCommon.CompareTo(x.IsCommon);
        if (r != 0) return r;
        r = y.Score.CompareTo(x.Score);
        if (r != 0) return r;
        int seqX = x.Sequence > 0 ? x.Sequence : int.MaxValue;
        int seqY = y.Sequence > 0 ? y.Sequence : int.MaxValue;
        r = seqX.CompareTo(seqY);
        if (r != 0) return r;

        r = x.PackIndex.CompareTo(y.PackIndex);
        return r != 0 ? r : x.EntryOffset.CompareTo(y.EntryOffset);
    }

    public static DecodedHitRankKey BuildDecodedRankKey(
        string surface,
        string matchedKey,
        QueryCaseShape queryCase,
        int reasonCount,
        bool isKanaFolded,
        DictionaryTermEntry entry,
        DictionaryKeyPosting posting,
        int packIndex)
    {
        int caseTier = ComputeCaseTier(surface, entry.Expression, entry.Flags);
        int metadataTier = ComputeMetadataTier(queryCase, entry.Flags);
        bool exprMatch = IsExpressionMatch(entry.Expression, matchedKey, isKanaFolded);
        int sequence = entry.Sequence != 0 ? entry.Sequence : posting.Sequence;
        return new DecodedHitRankKey(
            surface.Length,
            reasonCount,
            isKanaFolded,
            caseTier,
            metadataTier,
            exprMatch,
            entry.Flags.HasFlag(DictionaryEntryFlags.Common),
            entry.Score,
            sequence,
            posting.EntryOffset,
            packIndex);
    }

    public static List<T> FilterAndSort<T>(
        IReadOnlyList<T> items,
        Func<T, (int PackIndex, string Surface, string Expression, DictionaryEntryFlags Flags, DecodedHitRankKey RankKey)> selector)
    {
        var entries = new List<(T Item, int PackIndex, string Surface, string Expression, DictionaryEntryFlags Flags, QueryCaseShape QueryCase, DecodedHitRankKey RankKey)>(items.Count);
        var normalCaseGroups = new HashSet<(int, string)>();

        for (int i = 0; i < items.Count; i++)
        {
            T item = items[i];
            var info = selector(item);
            QueryCaseShape queryCase = ClassifyQueryCase(info.Surface);
            if (info.RankKey.CaseTier <= 2)
                normalCaseGroups.Add((info.PackIndex, info.Surface));

            entries.Add((item, info.PackIndex, info.Surface, info.Expression, info.Flags, queryCase, info.RankKey));
        }

        var kept = new List<(T Item, DecodedHitRankKey RankKey)>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            bool hasNormal = normalCaseGroups.Contains((e.PackIndex, e.Surface));
            if (ShouldSuppressDefaultVariant(e.QueryCase, e.Expression, e.Flags, hasNormal))
                continue;

            kept.Add((e.Item, e.RankKey));
        }

        kept.Sort(static (a, b) => CompareDecoded(a.RankKey, b.RankKey));

        var result = new List<T>(kept.Count);
        for (int i = 0; i < kept.Count; i++)
            result.Add(kept[i].Item);

        return result;
    }

    internal static (List<DictionaryTermMatch> Matches, List<string> Surfaces, Dictionary<string, DictionaryPackMatch> Packs)
        RankAndMaterialize(
            List<RankedTermInput> decodedHits,
            int maxSurfaces,
            int maxPerPackPerSurface,
            int maxTotal,
            int maxMergedGlosses)
    {
        List<RankedTermInput> ranked = FilterAndSort(decodedHits, static item =>
        {
            var e = item.Entry;
            var rankKey = BuildDecodedRankKey(
                item.Surface, item.MatchedKey, item.QueryCase, item.Reasons.Count, item.IsKanaFolded, e, item.Posting, item.PackIndex);
            return (item.PackIndex, item.Surface, e.Expression, e.Flags, rankKey with { IsFallback = item.Reader.PrimaryId is not null });
        });

        var matches = new List<DictionaryTermMatch>();
        var surfaces = new List<string>();
        var packs = new Dictionary<string, DictionaryPackMatch>(StringComparer.Ordinal);
        var admittedSurfaces = new HashSet<string>(StringComparer.Ordinal);
        var countsByPackSurface = new Dictionary<(string, string), int>();
        var matchIndexByEntry = new Dictionary<(string, string, string, string), int>();

        foreach (var item in ranked)
        {
            var entry = item.Entry;
            // Primary results for this surface have already been admitted in rank order.
            if (item.Reader.PrimaryId is { } primary && countsByPackSurface.ContainsKey((primary, item.Surface))) continue;
            var manifest = item.Reader.Manifest;
            bool surfaceAdmitted = admittedSurfaces.Contains(item.Surface);
            var psKey = (manifest.Id, item.Surface);
            countsByPackSurface.TryGetValue(psKey, out int psCount);
            bool canAdd = matches.Count < maxTotal
                && psCount < maxPerPackPerSurface
                && (surfaceAdmitted || surfaces.Count < maxSurfaces);

            if (!canAdd && psCount == 0) continue;

            var resolvedTags = ResolveTags(item.Reader, entry.Tags);
            IReadOnlyList<string> defTags = entry.DefinitionTags ?? entry.Tags;
            IReadOnlyList<string> termTags = entry.TermTags ?? Array.Empty<string>();
            string primaryTag = resolvedTags.Count > 0 ? resolvedTags[0].ToLowerInvariant() : string.Empty;
            var entryKey = (manifest.Id, entry.Expression, entry.Reading, primaryTag);
            if (matchIndexByEntry.TryGetValue(entryKey, out int idx))
            {
                var existing = matches[idx];
                if (string.Equals(existing.MatchedSurface, item.Surface, StringComparison.Ordinal))
                {
                    matches[idx] = existing with
                    {
                        Glosses = MergeDistinct(existing.Glosses, entry.Glosses, maxMergedGlosses, StringComparison.Ordinal),
                        Tags = MergeDistinct(existing.Tags, resolvedTags, int.MaxValue, StringComparison.OrdinalIgnoreCase),
                        DefinitionTags = MergeDistinct(existing.DefinitionTags, defTags, int.MaxValue, StringComparison.OrdinalIgnoreCase),
                        TermTags = MergeDistinct(existing.TermTags, termTags, int.MaxValue, StringComparison.OrdinalIgnoreCase),
                    };
                }

                continue;
            }

            if (!canAdd) continue;
            if (!surfaceAdmitted) { admittedSurfaces.Add(item.Surface); surfaces.Add(item.Surface); }
            if (!packs.ContainsKey(manifest.Id)) packs[manifest.Id] = BuildPackMatch(item.Reader);

            countsByPackSurface[psKey] = psCount + 1;
            matchIndexByEntry.Add(entryKey, matches.Count);
            int seq = entry.Sequence != 0 ? entry.Sequence : item.Posting.Sequence;
            matches.Add(new DictionaryTermMatch(
                item.Surface, entry.Expression, entry.Reading, entry.Glosses, resolvedTags, item.Reasons,
                manifest.Id, manifest.Title, manifest.Attribution, manifest.SourceLanguage, manifest.TargetLanguage,
                entry.Score, item.Surface.Length, defTags, termTags, seq, entry.Flags));
        }

        return (matches, surfaces, packs);
    }

    internal static DictionaryPackMatch BuildPackMatch(CompiledPackReader reader) =>
        new(reader.Manifest.Id, reader.Manifest.Title, reader.Manifest.Attribution,
            reader.Manifest.SourceLanguage, reader.Manifest.TargetLanguage,
            reader.TagMetadata, reader.Manifest.Author, reader.Manifest.SourceHomeUrl);

    internal static bool ContainsString(IReadOnlyList<string> items, string candidate, StringComparison cmp)
    {
        foreach (string item in items)
            if (string.Equals(item, candidate, cmp)) return true;
        return false;
    }

    private static List<string> ResolveTags(CompiledPackReader reader, string[] rawTags)
    {
        var resolved = new List<string>(rawTags.Length);
        foreach (string raw in rawTags)
        {
            string trimmed = raw.Trim();
            if (trimmed.Length == 0 || string.Equals(trimmed, "non-lemma", StringComparison.OrdinalIgnoreCase)) continue;
            string tag = reader.ResolveTag(trimmed).Trim();
            if (tag.Length > 0 && !string.Equals(tag, "non-lemma", StringComparison.OrdinalIgnoreCase)
                && !ContainsString(resolved, tag, StringComparison.OrdinalIgnoreCase))
                resolved.Add(tag);
        }

        return resolved;
    }

    private static IReadOnlyList<string> MergeDistinct(
        IReadOnlyList<string> existing, IReadOnlyList<string> added, int maxCount, StringComparison cmp)
    {
        if (added.Count == 0) return existing;
        var merged = new List<string>(existing);
        foreach (string item in added)
        {
            if (merged.Count >= maxCount) break;
            if (!ContainsString(merged, item, cmp)) merged.Add(item);
        }

        return merged.Count == existing.Count ? existing : merged;
    }

    internal readonly record struct RankedTermInput(
        CompiledPackReader Reader,
        int PackIndex,
        DictionaryKeyPosting Posting,
        string Surface,
        string MatchedKey,
        QueryCaseShape QueryCase,
        IReadOnlyList<string> Reasons,
        bool IsKanaFolded,
        DictionaryTermEntry Entry);

    private static QueryCaseShape CaseShapeFromFlags(DictionaryEntryFlags flags)
    {
        if (flags.HasFlag(DictionaryEntryFlags.MixedCase))
            return QueryCaseShape.MixedCase;
        if (flags.HasFlag(DictionaryEntryFlags.AllCaps))
            return QueryCaseShape.AllCaps;
        if (flags.HasFlag(DictionaryEntryFlags.Capitalized))
            return QueryCaseShape.Title;

        return QueryCaseShape.Lower;
    }

    private static int ComputeCaseTierCore(QueryCaseShape queryCase, QueryCaseShape entryCase, bool exactOrdinal) =>
        queryCase switch
        {
            QueryCaseShape.MixedCase => exactOrdinal ? 0 : entryCase switch
            {
                QueryCaseShape.Lower => 2,
                QueryCaseShape.Title or QueryCaseShape.AllCaps => 3,
                _ => 4,
            },
            QueryCaseShape.AllCaps => exactOrdinal || entryCase == QueryCaseShape.AllCaps ? 0 : entryCase switch
            {
                QueryCaseShape.Lower => 1,
                QueryCaseShape.Title => 2,
                _ => 4,
            },
            QueryCaseShape.Title => exactOrdinal || entryCase is QueryCaseShape.Title or QueryCaseShape.Lower ? 0 : entryCase switch
            {
                QueryCaseShape.AllCaps => 2,
                _ => 4,
            },
            QueryCaseShape.Lower => exactOrdinal || entryCase == QueryCaseShape.Lower ? 0 : entryCase switch
            {
                QueryCaseShape.Title => 2,
                QueryCaseShape.AllCaps => 3,
                _ => 4,
            },
            _ => 0,
        };
}
