using System;
using System.Collections.Generic;

namespace Unfold.Services;

/// <summary>Heuristic source language detection. Returns null when the evidence is too weak to commit to a language.</summary>
internal static class LanguageDetector
{
    // A non-Latin script only wins when it is a real share of the text, so Latin prose quoting a short foreign term stays Latin.
    private const int NonLatinMajorityPercent = 35;
    private const int DiacriticWeight = 2;

    private static readonly int ScriptCount = Enum.GetValues<Script>().Length;
    private static readonly (char First, char Last, Script Script)[] ScriptRanges =
    [
        ('぀', 'ヿ', Script.Kana), ('ㇰ', 'ㇿ', Script.Kana), ('ｦ', 'ﾟ', Script.Kana),
        ('가', '힯', Script.Hangul), ('ᄀ', 'ᇿ', Script.Hangul), ('㄰', '㆏', Script.Hangul),
        ('一', '鿿', Script.Han), ('㐀', '䶿', Script.Han),
        ('Ѐ', 'ӿ', Script.Cyrillic),
        ('؀', 'ۿ', Script.Arabic),
        ('Ͱ', 'Ͽ', Script.Greek),
        ('ऀ', 'ॿ', Script.Devanagari),
    ];

    // Distinctive letters are stronger evidence than common short words, so diacritic markers weigh double.
    private static readonly LanguageMarkers[] LatinLanguages =
    [
        new("pt-BR", ["ã", "õ", "ção", "ções"], ["não", "são", "você", "também", "com", "isso", "pelo", "pela", "dos", "nos", "nas", "uma", "num", "numa"]),
        new("es", ["ñ", "¿", "¡"], ["los", "las", "del", "pero", "muy", "también", "más", "sin", "entre", "hacia", "sobre", "están"]),
        new("fr", ["œ", "æ", "û", "î"], ["les", "des", "dans", "avec", "pour", "sont", "une", "pas", "plus", "aux", "cette"]),
        new("de", ["ß", "ä", "ö", "ü"], ["der", "die", "das", "und", "nicht", "ist", "ein", "eine", "mit", "von", "auf", "für", "den", "dem"]),
        new("it", [], ["gli", "della", "degli", "delle", "sono", "nel", "nella", "dalla", "questo", "questa", "anche", "perché"]),
        new("en", [], ["the", "and", "that", "with", "this", "from", "are", "for", "have", "which", "their", "been", "into"]),
    ];

    private static readonly char[] WordSeparators = [' ', '\t', '\r', '\n', '.', ',', ';', ':', '!', '?', '¿', '¡', '"', '\'', '(', ')', '[', ']', '-', '/'];

    internal static string? DetectIso(string text) =>
        DetectNonLatinScript(text) ?? DetectLatinLanguage(text);

    private static string? DetectNonLatinScript(string text)
    {
        Span<int> counts = stackalloc int[ScriptCount];
        int letters = 0;
        foreach (char c in text)
        {
            if (!char.IsLetter(c)) continue;
            letters++;
            if (TryClassify(c, out Script script)) counts[(int)script]++;
        }

        int kana = counts[(int)Script.Kana];
        int hangul = counts[(int)Script.Hangul];
        int han = counts[(int)Script.Han];
        (string Iso, int Count)[] candidates =
        [
            (ClassifyCjk(kana, hangul, han), kana + hangul + han),
            ("ru", counts[(int)Script.Cyrillic]),
            ("ar", counts[(int)Script.Arabic]),
            ("el", counts[(int)Script.Greek]),
            ("hi", counts[(int)Script.Devanagari]),
        ];

        int nonLatin = 0;
        (string Iso, int Count) best = candidates[0];
        foreach ((string Iso, int Count) candidate in candidates)
        {
            nonLatin += candidate.Count;
            if (candidate.Count > best.Count) best = candidate;
        }

        if (nonLatin == 0 || nonLatin * 100 < letters * NonLatinMajorityPercent)
        {
            return null;
        }

        return best.Iso;
    }

    // Japanese mixes kana with Han ideographs, so any kana marks the CJK run as Japanese.
    private static string ClassifyCjk(int kana, int hangul, int han)
    {
        if (kana > 0) return "ja";
        if (hangul > 0 && hangul >= han) return "ko";
        return "zh";
    }

    private static bool TryClassify(char c, out Script script)
    {
        foreach ((char first, char last, Script rangeScript) in ScriptRanges)
        {
            if (c >= first && c <= last)
            {
                script = rangeScript;
                return true;
            }
        }

        script = default;
        return false;
    }

    private static string? DetectLatinLanguage(string text)
    {
        string lower = text.ToLowerInvariant();
        HashSet<string> words = new(lower.Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

        string? bestIso = null;
        int bestScore = 0;
        int runnerUpScore = 0;
        foreach (LanguageMarkers language in LatinLanguages)
        {
            int score = Score(language, lower, words);
            if (score > bestScore)
            {
                runnerUpScore = bestScore;
                bestScore = score;
                bestIso = language.Iso;
            }
            else if (score > runnerUpScore)
            {
                runnerUpScore = score;
            }
        }

        // A tie means the markers cannot separate the candidates, so report unknown rather than guessing.
        return bestScore > runnerUpScore ? bestIso : null;
    }

    private static int Score(LanguageMarkers language, string lower, HashSet<string> words)
    {
        int score = 0;
        foreach (string diacritic in language.Diacritics)
        {
            score += DiacriticWeight * CountOccurrences(lower, diacritic);
        }

        foreach (string word in language.Words)
        {
            if (words.Contains(word)) score++;
        }

        return score;
    }

    private static int CountOccurrences(string text, string marker)
    {
        int count = 0;
        for (int i = text.IndexOf(marker, StringComparison.Ordinal); i >= 0; i = text.IndexOf(marker, i + marker.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    private enum Script
    {
        Kana,
        Hangul,
        Han,
        Cyrillic,
        Arabic,
        Greek,
        Devanagari,
    }

    private sealed record LanguageMarkers(string Iso, string[] Diacritics, string[] Words);
}
