using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Unfold.Dictionary;

/// <summary>
/// Romanizes dictionary readings through the CLDR transliterators shipped in the Windows
/// <c>icu.dll</c>. Only scripts with an unambiguous phonetic transliterator are supported;
/// Han, abjads, and unsegmented scripts are skipped because ICU output for them is a guess.
/// </summary>
public static class DictionaryRomanizer
{
    private const string IcuLibrary = "icu.dll";
    private const int TransliterateForward = 0;
    private const int BufferOverflowError = 15;
    private const string CyrillicLatinId = "Cyrillic-Latin";
    private const string GreekLatinId = "Greek-Latin";

    private static readonly Lock CacheGate = new();
    private static readonly Dictionary<string, TransliteratorHandle?> Handles = new(StringComparer.Ordinal);

    private enum Script
    {
        Neutral,
        Latin,
        Kana,
        Hangul,
        Cyrillic,
        Greek,
        Georgian,
        Armenian,
        Bopomofo,
        Devanagari,
        Bengali,
        Gurmukhi,
        Gujarati,
        Oriya,
        Tamil,
        Telugu,
        Kannada,
        Malayalam,
        Ethiopic,
        CanadianAboriginal,
        Unsupported,
    }

    private readonly record struct ScriptScan(
        Script Primary,
        bool HasLatinLetter,
        bool HasNonLatinLetter,
        bool HasHiragana,
        bool HasKatakana);

    public static string? TryGetSecondaryRomanization(
        string? expression,
        string? nativeReading,
        string? sourceLanguage,
        IReadOnlyList<string>? tags = null)
    {
        ScriptScan expressionScan = Scan(expression);
        ScriptScan readingScan = Scan(nativeReading);

        // The pack already put romanization in the reading slot; never duplicate it.
        bool readingIsLatinOnly = readingScan.HasLatinLetter && !readingScan.HasNonLatinLetter;
        if (readingIsLatinOnly && expressionScan.HasNonLatinLetter)
        {
            return null;
        }

        if (!expressionScan.HasNonLatinLetter && !readingScan.HasNonLatinLetter)
        {
            return null;
        }

        if (readingScan.HasNonLatinLetter)
        {
            return TryRomanizeReading(nativeReading, sourceLanguage, tags);
        }

        if (string.IsNullOrWhiteSpace(nativeReading) && expressionScan.HasNonLatinLetter)
        {
            return TryRomanizeReading(expression, sourceLanguage, tags);
        }

        return null;
    }

    // Kanji On and Kun readings pass allowStandaloneParticles because は or へ there is a kun reading, not a particle.
    public static string? TryRomanizeReading(
        string? reading,
        string? sourceLanguage,
        IReadOnlyList<string>? tags = null,
        bool allowStandaloneParticles = false)
    {
        if (string.IsNullOrWhiteSpace(reading))
        {
            return null;
        }

        string input = reading.Trim();
        ScriptScan scan = Scan(input);
        if (IsPureHiragana(scan)
            && ((!allowStandaloneParticles && IsStandaloneParticle(input)) || HasParticleTag(tags)))
        {
            return null;
        }

        TransliteratorHandle? handle = OpenTransliterator(scan.Primary, NormalizeLanguage(sourceLanguage));
        if (handle is null)
        {
            return null;
        }

        string? output = Transliterate(handle, input)?.Trim();
        if (string.IsNullOrEmpty(output)
            || string.Equals(output, input, StringComparison.OrdinalIgnoreCase)
            || Scan(output).HasNonLatinLetter)
        {
            return null;
        }

        return output;
    }

    private static bool IsPureHiragana(ScriptScan scan) =>
        scan.Primary == Script.Kana && scan.HasHiragana && !scan.HasKatakana && !scan.HasLatinLetter;

    // は, へ and を read differently as particles; ICU would give the lexical reading.
    private static bool IsStandaloneParticle(string input) => input is "は" or "へ" or "を";

