using System;
using System.Globalization;
using System.Text;

namespace Unfold.Models;

// Splits hover text into single-script tokens so a word never absorbs a neighbour from another script (愛love, Приветworld).
public static class ScriptTokenHelper
{
    // Scripts without their own member share OtherLetter, so only two unlisted scripts written back to back can merge.
    public enum TokenScript
    {
        None,
        Digit,
        CombiningMark,
        Latin,
        Greek,
        Cyrillic,
        Armenian,
        Hebrew,
        Arabic,
        Syriac,
        Thaana,
        Devanagari,
        Bengali,
        Gurmukhi,
        Gujarati,
        Oriya,
        Tamil,
        Telugu,
        Kannada,
        Malayalam,
        Sinhala,
        Thai,
        Lao,
        Tibetan,
        Myanmar,
        Georgian,
        Hangul,
        Ethiopic,
        Cherokee,
        CanadianSyllabics,
        Mongolian,
        Khmer,
        CjkJapanese,
        Bopomofo,
        Yi,
        OtherLetter,
    }

    public static TokenScript GetScript(Rune rune)
    {
        if (IsCombiningMark(rune)) return TokenScript.CombiningMark;
        if (Rune.IsDigit(rune)) return TokenScript.Digit;
        if (IsJapaneseWordMark(rune)) return TokenScript.CjkJapanese;
        return Rune.IsLetter(rune) ? LetterScript(rune.Value) : TokenScript.None;
    }

    public static TokenScript GetScriptAt(string text, int offset) =>
        TryResolveBaseRune(text, offset, out _, out Rune rune) ? GetScript(rune) : TokenScript.None;

    public static bool IsCombiningMark(Rune rune) => Rune.GetUnicodeCategory(rune)
        is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    public static bool IsWordAnchorRune(Rune rune) => Rune.IsLetterOrDigit(rune) || IsJapaneseWordMark(rune);

    public static bool CanBelongToSameToken(TokenScript anchorScript, TokenScript candidateScript)
    {
        if (anchorScript == TokenScript.None || candidateScript == TokenScript.None) return false;
        if (anchorScript == candidateScript) return true;
        if (candidateScript == TokenScript.CombiningMark) return IsLetterScript(anchorScript);

        // Latin codes keep their digits (UTF8, MP3, C99); every other script splits from digits (東京2025).
        return (anchorScript, candidateScript) is (TokenScript.Latin, TokenScript.Digit) or (TokenScript.Digit, TokenScript.Latin);
    }

    // Decomposed text (e + U+0301) stores marks after their base, so an offset on a mark resolves to the rune it decorates.
    public static bool TryResolveBaseRune(string text, int offset, out int runeStart, out Rune rune)
    {
        runeStart = offset > 0 && offset < text.Length && char.IsLowSurrogate(text[offset]) && char.IsHighSurrogate(text[offset - 1])
            ? offset - 1
            : offset;
        if ((uint)runeStart >= (uint)text.Length || !Rune.TryGetRuneAt(text, runeStart, out rune))
        {
            rune = default;
            return false;
        }

        while (IsCombiningMark(rune) && TryGetRuneBefore(text, runeStart, out int baseStart, out Rune baseRune))
        {
            runeStart = baseStart;
            rune = baseRune;
        }

        return true;
    }

    // Hover hit testing can land one rune off onto a space or punctuation, so a cursor rune that is not part of a word
    // falls back to the previous rune, then the next one. Out values are meaningless when this returns false.
    public static bool TryFindWordAnchor(string text, int cursorOffset, out int anchorStart, out Rune anchorRune)
    {
        if (text.Length == 0)
        {
            anchorStart = -1;
            anchorRune = default;
            return false;
        }

        int offset = Math.Clamp(cursorOffset, 0, text.Length - 1);
        if (!TryResolveBaseRune(text, offset, out anchorStart, out anchorRune)) return false;
        if (IsWordAnchorRune(anchorRune)) return true;

        int nextStart = anchorStart + anchorRune.Utf16SequenceLength;
        if (TryResolveBaseRune(text, anchorStart - 1, out anchorStart, out anchorRune) && IsWordAnchorRune(anchorRune)) return true;
        return TryResolveBaseRune(text, nextStart, out anchorStart, out anchorRune) && IsWordAnchorRune(anchorRune);
    }

