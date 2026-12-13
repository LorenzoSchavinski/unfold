using System;
using System.Collections.Generic;
using System.Text;
using Unfold.Models;

namespace Unfold.Dictionary;

public static class WordScanHelpers
{
    private const int MinEnglishStemLength = 2;
    private const string HardBoundaries = "。、！？「」『』（）()[]{}・…，．：；【】〈〉《》“”,.!?:;";

    private static readonly string[] NoReasons = Array.Empty<string>();
    private static readonly string[] PossessiveReasons = { "possessive" };
    private static readonly string[] PluralReasons = { "plural or 3rd person" };
    private static readonly string[] PastReasons = { "past" };
    private static readonly string[] ProgressiveReasons = { "progressive" };
    private static readonly string[] ComparativeReasons = { "comparative" };
    private static readonly string[] SuperlativeReasons = { "superlative" };
    private static readonly string[] AdverbReasons = { "adverb" };

    public static bool IsEnglishSource(string sourceLanguage) =>
        sourceLanguage.Length == 0 || sourceLanguage.StartsWith("en", StringComparison.OrdinalIgnoreCase);

    // The first candidate is always the exact normalized word, so callers can probe it alone for non-English packs.
    public static List<DeinflectCandidate> EnglishCandidates(string word)
    {
        string normalized = DictionaryTextNormalizer.NormalizeKey(word);
        var candidates = new List<DeinflectCandidate> { new(normalized, 0, NoReasons) };
        var lemmas = new HashSet<string>(StringComparer.Ordinal) { normalized };

        void Add(string stem, string[] reasons)
        {
            if (stem.Length >= MinEnglishStemLength && lemmas.Add(stem))
            {
                candidates.Add(new DeinflectCandidate(stem, 0, reasons));
            }
        }

        void AddStems(string stem, string[] reasons)
        {
            Add(stem, reasons);
            Add(stem + "e", reasons);
            if (stem.Length >= 3 && stem[^1] == stem[^2] && IsConsonant(stem[^1]))
            {
                Add(stem[..^1], reasons);
            }
        }

        string baseWord = normalized;
        if (TryStripSuffix(normalized, "'s", out string stem) || TryStripSuffix(normalized, "’s", out stem))
        {
            Add(stem, PossessiveReasons);
            baseWord = stem;
        }

        if (TryStripSuffix(baseWord, "ies", out stem))
        {
            Add(stem + "y", PluralReasons);
        }

        if (TryStripSuffix(baseWord, "es", out stem))
        {
            Add(stem, PluralReasons);
        }

        if (TryStripSuffix(baseWord, "s", out stem))
        {
            Add(stem, PluralReasons);
        }

        if (TryStripSuffix(baseWord, "ied", out stem))
        {
            Add(stem + "y", PastReasons);
        }

        if (TryStripSuffix(baseWord, "ed", out stem))
        {
            AddStems(stem, PastReasons);
        }

        if (TryStripSuffix(baseWord, "ing", out stem))
        {
            AddStems(stem, ProgressiveReasons);
        }

        if (TryStripSuffix(baseWord, "ier", out stem))
        {
            Add(stem + "y", ComparativeReasons);
        }

        if (TryStripSuffix(baseWord, "er", out stem))
        {
            AddStems(stem, ComparativeReasons);
        }

        if (TryStripSuffix(baseWord, "iest", out stem))
        {
            Add(stem + "y", SuperlativeReasons);
        }

        if (TryStripSuffix(baseWord, "est", out stem))
        {
            AddStems(stem, SuperlativeReasons);
        }

        if (TryStripSuffix(baseWord, "ily", out stem))
        {
            Add(stem + "y", AdverbReasons);
        }

        if (TryStripSuffix(baseWord, "ly", out stem))
        {
            Add(stem, AdverbReasons);
        }

        return candidates;
    }

