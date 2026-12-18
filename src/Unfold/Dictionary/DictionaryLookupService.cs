using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Unfold.Models;

namespace Unfold.Dictionary;

public sealed class DictionaryLookupService
{
    private const int MaxBackscanChars = 7;
    private const int MaxSpanChars = 16;
    private const int MaxEntriesPerPack = 32;
    private const int MaxMergedGlosses = 64;
    private const int MaxRawPerPackSurface = 128;
    private const int MaxPostingsPerRedirectTarget = 32;
    private const int MaxRedirectExpansions = 64;

    private static readonly DecodeLimits JapaneseLimits = new(4, MaxEntriesPerPack, MaxEntriesPerPack * 4);
    private static readonly DecodeLimits GeneralLimits = new(1, MaxEntriesPerPack, MaxEntriesPerPack * 4);
    private static readonly string[] NoReasons = Array.Empty<string>();
    private static readonly string[] DefaultRedirectReasons = { "inflected" };

    private readonly DictionaryPackManager _packManager;

    public DictionaryLookupService(DictionaryPackManager packManager) => _packManager = packManager;

    public DictionaryLookupResult Lookup(CaptureContext context) => Run(context.CursorSpan, context.Term);
    internal DictionaryLookupResult Lookup(string term) => Run(null, term);

    public DictionaryLookupResult LookupTerm(string term) => Run(null, term);

    internal DictionaryKanjiMatch? LookupFirstKanji(string expression)
    {
        foreach (Rune rune in expression.EnumerateRunes())
        {
            if (WordScanHelpers.IsCjkIdeograph(rune) &&
                FindKanji(_packManager.GetEnabledReaders(), rune.ToString()) is { } match)
                return match;
        }
        return null;
    }

    private DictionaryLookupResult Run(CursorTextSpan? cursorSpan, string term)
    {
        var stopwatch = Stopwatch.StartNew();
        var readers = _packManager.GetEnabledReaders();
        if (readers.Count == 0) return DictionaryLookupResult.NoPacks(term);

        var japaneseSpan = cursorSpan is null
            ? WordScanHelpers.SpanAtFirstJapanese(term)
            : WordScanHelpers.AnchorAtJapanese(cursorSpan);
        if (japaneseSpan is not null) return LookupJapanese(readers, japaneseSpan, term, stopwatch);

        string word = (cursorSpan is null ? null : WordScanHelpers.ExtractWord(cursorSpan)) ?? term.Trim();
        return LookupGeneral(readers, word, stopwatch);
    }

    private static DictionaryLookupResult LookupJapanese(
        IReadOnlyList<CompiledPackReader> readers, CursorTextSpan span, string fallbackDisplay, Stopwatch stopwatch)
    {
        string line = span.LineText;
        int anchor = span.CursorOffset;
        Rune anchorRune = Rune.GetRuneAt(line, anchor);
        int anchorEnd = anchor + anchorRune.Utf16SequenceLength;
        var hits = new List<TermHit>();

        // Every span covers the anchor rune: start <= anchor < end, never splitting a surrogate pair.
        for (int start = anchor; start >= Math.Max(0, anchor - MaxBackscanChars); start--)
        {
            if (start < anchor && (WordScanHelpers.IsBoundary(line[start]) || WordScanHelpers.IsNonJapaneseLetterAt(line, start))) break;
            if (WordScanHelpers.IsInsideSurrogatePair(line, start)) continue;

            int maxEnd = Math.Min(line.Length, start + MaxSpanChars);
            for (int end = anchorEnd; end <= maxEnd; end++)
            {
                if (end > anchorEnd && (WordScanHelpers.IsBoundary(line[end - 1]) || WordScanHelpers.IsNonJapaneseLetterAt(line, end - 1))) break;
                if (WordScanHelpers.IsInsideSurrogatePair(line, end)) continue;

                string surface = line.Substring(start, end - start);
                foreach (var candidate in JapaneseCandidates(surface))
                    for (int packIndex = 0; packIndex < readers.Count; packIndex++)
                        ProbeTerms(readers[packIndex], packIndex, surface, candidate, hits);
            }
        }

        var decoded = ResolveAndDecode(hits, JapaneseLimits);
        var kanji = WordScanHelpers.IsCjkIdeograph(anchorRune) ? FindKanji(readers, anchorRune.ToString()) : null;
        return BuildResult(readers, decoded, kanji, fallbackDisplay, stopwatch);
    }

    private static DictionaryLookupResult LookupGeneral(
        IReadOnlyList<CompiledPackReader> readers, string word, Stopwatch stopwatch)
    {
        var candidates = WordScanHelpers.EnglishCandidates(word);
        var hits = new List<TermHit>();
        for (int packIndex = 0; packIndex < readers.Count; packIndex++)
        {
            var reader = readers[packIndex];
            // English stems would invent bogus lemmas for other languages, so those packs get the exact form only.
            int count = WordScanHelpers.IsEnglishSource(reader.Manifest.SourceLanguage) ? candidates.Count : 1;
            for (int i = 0; i < count; i++)
                ProbeTerms(reader, packIndex, word, candidates[i], hits);
        }

        return BuildResult(readers, ResolveAndDecode(hits, GeneralLimits), null, word, stopwatch);
    }