    // Steps over the whole rune (with any marks) ending at start when it can share a token with anchorScript.
    public static bool TryExtendBackward(string text, int start, TokenScript anchorScript, out int previousStart) =>
        TryResolveBaseRune(text, start - 1, out previousStart, out Rune rune) && CanBelongToSameToken(anchorScript, GetScript(rune));

    public static bool TryExtendForward(string text, int end, TokenScript anchorScript, out int nextEnd)
    {
        nextEnd = end;
        if ((uint)end >= (uint)text.Length || !Rune.TryGetRuneAt(text, end, out Rune rune)) return false;
        if (!CanBelongToSameToken(anchorScript, GetScript(rune))) return false;

        nextEnd = end + rune.Utf16SequenceLength;
        return true;
    }

    public static (int Start, int Length)? ExtractScriptTokenRange(
        string text, int cursorOffset, bool allowInternalHyphenApostrophe, bool allowIdentifierSymbols)
    {
        if (!TryFindWordAnchor(text, cursorOffset, out int start, out Rune anchorRune)) return null;

        TokenScript script = GetScript(anchorRune);
        int end = start + anchorRune.Utf16SequenceLength;

        // A joiner counts only with a same-token rune on its far side, so don't, well-known, and ZWNJ/ZWJ words stay whole,
        // 愛-love splits, and leading or trailing joiners never attach to the token.
        bool IsJoiner(char c) =>
            c is '\u200C' or '\u200D'
            || (allowInternalHyphenApostrophe && c is '\'' or '’' or '-')
            || (allowIdentifierSymbols && c is '_' or '.' or '#' or '+');

        while (TryExtendBackward(text, start, script, out int previous)
            || (start > 0 && IsJoiner(text[start - 1]) && TryExtendBackward(text, start - 1, script, out previous)))
        {
            start = previous;
        }

        while (TryExtendForward(text, end, script, out int next)
            || (end < text.Length && IsJoiner(text[end]) && TryExtendForward(text, end + 1, script, out next)))
        {
            end = next;
        }

        return (start, end - start);
    }

    private static bool TryGetRuneBefore(string text, int index, out int runeStart, out Rune rune)
    {
        if (index <= 0)
        {
            runeStart = -1;
            rune = default;
            return false;
        }

        runeStart = index >= 2 && char.IsLowSurrogate(text[index - 1]) && char.IsHighSurrogate(text[index - 2]) ? index - 2 : index - 1;
        return Rune.TryGetRuneAt(text, runeStart, out rune);
    }

    private static bool IsLetterScript(TokenScript script) =>
        script is not (TokenScript.None or TokenScript.Digit or TokenScript.CombiningMark);

    // 々〆〇 and the kana iteration and prolonged sound marks are written inside Japanese words, but 〇 is not a letter
    // and the rest are modifier letters, so they are named here rather than left to Rune.IsLetter and block lookup.
    private static bool IsJapaneseWordMark(Rune rune) => rune.Value is
        (>= 0x3005 and <= 0x3007)    // 々〆〇
        or (>= 0x309D and <= 0x309E) // ゝゞ
        or (>= 0x30FC and <= 0x30FE); // ーヽヾ

