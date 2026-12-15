using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Unfold.Models;

namespace Unfold.Storage;

public sealed class WordsSearchIndex
{
    private const int MaxIndexedPrefixLength = 24;

    // .NET exposes no Unicode Script property, so unspaced scripts are identified by their
    // code point blocks. Sorted by start so lookups stop early; whole SIP/TIP planes are ideographic.
    private static readonly (int Start, int End)[] UnspacedScriptBlocks =
    {
        (0x0E00, 0x0EFF),   // Thai, Lao
        (0x0F00, 0x0FFF),   // Tibetan
        (0x1000, 0x109F),   // Myanmar
        (0x1780, 0x17FF),   // Khmer
        (0x1950, 0x1AAF),   // Tai Le, New Tai Lue, Khmer Symbols, Buginese, Tai Tham
        (0x1B00, 0x1BBF),   // Balinese, Sundanese
        (0x1CC0, 0x1CCF),   // Sundanese Supplement
        (0x2E80, 0x2FDF),   // CJK Radicals Supplement, Kangxi Radicals
        (0x3000, 0x312F),   // CJK Symbols (iteration marks), Hiragana, Katakana, Bopomofo
        (0x3190, 0x31BF),   // Kanbun, Bopomofo Extended
        (0x31F0, 0x31FF),   // Katakana Phonetic Extensions
        (0x3400, 0x4DBF),   // CJK Extension A
        (0x4E00, 0x9FFF),   // CJK Unified Ideographs
        (0xA000, 0xA4CF),   // Yi Syllables, Yi Radicals
        (0xA980, 0xAADF),   // Javanese, Myanmar Ext-B, Cham, Myanmar Ext-A, Tai Viet
        (0xF900, 0xFAFF),   // CJK Compatibility Ideographs
        (0xFF66, 0xFF9F),   // Halfwidth Katakana
        (0x16FE0, 0x18D7F), // Ideographic Symbols, Tangut, Khitan
        (0x1AFF0, 0x1B2FF), // Kana Extensions and Supplement, Nushu
        (0x20000, 0x3FFFF), // CJK Extensions B and later, Compatibility Supplement
    };

    private readonly Dictionary<(UnfoldMode Mode, WordCollectionKind Collection), Bucket> _buckets = new();
    private readonly Dictionary<string, WordRecordHeader> _indexedById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _savedExplainTermCounts = new(StringComparer.Ordinal);

    public void Add(WordRecordHeader header)
    {
        if (header is null || string.IsNullOrWhiteSpace(header.Id))
        {
            return;
        }

        if (_indexedById.TryGetValue(header.Id, out WordRecordHeader? existing))
        {
            Remove(existing);
        }

        Bucket bucket = GetOrCreateBucket(header.Mode, header.Collection);
        bucket.AllIds.Add(header.Id);
        _indexedById[header.Id] = header;

        HashSet<string> tokens = ExtractDocumentTokens(header);
        foreach (string token in tokens)
        {
            if (!bucket.Postings.TryGetValue(token, out HashSet<string>? ids))
            {
                ids = new HashSet<string>(StringComparer.Ordinal);
                bucket.Postings[token] = ids;
            }

            ids.Add(header.Id);
        }

        if (header.Mode == UnfoldMode.Explain &&
            header.Collection == WordCollectionKind.Saved &&
            !string.IsNullOrEmpty(header.NormalizedTerm))
        {
            _savedExplainTermCounts.TryGetValue(header.NormalizedTerm, out int count);
            _savedExplainTermCounts[header.NormalizedTerm] = count + 1;
        }
    }

    public void Remove(WordRecordHeader header)
    {
        if (header is null || string.IsNullOrWhiteSpace(header.Id))
        {
            return;
        }

        if (!_indexedById.Remove(header.Id, out WordRecordHeader? indexed))
        {
            return;
        }

        if (_buckets.TryGetValue((indexed.Mode, indexed.Collection), out Bucket? bucket))
        {
            bucket.AllIds.Remove(indexed.Id);
            HashSet<string> tokens = ExtractDocumentTokens(indexed);
            foreach (string token in tokens)
            {
                if (bucket.Postings.TryGetValue(token, out HashSet<string>? ids))
                {
                    ids.Remove(indexed.Id);
                    if (ids.Count == 0)
                    {
                        bucket.Postings.Remove(token);
                    }
                }
            }
        }

        if (indexed.Mode == UnfoldMode.Explain &&
            indexed.Collection == WordCollectionKind.Saved &&
            !string.IsNullOrEmpty(indexed.NormalizedTerm) &&
            _savedExplainTermCounts.TryGetValue(indexed.NormalizedTerm, out int count))
        {
            if (count <= 1)
            {
                _savedExplainTermCounts.Remove(indexed.NormalizedTerm);
            }
            else
            {
                _savedExplainTermCounts[indexed.NormalizedTerm] = count - 1;
            }
        }
    }