    private static DictionaryLookupResult BuildResult(
        IReadOnlyList<CompiledPackReader> readers,
        (List<DictionaryTermMatch> Matches, List<string> Surfaces, Dictionary<string, DictionaryPackMatch> Packs) decoded,
        DictionaryKanjiMatch? kanji,
        string fallbackDisplay,
        Stopwatch stopwatch)
    {
        if (kanji is not null && !decoded.Packs.ContainsKey(kanji.PackId))
        {
            foreach (var reader in readers)
            {
                if (string.Equals(reader.Manifest.Id, kanji.PackId, StringComparison.Ordinal))
                {
                    decoded.Packs[kanji.PackId] = DictionaryLookupRanker.BuildPackMatch(reader);
                    break;
                }
            }
        }

        string display = decoded.Surfaces.Count > 0 ? decoded.Surfaces[0] : kanji?.Entry.Character ?? fallbackDisplay;
        return new DictionaryLookupResult(display, decoded.Matches, decoded.Surfaces, kanji, true, stopwatch.ElapsedMilliseconds, decoded.Packs);
    }

    private static IEnumerable<DeinflectCandidate> JapaneseCandidates(string surface)
    {
        bool single = surface.Length == 1 || (surface.Length == 2 && char.IsSurrogatePair(surface[0], surface[1]));
        return single && !WordScanHelpers.IsKana(Rune.GetRuneAt(surface, 0))
            ? new[] { new DeinflectCandidate(surface, 0, NoReasons) }
            : JapaneseDeinflector.Deinflect(surface);
    }

    private static void ProbeTerms(
        CompiledPackReader reader, int packIndex, string surface, DeinflectCandidate candidate, List<TermHit> hits)
    {
        if (reader.Manifest.Kind == DictionaryPackKind.Kanji) return;

        string key = DictionaryTextNormalizer.NormalizeKey(candidate.Lemma);
        if (key.Length == 0) return;

        QueryCaseShape queryCase = DictionaryLookupRanker.ClassifyQueryCase(surface);
        ProbeKey(reader, packIndex, surface, key, queryCase, candidate, isKanaFolded: false, hits);
        string folded = DictionaryTextNormalizer.KatakanaToHiragana(key);
        if (!string.Equals(folded, key, StringComparison.Ordinal))
            ProbeKey(reader, packIndex, surface, folded, queryCase, candidate, isKanaFolded: true, hits);
    }

    private static void ProbeKey(
        CompiledPackReader reader, int packIndex, string surface, string key,
        QueryCaseShape queryCase, DeinflectCandidate candidate, bool isKanaFolded, List<TermHit> hits)
    {
        uint reqPos = candidate.RequiredPosMask;
        foreach (DictionaryKeyPosting posting in reader.FindPostings(key))
        {
            if (reqPos != 0 && posting.PosMask != 0 && (posting.PosMask & reqPos) == 0) continue;
            hits.Add(new TermHit(reader, packIndex, posting, surface, key, queryCase, candidate.Reasons, isKanaFolded));
        }
    }

    private static (List<DictionaryTermMatch> Matches, List<string> Surfaces, Dictionary<string, DictionaryPackMatch> Packs)
        ResolveAndDecode(List<TermHit> rawHits, DecodeLimits limits)
    {
        rawHits.Sort(static (x, y) => DictionaryLookupRanker.ComparePreDecode(x.ToPreDecodeKey(), y.ToPreDecodeKey()));
        var cache = new Dictionary<(int, long), DictionaryTermEntry?>();
        List<DictionaryLookupRanker.RankedTermInput> decoded = DecodeAndExpandRedirects(rawHits, cache, limits);
        return DictionaryLookupRanker.RankAndMaterialize(
            decoded, limits.MaxSurfaces, limits.MaxPerPackPerSurface, limits.MaxTotal, MaxMergedGlosses);
    }