    // Only letters reach this, so each arm can claim its whole Unicode block, including the non-letter code points.
    private static TokenScript LetterScript(int value) => value switch
    {
        <= 0x02FF or (>= 0x1D00 and <= 0x1DBF) or (>= 0x1E00 and <= 0x1EFF) or (>= 0x2070 and <= 0x209F)
            or (>= 0x2C60 and <= 0x2C7F) or (>= 0xA720 and <= 0xA7FF) or (>= 0xAB30 and <= 0xAB6F)
            or (>= 0xFB00 and <= 0xFB06) or (>= 0xFF21 and <= 0xFF3A) or (>= 0xFF41 and <= 0xFF5A) // fullwidth Latin
            or (>= 0x10780 and <= 0x107BF) or (>= 0x1DF00 and <= 0x1DFFF) => TokenScript.Latin,
        (>= 0x0370 and <= 0x03FF) or (>= 0x1F00 and <= 0x1FFF) => TokenScript.Greek,
        (>= 0x0400 and <= 0x052F) or (>= 0x1C80 and <= 0x1C8F) or (>= 0xA640 and <= 0xA69F) => TokenScript.Cyrillic,
        (>= 0x0530 and <= 0x058F) or (>= 0xFB13 and <= 0xFB17) => TokenScript.Armenian,
        (>= 0x0590 and <= 0x05FF) or (>= 0xFB1D and <= 0xFB4F) => TokenScript.Hebrew,
        (>= 0x0600 and <= 0x06FF) or (>= 0x0750 and <= 0x077F) or (>= 0x0870 and <= 0x08FF)
            or (>= 0xFB50 and <= 0xFDFF) or (>= 0xFE70 and <= 0xFEFF) or (>= 0x1EE00 and <= 0x1EEFF) => TokenScript.Arabic,
        (>= 0x0700 and <= 0x074F) or (>= 0x0860 and <= 0x086F) => TokenScript.Syriac,
        >= 0x0780 and <= 0x07BF => TokenScript.Thaana,
        (>= 0x0900 and <= 0x097F) or (>= 0xA8E0 and <= 0xA8FF) => TokenScript.Devanagari,
        >= 0x0980 and <= 0x09FF => TokenScript.Bengali,
        >= 0x0A00 and <= 0x0A7F => TokenScript.Gurmukhi,
        >= 0x0A80 and <= 0x0AFF => TokenScript.Gujarati,
        >= 0x0B00 and <= 0x0B7F => TokenScript.Oriya,
        >= 0x0B80 and <= 0x0BFF => TokenScript.Tamil,
        >= 0x0C00 and <= 0x0C7F => TokenScript.Telugu,
        >= 0x0C80 and <= 0x0CFF => TokenScript.Kannada,
        >= 0x0D00 and <= 0x0D7F => TokenScript.Malayalam,
        >= 0x0D80 and <= 0x0DFF => TokenScript.Sinhala,
        >= 0x0E00 and <= 0x0E7F => TokenScript.Thai,
        >= 0x0E80 and <= 0x0EFF => TokenScript.Lao,
        >= 0x0F00 and <= 0x0FFF => TokenScript.Tibetan,
        (>= 0x1000 and <= 0x109F) or (>= 0xA9E0 and <= 0xA9FF) or (>= 0xAA60 and <= 0xAA7F) => TokenScript.Myanmar,
        (>= 0x10A0 and <= 0x10FF) or (>= 0x1C90 and <= 0x1CBF) or (>= 0x2D00 and <= 0x2D2F) => TokenScript.Georgian,
        (>= 0x1100 and <= 0x11FF) or (>= 0x3130 and <= 0x318F) or (>= 0xA960 and <= 0xA97F)
            or (>= 0xAC00 and <= 0xD7FF) or (>= 0xFFA0 and <= 0xFFDC) => TokenScript.Hangul,
        (>= 0x1200 and <= 0x139F) or (>= 0x2D80 and <= 0x2DDF) or (>= 0xAB00 and <= 0xAB2F)
            or (>= 0x1E7E0 and <= 0x1E7FF) => TokenScript.Ethiopic,
        (>= 0x13A0 and <= 0x13FF) or (>= 0xAB70 and <= 0xABBF) => TokenScript.Cherokee,
        (>= 0x1400 and <= 0x167F) or (>= 0x18B0 and <= 0x18FF) => TokenScript.CanadianSyllabics,
        >= 0x1800 and <= 0x18AF => TokenScript.Mongolian,
        (>= 0x1780 and <= 0x17FF) or (>= 0x19E0 and <= 0x19FF) => TokenScript.Khmer,
        (>= 0x3031 and <= 0x3035) or (>= 0x303B and <= 0x303C) // vertical kana repeat marks, 〻〼
            or (>= 0x3040 and <= 0x30FF) or (>= 0x31F0 and <= 0x31FF) or (>= 0x3400 and <= 0x4DBF)
            or (>= 0x4E00 and <= 0x9FFF) or (>= 0xF900 and <= 0xFAFF) or (>= 0xFF66 and <= 0xFF9F) // halfwidth katakana
            or (>= 0x1B000 and <= 0x1B16F) or (>= 0x20000 and <= 0x323AF) => TokenScript.CjkJapanese,
        (>= 0x3100 and <= 0x312F) or (>= 0x31A0 and <= 0x31BF) => TokenScript.Bopomofo,
        >= 0xA000 and <= 0xA4CF => TokenScript.Yi,
        _ => TokenScript.OtherLetter,
    };
}