    public int GetCount(UnfoldMode mode, WordCollectionKind collection, DateTime? minLastSeenUtc = null)
    {
        if (!_buckets.TryGetValue((mode, collection), out Bucket? bucket))
        {
            return 0;
        }

        if (minLastSeenUtc is not DateTime minSeen)
        {
            return bucket.AllIds.Count;
        }

        int count = 0;
        foreach (string id in bucket.AllIds)
        {
            if (_indexedById[id].LastSeenAtUtc >= minSeen)
            {
                count++;
            }
        }

        return count;
    }

    public bool IsExplainTermSaved(string normalizedTerm)
    {
        return !string.IsNullOrEmpty(normalizedTerm) &&
               _savedExplainTermCounts.TryGetValue(normalizedTerm, out int count) &&
               count > 0;
    }

    /// <param name="maxResults">Maximum number of newest results to return; 0 returns all matches.</param>
    public IReadOnlyList<WordRecordHeader> Search(
        UnfoldMode mode,
        WordCollectionKind collection,
        string? query,
        int maxResults = 0,
        DateTime? minLastSeenUtc = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxResults);

        if (!_buckets.TryGetValue((mode, collection), out Bucket? bucket) || bucket.AllIds.Count == 0)
        {
            return Array.Empty<WordRecordHeader>();
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            var all = new List<WordRecordHeader>(bucket.AllIds.Count);
            foreach (string id in bucket.AllIds)
            {
                WordRecordHeader header = _indexedById[id];
                if (IsSeenSince(header, minLastSeenUtc))
                {
                    all.Add(header);
                }
            }

            return SortAndLimit(all, maxResults);
        }

        QueryPlan plan = PlanQuery(query);
        if (plan.LookupKeys.Count == 0)
        {
            return Array.Empty<WordRecordHeader>();
        }

        var matchedSets = new List<HashSet<string>>(plan.LookupKeys.Count);
        foreach (string key in plan.LookupKeys)
        {
            if (!bucket.Postings.TryGetValue(key, out HashSet<string>? ids) || ids.Count == 0)
            {
                return Array.Empty<WordRecordHeader>();
            }

            matchedSets.Add(ids);
        }

        matchedSets.Sort(static (a, b) => a.Count.CompareTo(b.Count));
        HashSet<string> smallest = matchedSets[0];

        var results = new List<WordRecordHeader>(smallest.Count);
        foreach (string id in smallest)
        {
            bool inAll = true;
            for (int i = 1; i < matchedSets.Count; i++)
            {
                if (!matchedSets[i].Contains(id))
                {
                    inAll = false;
                    break;
                }
            }

            if (!inAll)
            {
                continue;
            }

            WordRecordHeader header = _indexedById[id];
            if (IsSeenSince(header, minLastSeenUtc) && MatchesUnindexedSegments(header, plan.SegmentsToVerify))
            {
                results.Add(header);
            }
        }