    private static List<DictionaryLookupRanker.RankedTermInput> DecodeAndExpandRedirects(
        List<TermHit> rawHits, Dictionary<(int, long), DictionaryTermEntry?> cache, DecodeLimits limits)
    {
        var decoded = new List<DictionaryLookupRanker.RankedTermInput>(Math.Min(rawHits.Count, limits.MaxTotal * 2));
        var surfaces = new HashSet<string>(StringComparer.Ordinal);
        var rawByPackSurface = new Dictionary<(int, string), int>();
        int surfaceCap = limits.MaxSurfaces + 2;
        int redirectExpansions = 0;

        foreach (var hit in rawHits)
        {
            if (surfaces.Count >= surfaceCap && !surfaces.Contains(hit.Surface)) continue;

            var ps = (hit.PackIndex, hit.Surface);
            rawByPackSurface.TryGetValue(ps, out int rawCount);
            if (rawCount >= MaxRawPerPackSurface) continue;
            rawByPackSurface[ps] = rawCount + 1;

            var entry = ReadCachedTerm(hit.Reader, hit.PackIndex, hit.Posting.EntryOffset, cache);
            if (entry is null) continue;
            if (!entry.IsRedirect)
            {
                decoded.Add(hit.ToRankedInput(entry));
                surfaces.Add(hit.Surface);
                continue;
            }

            if (redirectExpansions >= MaxRedirectExpansions) continue;

            string[] targets = entry.RedirectTargets!;
            string[]? reasons = entry.RedirectReasons;
            for (int i = 0; i < targets.Length && redirectExpansions < MaxRedirectExpansions; i++)
            {
                string targetKey = DictionaryTextNormalizer.NormalizeKey(targets[i]);
                if (targetKey.Length == 0) continue;

                QueryCaseShape targetCase = DictionaryLookupRanker.ClassifyQueryCase(targets[i]);
                var combined = CombineReasons(hit.Reasons, reasons is not null && i < reasons.Length ? reasons[i] : null);
                var postings = new List<DictionaryKeyPosting>(hit.Reader.FindPostings(targetKey));
                postings.Sort((a, b) => DictionaryLookupRanker.ComparePreDecode(
                    new PreDecodeHitRankKey(hit.Surface.Length, combined.Count, hit.IsKanaFolded, targetCase, a, hit.PackIndex),
                    new PreDecodeHitRankKey(hit.Surface.Length, combined.Count, hit.IsKanaFolded, targetCase, b, hit.PackIndex)));

                int addedForTarget = 0;
                foreach (var posting in postings)
                {
                    if (addedForTarget >= MaxPostingsPerRedirectTarget || redirectExpansions >= MaxRedirectExpansions) break;
                    var target = ReadCachedTerm(hit.Reader, hit.PackIndex, posting.EntryOffset, cache);
                    if (target is null || target.IsRedirect) continue;

                    var targetHit = hit with { Posting = posting, MatchedKey = targetKey, Reasons = combined };
                    decoded.Add(targetHit.ToRankedInput(target));
                    surfaces.Add(hit.Surface);
                    addedForTarget++;
                    redirectExpansions++;
                }
            }
        }

        return decoded;
    }

    private static DictionaryTermEntry? ReadCachedTerm(
        CompiledPackReader reader, int packIndex, long offset, Dictionary<(int, long), DictionaryTermEntry?> cache)
    {
        var key = (packIndex, offset);
        if (!cache.TryGetValue(key, out var entry)) cache.Add(key, entry = reader.ReadTermEntry(offset));
        return entry;
    }

    private static IReadOnlyList<string> CombineReasons(IReadOnlyList<string> existing, string? redirectReason)
    {
        string trimmed = redirectReason?.Trim() ?? string.Empty;
        if (trimmed.Length == 0) return existing.Count > 0 ? existing : DefaultRedirectReasons;
        if (existing.Count == 0) return new[] { trimmed };
        if (DictionaryLookupRanker.ContainsString(existing, trimmed, StringComparison.OrdinalIgnoreCase)) return existing;
        var combined = new List<string>(existing.Count + 1);
        combined.AddRange(existing);
        combined.Add(trimmed);
        return combined;
    }

    private static DictionaryKanjiMatch? FindKanji(IReadOnlyList<CompiledPackReader> readers, string character)
    {
        var exact = FindKanjiExact(readers, character);
        if (exact is not null) return exact;
        string normalized = DictionaryTextNormalizer.NormalizeKey(character);
        return normalized.Length == 0 || string.Equals(normalized, character, StringComparison.Ordinal)
            ? null
            : FindKanjiExact(readers, normalized);
    }

    private static DictionaryKanjiMatch? FindKanjiExact(IReadOnlyList<CompiledPackReader> readers, string character)
    {
        foreach (var reader in readers)
        {
            var m = reader.Manifest;
            if (m.Kind == DictionaryPackKind.Terms) continue;
            var entry = reader.FindKanji(character);
            if (entry is not null) return new DictionaryKanjiMatch(entry, m.Id, m.Title, m.Attribution);
        }

        return null;
    }

    private readonly record struct TermHit(
        CompiledPackReader Reader, int PackIndex, DictionaryKeyPosting Posting, string Surface,
        string MatchedKey, QueryCaseShape QueryCase, IReadOnlyList<string> Reasons, bool IsKanaFolded)
    {
        public PreDecodeHitRankKey ToPreDecodeKey() =>
            new(Surface.Length, Reasons.Count, IsKanaFolded, QueryCase, Posting, PackIndex);

        public DictionaryLookupRanker.RankedTermInput ToRankedInput(DictionaryTermEntry entry) =>
            new(Reader, PackIndex, Posting, Surface, MatchedKey, QueryCase, Reasons, IsKanaFolded, entry);
    }

    private readonly record struct DecodeLimits(int MaxSurfaces, int MaxPerPackPerSurface, int MaxTotal);
}
