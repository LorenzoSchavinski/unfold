using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Text;
using static Unfold.Capture.OcrScriptFamily;

namespace Unfold.Capture;

public enum OcrScriptFamily
{
    Unknown,
    Latin,
    Japanese,
    Chinese,
    Hangul,
    Cyrillic,
    Arabic,
    Hebrew,
    Greek,
    Devanagari,
    Thai,
    OtherNonLatin
}

public readonly record struct OcrCandidate(
    string LanguageTag,
    string Text,
    int WordCount,
    int SingleCharWordCount,
    bool IsPrimary);

// Picks among installed Windows OCR recognizers from script evidence in the recognized text alone, never by language.
public static class OcrRecognizerSelector
{
    public const int MaxHoverFallbackRetries = 4;
    public const int MaxRegionFallbackRetries = 5;

    private const string AutoLanguageKey = "Auto";
    private const double NoiseRatioLimit = 0.30;
    private const double StrongNoiseRatioLimit = 0.15;
    private const int TinyMaxLettersOrDigits = 2;
    private const int ShortDigitRunMaxDigits = 3;
    private const int StrongMinNativeLetters = 2;
    private const double StrongMinNativeShare = 0.9;
    private const double DenseLetterWeight = 2.0;
    private const double NeutralLetterWeight = 0.5;
    private const double DigitWeight = 0.5;
    private const double KanaConfirmationBonus = 0.5;
    private const double ForeignLetterPenalty = 1.0;
    private const double SymbolPenalty = 1.5;
    private const double GibberishTokenPenalty = 2.0;
    private const double SingleCharWordPenalty = 0.5;
    private const double TinyTextPenalty = 1.0;
    private const double EmptyTextPenalty = 1000.0;
    private const double PrimaryTieBreaker = 0.25;

    private static readonly char[] SubtagSeparators = ['-', '_'];

    private static readonly Dictionary<string, OcrScriptFamily> ScriptSubtags = BuildFamilyMap(
    [
        (Latin, "Latn"),
        (Japanese, "Jpan Kana Hira"),
        (Chinese, "Hans Hant Hani"),
        (Hangul, "Hang Kore"),
        (Cyrillic, "Cyrl"),
        (Arabic, "Arab"),
        (Hebrew, "Hebr"),
        (Greek, "Grek"),
        (Devanagari, "Deva"),
        (Thai, "Thai"),
    ]);

    private static readonly Dictionary<string, OcrScriptFamily> LanguageScripts = BuildFamilyMap(
    [
        (Latin, "af az bs ca cs cy da de en es et eu fi fil fr ga gl hr hu id is it lb lt lv ms mt nb nl nn no pl pt ro "
            + "sk sl sq sv sw tl tr uz vi"),
        (Japanese, "ja"),
        (Chinese, "zh"),
        (Hangul, "ko"),
        (Cyrillic, "be bg kk ky mk mn ru sr tg tt uk"),
        (Arabic, "ar fa ps sd ug ur"),
        (Hebrew, "he iw yi"),
        (Greek, "el"),
        (Devanagari, "hi mr ne sa"),
        (Thai, "th"),
        (OtherNonLatin, "am bn gu hy ka km kn lo ml my or pa si ta te"),
    ]);

    public static bool IsAutoLanguage([NotNullWhen(false)] string? languageTag) =>
        string.IsNullOrWhiteSpace(languageTag) ||
        string.Equals(languageTag.Trim(), AutoLanguageKey, StringComparison.OrdinalIgnoreCase);