        return SortAndLimit(results, maxResults);
    }

    private Bucket GetOrCreateBucket(UnfoldMode mode, WordCollectionKind collection)
    {
        (UnfoldMode, WordCollectionKind) key = (mode, collection);
        if (!_buckets.TryGetValue(key, out Bucket? bucket))
        {
            bucket = new Bucket();
            _buckets[key] = bucket;
        }

        return bucket;
    }

    private static bool IsSeenSince(WordRecordHeader header, DateTime? minLastSeenUtc)
    {
        return minLastSeenUtc is not DateTime minSeen || header.LastSeenAtUtc >= minSeen;
    }

    private static List<WordRecordHeader> SortAndLimit(List<WordRecordHeader> headers, int maxResults)
    {
        headers.Sort(CompareHeadersNewestFirst);
        if (maxResults > 0 && headers.Count > maxResults)
        {
            headers.RemoveRange(maxResults, headers.Count - maxResults);
        }

        return headers;
    }

    private static int CompareHeadersNewestFirst(WordRecordHeader a, WordRecordHeader b)
    {
        int cmp = b.LastSeenAtUtc.CompareTo(a.LastSeenAtUtc);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = b.CreatedAtUtc.CompareTo(a.CreatedAtUtc);
        if (cmp != 0)
        {
            return cmp;
        }

        return string.CompareOrdinal(a.Id, b.Id);
    }

    private static string?[] GetSearchableFields(WordRecordHeader header)
    {
        return new[]
        {
            header.Term, header.NormalizedTerm, header.Reading, header.Topic, header.Snippet, header.SourceAppTitle,
        };
    }

    private static HashSet<string> ExtractDocumentTokens(WordRecordHeader header)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? field in GetSearchableFields(header))
        {
            if (string.IsNullOrWhiteSpace(field))
            {
                continue;
            }

            foreach (Segment segment in SplitSegments(NormalizeText(field)))
            {
                AddIndexTokens(segment, tokens);
            }
        }

        return tokens;
    }

    private static void AddIndexTokens(Segment segment, HashSet<string> tokens)
    {
        if (segment.Kind == SegmentKind.Word)
        {
            int maxPrefix = Math.Min(segment.Text.Length, MaxIndexedPrefixLength);
            for (int len = 1; len <= maxPrefix; len++)
            {
                tokens.Add(segment.Text.Substring(0, len));
            }

            return;
        }

        string? previous = null;
        foreach (Rune rune in segment.Text.EnumerateRunes())
        {
            string current = rune.ToString();
            tokens.Add(current);
            if (previous is not null)
            {
                tokens.Add(previous + current);
            }

            previous = current;
        }
    }

    // Postings only cover word prefixes up to MaxIndexedPrefixLength and script-run unigrams/bigrams,
    // so longer query segments are looked up by their indexed keys and then verified against the fields.
    private static QueryPlan PlanQuery(string query)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var toVerify = new List<Segment>();
        foreach (Segment segment in SplitSegments(NormalizeText(query)))
        {
            if (segment.Kind == SegmentKind.Word)
            {
                if (segment.Text.Length <= MaxIndexedPrefixLength)
                {
                    keys.Add(segment.Text);
                    continue;
                }

                keys.Add(segment.Text.Substring(0, MaxIndexedPrefixLength));
                toVerify.Add(segment);
                continue;
            }

            string? previous = null;
            int runeCount = 0;
            foreach (Rune rune in segment.Text.EnumerateRunes())
            {
                string current = rune.ToString();
                if (previous is not null)
                {
                    keys.Add(previous + current);
                }

                previous = current;
                runeCount++;
            }

            if (runeCount == 1)
            {
                keys.Add(segment.Text);
            }
            else if (runeCount > 2)
            {
                toVerify.Add(segment);
            }
        }

        return new QueryPlan(keys, toVerify);
    }

    private static bool MatchesUnindexedSegments(WordRecordHeader header, List<Segment> segments)
    {
        if (segments.Count == 0)
        {
            return true;
        }

        var normalizedFields = new List<string>(6);
        foreach (string? field in GetSearchableFields(header))
        {
            if (!string.IsNullOrWhiteSpace(field))
            {
                normalizedFields.Add(NormalizeText(field));
            }
        }

        foreach (Segment segment in segments)
        {
            if (!normalizedFields.Exists(field => ContainsSegment(field, segment)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsSegment(string field, Segment segment)
    {
        if (segment.Kind == SegmentKind.ScriptRun)
        {
            return field.Contains(segment.Text, StringComparison.Ordinal);
        }

        // A word segment matches when it is a prefix of a field word, i.e. it starts at a word boundary.
        for (int i = field.IndexOf(segment.Text, StringComparison.Ordinal);
             i >= 0;
             i = field.IndexOf(segment.Text, i + 1, StringComparison.Ordinal))
        {
            if (i == 0)
            {
                return true;
            }

            // Ill-formed UTF-16 decodes to U+FFFD, a separator, matching how SplitSegments treats it.
            Rune.DecodeLastFromUtf16(field.AsSpan(0, i), out Rune before, out _);
            if (ClassifyRune(before) != SegmentKind.Word)
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeText(string text)
    {
        return text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
    }

    private static List<Segment> SplitSegments(string normalized)
    {
        var segments = new List<Segment>();
        SegmentKind? openKind = null;
        int start = 0;
        int index = 0;
        while (index < normalized.Length)
        {
            Rune.DecodeFromUtf16(normalized.AsSpan(index), out Rune rune, out int consumed);
            SegmentKind? kind = ClassifyRune(rune);
            if (kind != openKind)
            {
                if (openKind is SegmentKind open)
                {
                    segments.Add(new Segment(normalized.Substring(start, index - start), open));
                }

                start = index;
                openKind = kind;
            }

            index += consumed;
        }

        if (openKind is SegmentKind last)
        {
            segments.Add(new Segment(normalized.Substring(start), last));
        }

        return segments;
    }

    /// <returns>The segment kind the rune belongs to, or null when the rune separates segments.</returns>
    private static SegmentKind? ClassifyRune(Rune rune)
    {
        if (IsUnspacedScriptRune(rune))
        {
            return SegmentKind.ScriptRun;
        }

        return IsWordRune(rune) ? SegmentKind.Word : null;
    }

    private static bool IsWordRune(Rune rune)
    {
        if (Rune.IsLetterOrDigit(rune))
        {
            return true;
        }

        UnicodeCategory category = Rune.GetUnicodeCategory(rune);
        return category == UnicodeCategory.NonSpacingMark ||
               category == UnicodeCategory.SpacingCombiningMark;
    }

    // Punctuation and symbols inside unspaced blocks (e.g. 、。「」) still separate segments.
    private static bool IsUnspacedScriptRune(Rune rune)
    {
        int value = rune.Value;
        foreach ((int start, int end) in UnspacedScriptBlocks)
        {
            if (value < start)
            {
                return false;
            }

            if (value <= end)
            {
                return IsWordRune(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.LetterNumber;
            }
        }

        return false;
    }

    private enum SegmentKind
    {
        Word,
        ScriptRun,
    }

    private readonly record struct Segment(string Text, SegmentKind Kind);

    private sealed record QueryPlan(HashSet<string> LookupKeys, List<Segment> SegmentsToVerify);

    private sealed class Bucket
    {
        public HashSet<string> AllIds { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, HashSet<string>> Postings { get; } = new(StringComparer.Ordinal);
    }
}