    private static bool HasParticleTag(IReadOnlyList<string>? tags)
    {
        if (tags is null)
        {
            return false;
        }

        foreach (string tag in tags)
        {
            string trimmed = tag.Trim();
            if (string.Equals(trimmed, "prt", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "particle", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return string.Empty;
        }

        string trimmed = language.Trim();
        int separator = trimmed.IndexOfAny(['-', '_']);
        return (separator < 0 ? trimmed : trimmed[..separator]).ToLowerInvariant();
    }

    private static TransliteratorHandle? OpenTransliterator(Script script, string language)
    {
        string? id = TransliteratorId(script, language);
        if (id is null)
        {
            return null;
        }

        if (GetHandle(id) is TransliteratorHandle handle)
        {
            return handle;
        }

        // Some Windows ICU builds lack a language-specific BGN transform; the generic script transform still romanizes.
        string? generic = GenericTransliteratorId(script);
        return generic is not null && generic != id ? GetHandle(generic) : null;
    }

    private static string? GenericTransliteratorId(Script script) => script switch
    {
        Script.Cyrillic => CyrillicLatinId,
        Script.Greek => GreekLatinId,
        _ => null,
    };

    private static string? TransliteratorId(Script script, string language) => script switch
    {
        Script.Kana => "Hiragana-Latin; Katakana-Latin",
        // Korean-Latin/BGN is a no-op in the Windows ICU build.
        Script.Hangul => "Hangul-Latin",
        Script.Cyrillic => CyrillicTransliteratorId(language),
        Script.Greek => language == "el" ? "Greek-Latin/BGN" : GreekLatinId,
        Script.Georgian => "Georgian-Latin",
        Script.Armenian => "Armenian-Latin",
        Script.Bopomofo => "Bopomofo-Latin; NumericPinyin-Latin",
        Script.Devanagari => "Devanagari-Latin",
        Script.Bengali => "Bengali-Latin",
        Script.Gurmukhi => "Gurmukhi-Latin",
        Script.Gujarati => "Gujarati-Latin",
        Script.Oriya => "Oriya-Latin",
        Script.Tamil => "Tamil-Latin",
        Script.Telugu => "Telugu-Latin",
        Script.Kannada => "Kannada-Latin",
        Script.Malayalam => "Malayalam-Latin",
        Script.Ethiopic => "Ethiopic-Latin",
        Script.CanadianAboriginal => "CanadianAboriginal-Latin",
        _ => null,
    };

    private static string CyrillicTransliteratorId(string language) => language switch
    {
        "ru" => "Russian-Latin/BGN",
        "uk" => "Ukrainian-Latin/BGN",
        "bg" => "Bulgarian-Latin/BGN",
        "be" => "Belarusian-Latin/BGN",
        "sr" => "Serbian-Latin/BGN",
        "mk" => "Macedonian-Latin/BGN",
        "kk" => "Kazakh-Latin/BGN",
        "ky" => "Kirghiz-Latin/BGN",
        "mn" => "Mongolian-Latin/BGN",
        "uz" => "Uzbek-Latin/BGN",
        "az" => "Azerbaijani-Latin/BGN",
        "tk" => "Turkmen-Latin/BGN",
        _ => CyrillicLatinId,
    };

    private static ScriptScan Scan(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return default;
        }

        Script primary = Script.Neutral;
        bool hasLatinLetter = false;
        bool hasNonLatinLetter = false;
        bool hasHiragana = false;
        bool hasKatakana = false;

        foreach (Rune rune in text.EnumerateRunes())
        {
            UnicodeCategory category = Rune.GetUnicodeCategory(rune);
            bool isLetter = Rune.IsLetter(rune);
            bool isMark = category is UnicodeCategory.NonSpacingMark
                or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.EnclosingMark;

            if (!isLetter && !isMark)
            {
                if (!IsAllowedNeutral(category))
                {
                    primary = Script.Unsupported;
                }

                continue;
            }

            Script script = BlockScript(rune.Value);
            if (isLetter)
            {
                hasLatinLetter |= script == Script.Latin;
                hasNonLatinLetter |= script != Script.Latin;
                if (script == Script.Kana)
                {
                    bool hiragana = rune.Value is >= 0x3040 and <= 0x309F;
                    hasHiragana |= hiragana;
                    hasKatakana |= !hiragana;
                }
            }

            // Latin letters and inherited marks pass through ICU untouched.
            if (script == Script.Latin || primary == Script.Unsupported)
            {
                continue;
            }

            primary = primary == Script.Neutral || primary == script ? script : Script.Unsupported;
        }

        return new ScriptScan(primary, hasLatinLetter, hasNonLatinLetter, hasHiragana, hasKatakana);
    }

    private static bool IsAllowedNeutral(UnicodeCategory category) => category is
        UnicodeCategory.SpaceSeparator
        or UnicodeCategory.LineSeparator
        or UnicodeCategory.ParagraphSeparator
        or UnicodeCategory.ConnectorPunctuation
        or UnicodeCategory.DashPunctuation
        or UnicodeCategory.OpenPunctuation
        or UnicodeCategory.ClosePunctuation
        or UnicodeCategory.InitialQuotePunctuation
        or UnicodeCategory.FinalQuotePunctuation
        or UnicodeCategory.OtherPunctuation
        or UnicodeCategory.DecimalDigitNumber
        or UnicodeCategory.LetterNumber
        or UnicodeCategory.OtherNumber
        or UnicodeCategory.MathSymbol
        or UnicodeCategory.ModifierSymbol
        or UnicodeCategory.Format;

    // Unicode block ranges per script. Anything unlisted (Han, Arabic, Syriac, Hebrew, Thaana,
    // Thai, Lao, Khmer, Myanmar, Tibetan, ...) is unsupported on purpose. Inherited combining
    // mark blocks map to Latin so they stay neutral.
    private static Script BlockScript(int codePoint) => codePoint switch
    {
        <= 0x036F => Script.Latin,
        >= 0x0370 and <= 0x03FF => Script.Greek,
        >= 0x0400 and <= 0x052F => Script.Cyrillic,
        >= 0x0530 and <= 0x058F => Script.Armenian,
        >= 0x0900 and <= 0x097F => Script.Devanagari,
        >= 0x0980 and <= 0x09FF => Script.Bengali,
        >= 0x0A00 and <= 0x0A7F => Script.Gurmukhi,
        >= 0x0A80 and <= 0x0AFF => Script.Gujarati,
        >= 0x0B00 and <= 0x0B7F => Script.Oriya,
        >= 0x0B80 and <= 0x0BFF => Script.Tamil,
        >= 0x0C00 and <= 0x0C7F => Script.Telugu,
        >= 0x0C80 and <= 0x0CFF => Script.Kannada,
        >= 0x0D00 and <= 0x0D7F => Script.Malayalam,
        >= 0x10A0 and <= 0x10FF => Script.Georgian,
        >= 0x1100 and <= 0x11FF => Script.Hangul,
        >= 0x1200 and <= 0x139F => Script.Ethiopic,
        >= 0x1400 and <= 0x167F => Script.CanadianAboriginal,
        >= 0x18B0 and <= 0x18FF => Script.CanadianAboriginal,
        >= 0x1AB0 and <= 0x1AFF => Script.Latin,
        >= 0x1C80 and <= 0x1C8F => Script.Cyrillic,
        >= 0x1C90 and <= 0x1CBF => Script.Georgian,
        >= 0x1D00 and <= 0x1EFF => Script.Latin,
        >= 0x1F00 and <= 0x1FFF => Script.Greek,
        >= 0x2070 and <= 0x209F => Script.Latin,
        >= 0x20D0 and <= 0x20FF => Script.Latin,
        >= 0x2C60 and <= 0x2C7F => Script.Latin,
        >= 0x2D00 and <= 0x2D2F => Script.Georgian,
        >= 0x2D80 and <= 0x2DDF => Script.Ethiopic,
        >= 0x2DE0 and <= 0x2DFF => Script.Cyrillic,
        >= 0x3040 and <= 0x30FF => Script.Kana,
        >= 0x3100 and <= 0x312F => Script.Bopomofo,
        >= 0x3130 and <= 0x318F => Script.Hangul,
        >= 0x31A0 and <= 0x31BF => Script.Bopomofo,
        >= 0x31F0 and <= 0x31FF => Script.Kana,
        >= 0xA640 and <= 0xA69F => Script.Cyrillic,
        >= 0xA720 and <= 0xA7FF => Script.Latin,
        >= 0xA8E0 and <= 0xA8FF => Script.Devanagari,
        >= 0xA960 and <= 0xA97F => Script.Hangul,
        >= 0xAB00 and <= 0xAB2F => Script.Ethiopic,
        >= 0xAB30 and <= 0xAB6F => Script.Latin,
        >= 0xAC00 and <= 0xD7FF => Script.Hangul,
        >= 0xFB00 and <= 0xFB06 => Script.Latin,
        >= 0xFB13 and <= 0xFB17 => Script.Armenian,
        >= 0xFE20 and <= 0xFE2F => Script.Latin,
        >= 0xFF21 and <= 0xFF3A => Script.Latin,
        >= 0xFF41 and <= 0xFF5A => Script.Latin,
        >= 0xFF66 and <= 0xFF9F => Script.Kana,
        >= 0xFFA0 and <= 0xFFDC => Script.Hangul,
        _ => Script.Unsupported,
    };

    private static string? Transliterate(TransliteratorHandle handle, string text)
    {
        // A UTransliterator is not reentrant, so each cached handle is used by one thread at a time.
        lock (handle.Gate)
        {
            int capacity = text.Length * 4 + 16;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                char[] buffer = new char[capacity];
                text.CopyTo(0, buffer, 0, text.Length);
                int length = text.Length;
                int limit = text.Length;
                int status = 0;
                try
                {
                    utrans_transUChars(handle, buffer, ref length, capacity, 0, ref limit, ref status);
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
                {
                    return null;
                }

                if (status == BufferOverflowError && length >= capacity)
                {
                    capacity = length + 1;
                    continue;
                }

                return status > 0 ? null : new string(buffer, 0, length);
            }

            return null;
        }
    }

    private static TransliteratorHandle? GetHandle(string id)
    {
        lock (CacheGate)
        {
            if (Handles.TryGetValue(id, out TransliteratorHandle? cached))
            {
                return cached;
            }

            TransliteratorHandle? opened = Open(id);
            Handles[id] = opened;
            return opened;
        }
    }

    private static TransliteratorHandle? Open(string id)
    {
        int status = 0;
        TransliteratorHandle handle;
        try
        {
            handle = utrans_openU(id, id.Length, TransliterateForward, IntPtr.Zero, 0, IntPtr.Zero, ref status);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }

        if (status > 0 || handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        return handle;
    }

    [DllImport(IcuLibrary, CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern TransliteratorHandle utrans_openU(
        string id,
        int idLength,
        int direction,
        IntPtr rules,
        int rulesLength,
        IntPtr parseError,
        ref int status);

    [DllImport(IcuLibrary, CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void utrans_transUChars(
        TransliteratorHandle transliterator,
        [In, Out] char[] text,
        ref int textLength,
        int textCapacity,
        int start,
        ref int limit,
        ref int status);

    [DllImport(IcuLibrary, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void utrans_close(IntPtr transliterator);

    private sealed class TransliteratorHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public TransliteratorHandle()
            : base(ownsHandle: true)
        {
        }

        public Lock Gate { get; } = new();

        protected override bool ReleaseHandle()
        {
            utrans_close(handle);
            return true;
        }
    }
}