    public static OcrScriptFamily GetExpectedScriptFamily(string? languageTag)
    {
        string[] subtags = languageTag?.Split(SubtagSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        if (subtags.Length == 0)
        {
            return Unknown;
        }

        for (int i = 1; i < subtags.Length; i++)
        {
            if (ScriptSubtags.TryGetValue(subtags[i], out OcrScriptFamily scriptFamily))
            {
                return scriptFamily;
            }
        }

        return LanguageScripts.GetValueOrDefault(subtags[0], Unknown);
    }

    // Han ideographs report as Chinese, which Japanese also accepts as native. Non-letters report Unknown.
    public static OcrScriptFamily ClassifyRuneScript(Rune rune) => !Rune.IsLetter(rune) ? Unknown : rune.Value switch
    {
        <= 0x02FF or (>= 0x1E00 and <= 0x1EFF) or (>= 0x2C60 and <= 0x2C7F) or (>= 0xA720 and <= 0xA7FF)
            or (>= 0xFB00 and <= 0xFB06) or (>= 0xFF21 and <= 0xFF3A) or (>= 0xFF41 and <= 0xFF5A) => Latin,
        (>= 0x0370 and <= 0x03FF) or (>= 0x1F00 and <= 0x1FFF) => Greek,
        (>= 0x0400 and <= 0x052F) or (>= 0x1C80 and <= 0x1C8F) => Cyrillic,
        (>= 0x0590 and <= 0x05FF) or (>= 0xFB1D and <= 0xFB4F) => Hebrew,
        (>= 0x0600 and <= 0x06FF) or (>= 0x0750 and <= 0x077F) or (>= 0x08A0 and <= 0x08FF)
            or (>= 0xFB50 and <= 0xFDFF) or (>= 0xFE70 and <= 0xFEFF) => Arabic,
        >= 0x0900 and <= 0x097F => Devanagari,
        >= 0x0E00 and <= 0x0E7F => Thai,
        (>= 0x3040 and <= 0x30FF) or (>= 0x31F0 and <= 0x31FF) or (>= 0xFF65 and <= 0xFF9F)
            or (>= 0x1B000 and <= 0x1B16F) => Japanese,
        (>= 0x1100 and <= 0x11FF) or (>= 0x3130 and <= 0x318F) or (>= 0xAC00 and <= 0xD7FF)
            or (>= 0xFFA0 and <= 0xFFDC) => Hangul,
        (>= 0x3005 and <= 0x3007) or (>= 0x3100 and <= 0x312F) or (>= 0x31A0 and <= 0x31BF) or (>= 0x3400 and <= 0x4DBF)
            or (>= 0x4E00 and <= 0x9FFF) or (>= 0xF900 and <= 0xFAFF) or (>= 0x20000 and <= 0x323AF) => Chinese,
        _ => OtherNonLatin,
    };

    public static bool IsCjkLetter(Rune rune) => ClassifyRuneScript(rune) is Japanese or Chinese;

    public static bool ContainsCjkLetter(string text) => text.EnumerateRunes().Any(IsCjkLetter);

    public static bool HasLetterOrDigit(string text) => text.EnumerateRunes().Any(Rune.IsLetterOrDigit);

    public static bool IsSingleCharWord(string word) => word.EnumerateRunes().Count(Rune.IsLetterOrDigit) == 1;

    public static int GetRuneStartAtFraction(string text, double fraction) =>
        OcrTextLayout.GetRuneStartAtFraction(text, fraction);

    // One recognizer per uncovered script family comes before extra variants of already covered families.
    public static IReadOnlyList<string> PlanFallbackLanguages(
        string primaryTag, IReadOnlyList<string> installedTags, IReadOnlyList<string>? userProfileTags, int maxRetries)
    {
        // Distinct keeps first occurrences and OrderBy is stable, so installed order breaks profile-rank ties.
        IEnumerable<string> ranked = installedTags
            .Where(tag => !string.Equals(tag, primaryTag, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(tag => GetProfileRank(tag, userProfileTags));
        var covered = new HashSet<OcrScriptFamily> { GetExpectedScriptFamily(primaryTag) };
        var newScripts = new List<string>();
        var variants = new List<string>();
        foreach (string tag in ranked)
        {
            OcrScriptFamily family = GetExpectedScriptFamily(tag);
            // Unmapped tags cannot be shown to share a script, so each counts as its own family.
            (family == Unknown || covered.Add(family) ? newScripts : variants).Add(tag);
        }

        return newScripts.Concat(variants).Take(Math.Max(0, maxRetries)).ToArray();
    }

    public static bool ShouldTryFallbacks(in OcrCandidate primary, bool allowSingleCharacter)
    {
        TextStats stats = Analyze(primary);
        if (stats.LettersOrDigits == 0 || stats.SymbolRatio >= NoiseRatioLimit ||
            (stats.Expected != Unknown && stats.Native * 2 < stats.Letters))
        {
            return true;
        }

        // Latin recognizers commonly hallucinate one or two letters from glyphs of other scripts.
        bool isTiny = stats.IsDense
            ? stats.LettersOrDigits == 1 && !allowSingleCharacter && !IsSingleDenseNativeGlyph(primary, stats)
            : stats.LettersOrDigits <= TinyMaxLettersOrDigits;
        return isTiny || stats.IsFragmented || stats.IsGibberish;
    }

    // Short words retry even on a clean line: wrong-script recognizers read dense glyphs such as "禅" as "44", "lt" or "H".
    // Numbers are not banned: a real "44" reads the same in fallbacks, so the primary tie breaker keeps it.
    public static bool ShouldTryHoverFallbacks(in OcrCandidate word, in OcrCandidate line, bool allowSingleCharacter)
    {
        if (ShouldTryFallbacks(line, allowSingleCharacter))
        {
            return true;
        }

        TextStats stats = Analyze(word);
        return stats.LettersOrDigits == 0
            || stats.SymbolRatio >= NoiseRatioLimit
            || stats.IsGibberish
            || (stats.Expected != Unknown && stats.Native < stats.Letters)
            || (!stats.IsDense && stats.LettersOrDigits <= TinyMaxLettersOrDigits)
            || (stats.Letters == 0 && stats.Digits <= ShortDigitRunMaxDigits);
    }

    public static bool IsStrongNativeEvidence(in OcrCandidate candidate) =>
        IsStrongNativeEvidence(candidate, Analyze(candidate));

    // Han-only text is native to both Japanese and Chinese, so a pending recognizer of the other still gets a turn.
    public static bool CanStopRetrying(in OcrCandidate candidate, IReadOnlyList<string> plannedTags, int nextIndex)
    {
        TextStats stats = Analyze(candidate);
        if (!IsStrongNativeEvidence(candidate, stats))
        {
            return false;
        }

        if (stats.Kana > 0 || stats.Han == 0)
        {
            return true;
        }

        for (int i = nextIndex; i < plannedTags.Count; i++)
        {
            OcrScriptFamily pending = GetExpectedScriptFamily(plannedTags[i]);
            if (pending is Japanese or Chinese && pending != stats.Expected)
            {
                return false;
            }
        }

        return true;
    }

    public static double ScoreCandidate(in OcrCandidate candidate)
    {
        TextStats stats = Analyze(candidate);
        double score = candidate.IsPrimary ? PrimaryTieBreaker : 0.0;
        if (stats.LettersOrDigits == 0)
        {
            return score - EmptyTextPenalty;
        }

        double evidence = stats.Native + (stats.NativeDense * (DenseLetterWeight - 1.0))
            + (stats.Neutral * NeutralLetterWeight) + (stats.Digits * DigitWeight)
            + (stats.Expected == Japanese ? stats.Kana * KanaConfirmationBonus : 0.0);
        score += evidence * stats.LettersOrDigits / (stats.LettersOrDigits + stats.Symbols);
        score -= (stats.Foreign * ForeignLetterPenalty) + (stats.Symbols * SymbolPenalty)
            + (stats.GibberishTokens * GibberishTokenPenalty);

        // Ideographic and syllabic scripts legitimately produce one-character words.
        if (!stats.IsDense)
        {
            score -= candidate.SingleCharWordCount * SingleCharWordPenalty;
            score -= stats.LettersOrDigits <= TinyMaxLettersOrDigits ? TinyTextPenalty : 0.0;
        }

        return score;
    }

    // Ties keep the earliest candidate, so callers list the primary result first.
    public static int SelectBestIndex(IReadOnlyList<OcrCandidate> candidates) =>
        SelectMaxIndex(candidates, static candidate => ScoreCandidate(candidate));

    // Local evidence (such as the hovered word) decides; its context (such as the hit line) breaks exact ties.
    public static int SelectBestIndex(IReadOnlyList<(OcrCandidate Local, OcrCandidate Context)> candidates) =>
        SelectMaxIndex(candidates, static pair => (ScoreCandidate(pair.Local), ScoreCandidate(pair.Context)));

    internal static string GetPrimarySubtag(string tag)
    {
        int separator = tag.IndexOfAny(SubtagSeparators);
        return separator < 0 ? tag : tag[..separator];
    }

    private static int GetProfileRank(string tag, IReadOnlyList<string>? userProfileTags)
    {
        if (userProfileTags is null)
        {
            return int.MaxValue;
        }

        string primarySubtag = GetPrimarySubtag(tag);
        for (int i = 0; i < userProfileTags.Count; i++)
        {
            if (string.Equals(GetPrimarySubtag(userProfileTags[i]), primarySubtag, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return int.MaxValue;
    }

    private static int SelectMaxIndex<T, TScore>(IReadOnlyList<T> items, Func<T, TScore> score)
        where TScore : IComparable<TScore>
    {
        int bestIndex = 0;
        TScore bestScore = score(items[0]);
        for (int i = 1; i < items.Count; i++)
        {
            TScore current = score(items[i]);
            if (current.CompareTo(bestScore) > 0)
            {
                (bestScore, bestIndex) = (current, i);
            }
        }

        return bestIndex;
    }

    private static bool IsStrongNativeEvidence(in OcrCandidate candidate, TextStats stats)
    {
        if (stats.Expected == Unknown || stats.GibberishTokens > 0 || stats.IsFragmented)
        {
            return false;
        }

        if (stats.Native >= StrongMinNativeLetters
            && stats.Native >= stats.Letters * StrongMinNativeShare
            && stats.SymbolRatio < StrongNoiseRatioLimit)
        {
            return true;
        }

        return stats.Expected != Latin && IsSingleDenseNativeGlyph(candidate, stats);
    }

    // A single clean ideographic/syllabic glyph (such as "愛" or "한") is complete native evidence on its own.
    private static bool IsSingleDenseNativeGlyph(in OcrCandidate candidate, TextStats stats) =>
        candidate.WordCount == 1 && stats.IsDense && stats.Native == stats.Letters && stats.Native >= 1
        && stats.Digits == 0 && stats.Symbols == 0;

    private static TextStats Analyze(in OcrCandidate candidate)
    {
        OcrScriptFamily expected = GetExpectedScriptFamily(candidate.LanguageTag);
        var stats = new TextStats { Expected = expected };
        foreach (Rune rune in candidate.Text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark
                or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                continue;
            }

            if (Rune.IsDigit(rune))
            {
                stats.Digits++;
                continue;
            }

            if (!Rune.IsLetter(rune))
            {
                stats.Symbols++;
                continue;
            }

            stats.Letters++;
            OcrScriptFamily family = ClassifyRuneScript(rune);
            int dense = family is Japanese or Chinese or Hangul ? 1 : 0;
            stats.Kana += family == Japanese ? 1 : 0;
            stats.Han += family == Chinese ? 1 : 0;
            stats.Dense += dense;
            if (family == expected || (expected == Japanese && family == Chinese))
            {
                stats.Native++;
                stats.NativeDense += dense;
            }
            else if (expected == Unknown || family == Latin)
            {
                // Most recognizers read embedded Latin words, so Latin is neutral evidence outside Latin languages.
                stats.Neutral++;
            }
            else
            {
                stats.Foreign++;
            }
        }

        foreach (string token in candidate.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            stats.Tokens++;
            stats.GibberishTokens += IsGibberishToken(token) ? 1 : 0;
        }

        stats.IsFragmented = !stats.IsDense && candidate.WordCount >= 2 && candidate.SingleCharWordCount * 2 > candidate.WordCount;
        return stats;
    }

    // Flags misread shapes such as "HpH" (internal capitals) or "l3" (short letter/digit mixes).
    private static bool IsGibberishToken(string token)
    {
        int letters = 0;
        int digits = 0;
        int lowerToUpper = 0;
        bool previousLower = false;
        foreach (Rune rune in token.EnumerateRunes())
        {
            digits += Rune.IsDigit(rune) ? 1 : 0;
            letters += Rune.IsLetter(rune) ? 1 : 0;
            lowerToUpper += previousLower && Rune.IsUpper(rune) ? 1 : 0;
            previousLower = Rune.IsLower(rune);
        }

        bool isShortLetterDigitMix = letters > 0 && digits > 0 && letters + digits <= 3;
        return isShortLetterDigitMix || lowerToUpper >= 2 || (lowerToUpper == 1 && letters <= 4);
    }

    private static Dictionary<string, OcrScriptFamily> BuildFamilyMap((OcrScriptFamily Family, string Subtags)[] groups)
    {
        var map = new Dictionary<string, OcrScriptFamily>(StringComparer.OrdinalIgnoreCase);
        foreach ((OcrScriptFamily family, string subtags) in groups)
        {
            foreach (string subtag in subtags.Split(' '))
            {
                map[subtag] = family;
            }
        }

        return map;
    }

    private struct TextStats
    {
        public OcrScriptFamily Expected;
        public int Letters, Digits, Symbols, Native, NativeDense, Neutral, Foreign, Kana, Han, Dense, Tokens, GibberishTokens;
        public bool IsFragmented;

        public readonly int LettersOrDigits => Letters + Digits;

        public readonly double SymbolRatio => Symbols == 0 ? 0.0 : Symbols / (double)(LettersOrDigits + Symbols);

        public readonly bool IsDense => Dense > 0 && Dense * 2 >= Letters;

        public readonly bool IsGibberish => GibberishTokens > 0 && GibberishTokens * 3 >= Tokens;
    }
}
