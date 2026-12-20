using System;
using System.Collections.Generic;
using System.Text;

namespace Unfold.Dictionary;

[Flags]
public enum DictionaryPosMask : uint
{
    None = 0,
    IchidanVerb = 1 << 0,
    GodanVerb = 1 << 1,
    IAdjective = 1 << 2,
    KuruVerb = 1 << 3,
    SuruVerb = 1 << 4,
    VerbalNoun = 1 << 5,
    NaAdjective = 1 << 6,
    Noun = 1 << 7,
    Adverb = 1 << 8,
    Expression = 1 << 9,
    Other = 1 << 10,
}

public enum DictionaryPackKind
{
    Terms,
    Kanji,
    Mixed,
}

public sealed record DictionaryTagInfo(
    string Name,
    string Category,
    int Order,
    string Description,
    int Score);

[Flags]
public enum DictionaryEntryFlags : byte
{
    None = 0,
    MixedCase = 1 << 0,
    AllCaps = 1 << 1,
    Capitalized = 1 << 2,
    ProperName = 1 << 3,
    Abbreviation = 1 << 4,
    Specialized = 1 << 5,
    Common = 1 << 6,
    NonLemma = 1 << 7
}

public sealed record DictionaryPackManifest(
    string Id,
    string Title,
    string Revision,
    string SourceLanguage,
    string TargetLanguage,
    string Attribution,
    DictionaryPackKind Kind,
    bool Enabled = true,
    bool IsStarterPack = false,
    int TermCount = 0,
    int KanjiCount = 0,
    int KeyCount = 0,
    long InstalledBytes = 0,
    DateTimeOffset InstalledAtUtc = default,
    int ContentVersion = 0,
    int IndexVersion = 0,
    string SourceKind = "",
    string? SourceUrl = null,
    string? SourceSha256 = null,
    string? SourceFilePath = null,
    int DisplayOrder = int.MaxValue,
    string? Author = null,
    string? SourceHomeUrl = null
)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? InstallWarning { get; init; }
}

public sealed record DictionaryStarterPack(
    string Id,
    string Title,
    string Description,
    string SourceLanguage,
    string TargetLanguage,
    DictionaryPackKind Kind,
    string DownloadUrl,
    string Sha256,
    string DisplaySize,
    string LicenseNotice,
    string? FooterLabel = null
);

public sealed record DictionaryDownloadProgress(
    string PackId,
    string Stage,
    long BytesDownloaded,
    long TotalBytes,
    double Fraction,
    bool IsIndeterminate
);

public readonly record struct DictionaryKeyPosting(
    long EntryOffset,
    uint PosMask,
    int Score,
    int Sequence = 0,
    DictionaryEntryFlags Flags = DictionaryEntryFlags.None);

public sealed record DictionaryTermEntry(
    string Expression,
    string Reading,
    string[] Glosses,
    string[] Tags,
    uint PosMask,
    int Score,
    string[]? RedirectTargets = null,
    string[]? RedirectReasons = null,
    IReadOnlyList<string>? DefinitionTags = null,
    IReadOnlyList<string>? TermTags = null,
    int Sequence = 0,
    DictionaryEntryFlags Flags = DictionaryEntryFlags.None
)
{
    public bool IsRedirect => RedirectTargets is { Length: > 0 };
}

public sealed record DictionaryKanjiEntry(
    string Character,
    string[] Onyomi,
    string[] Kunyomi,
    string[] Meanings,
    string[] Tags,
    int? Strokes,
    int? Grade,
    int? Frequency
);

public static class DictionaryTextNormalizer
{
    private const char KatakanaFirst = 'ァ';
    private const char KatakanaLast = 'ヶ';
    private const int KatakanaToHiraganaOffset = 0x30A1 - 0x3041;

    private static readonly char[] TokenSeparators = { ' ' };

    public static string NormalizeKey(string text) =>
        RemoveUnpairedSurrogates(text.Trim()).Normalize(NormalizationForm.FormKC).ToLowerInvariant();

    // UIA spans can cut a surrogate pair in half, and string.Normalize throws on unpaired surrogates.
    private static string RemoveUnpairedSurrogates(string text)
    {
        if (!text.AsSpan().ContainsAnyInRange('\uD800', '\uDFFF'))
        {
            return text;
        }

        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (!char.IsSurrogate(c))
            {
                builder.Append(c);
                continue;
            }

            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                builder.Append(c).Append(text[i + 1]);
                i++;
            }
        }

        return builder.ToString();
    }

    public static string KatakanaToHiragana(string text) =>
        string.Create(text.Length, text, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var c = source[i];
                span[i] = c is >= KatakanaFirst and <= KatakanaLast
                    ? (char)(c - KatakanaToHiraganaOffset)
                    : c;
            }
        });

    public static uint ParsePosMask(string? rules, string? definitionTags)
    {
        var mask = ParseTokens(rules) | ParseTokens(definitionTags);

        // Yomitan marks suru nouns with both a noun tag and a vs rule/tag.
        if (mask.HasFlag(DictionaryPosMask.Noun) && mask.HasFlag(DictionaryPosMask.SuruVerb))
        {
            mask |= DictionaryPosMask.VerbalNoun;
        }

        return (uint)mask;
    }

    private static DictionaryPosMask ParseTokens(string? tokens)
    {
        if (string.IsNullOrWhiteSpace(tokens))
        {
            return DictionaryPosMask.None;
        }

        var mask = DictionaryPosMask.None;
        foreach (var token in tokens.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            mask |= ParseToken(token);
        }

        return mask;
    }

    private static DictionaryPosMask ParseToken(string token)
    {
        switch (token)
        {
            case "v1":
            case "v1-s":
                return DictionaryPosMask.IchidanVerb;
            case "adj-i":
            case "adj-ix":
                return DictionaryPosMask.IAdjective;
            case "vk":
                return DictionaryPosMask.KuruVerb;
            case "vs":
                return DictionaryPosMask.SuruVerb;
            case "n":
                return DictionaryPosMask.Noun;
            case "adj-na":
                return DictionaryPosMask.NaAdjective;
            case "adv":
                return DictionaryPosMask.Adverb;
            case "exp":
                return DictionaryPosMask.Expression;
        }

        if (token.StartsWith("v5", StringComparison.Ordinal))
        {
            return DictionaryPosMask.GodanVerb;
        }

        if (token.StartsWith("vs-", StringComparison.Ordinal))
        {
            return DictionaryPosMask.SuruVerb;
        }

        if (token.StartsWith("n-", StringComparison.Ordinal))
        {
            return DictionaryPosMask.Noun;
        }

        if (token.StartsWith("adv-", StringComparison.Ordinal))
        {
            return DictionaryPosMask.Adverb;
        }

        return DictionaryPosMask.None;
    }
}