    // Shares ExtractWord's anchor, so a cursor on another script's word (the l of 愛love) never snatches the adjacent kanji.
    public static CursorTextSpan? AnchorAtJapanese(CursorTextSpan span) =>
        ScriptTokenHelper.TryFindWordAnchor(span.LineText, span.CursorOffset, out int anchorStart, out Rune anchorRune)
        && IsJapanese(anchorRune)
            ? span with { CursorOffset = anchorStart }
            : null;

    // Leading punctuation, whitespace, and digits (3月, 100円) are skipped; a term that opens with another script's letter is not Japanese.
    public static CursorTextSpan? SpanAtFirstJapanese(string term)
    {
        int i = 0;
        while (i < term.Length)
        {
            if (!Rune.TryGetRuneAt(term, i, out Rune rune))
            {
                i++;
                continue;
            }

            if (ScriptTokenHelper.IsWordAnchorRune(rune)
                && ScriptTokenHelper.GetScript(rune) != ScriptTokenHelper.TokenScript.Digit)
            {
                return IsJapanese(rune) ? new CursorTextSpan(term, i) : null;
            }

            i += rune.Utf16SequenceLength;
        }

        return null;
    }

    public static string? ExtractWord(CursorTextSpan span) =>
        ScriptTokenHelper.ExtractScriptTokenRange(
            span.LineText, span.CursorOffset, allowInternalHyphenApostrophe: true, allowIdentifierSymbols: false) is { } token
            ? span.LineText.Substring(token.Start, token.Length)
            : null;

    // Japanese spans stop at another script's letters, so 愛love probes 愛 alone instead of 愛l through 愛love.
    public static bool IsNonJapaneseLetterAt(string text, int index) =>
        ScriptTokenHelper.TryResolveBaseRune(text, index, out _, out Rune rune)
        && Rune.IsLetter(rune)
        && !IsJapanese(rune);

    public static bool IsBoundary(char c) => char.IsWhiteSpace(c) || HardBoundaries.Contains(c);

    public static bool IsInsideSurrogatePair(string text, int index) =>
        index > 0 && index < text.Length && char.IsLowSurrogate(text[index]) && char.IsHighSurrogate(text[index - 1]);

    // U+30FB (katakana middle dot) sits inside the katakana block but separates words, so it is excluded.
    public static bool IsKana(Rune rune) => rune.Value is
        (>= 0x3040 and <= 0x309F)    // Hiragana
        or (>= 0x30A0 and <= 0x30FA) // Katakana before the middle dot
        or (>= 0x30FC and <= 0x30FF) // Katakana after the middle dot
        or (>= 0x31F0 and <= 0x31FF) // Katakana phonetic extensions
        or (>= 0xFF66 and <= 0xFF9F); // Halfwidth katakana

    public static bool IsCjkIdeograph(Rune rune) => rune.Value is
        (>= 0x3400 and <= 0x4DBF)      // Extension A
        or (>= 0x4E00 and <= 0x9FFF)   // Unified ideographs
        or (>= 0xF900 and <= 0xFAFF)   // Compatibility ideographs
        or (>= 0x20000 and <= 0x2FA1F) // Extensions B to F and compatibility supplement
        or (>= 0x30000 and <= 0x323AF); // Extensions G and H

    private static bool TryStripSuffix(string word, string suffix, out string stem)
    {
        if (word.Length > suffix.Length && word.EndsWith(suffix, StringComparison.Ordinal))
        {
            stem = word[..^suffix.Length];
            return true;
        }

        stem = string.Empty;
        return false;
    }

    private static bool IsConsonant(char c) => c is >= 'a' and <= 'z' && c is not ('a' or 'e' or 'i' or 'o' or 'u');

    // 々〆〇 classify as Japanese here but stay out of IsCjkIdeograph, because KANJIDIC has no entries for them.
    private static bool IsJapanese(Rune rune) =>
        ScriptTokenHelper.GetScript(rune) == ScriptTokenHelper.TokenScript.CjkJapanese;
}
