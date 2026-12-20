using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Unfold.Dictionary;

public sealed record WiktionaryLanguagePair(string SourceCode, string TargetCode, string DisplaySize, string DownloadUrl)
{
    internal string PackId { get; } = WiktionaryCatalogClient.BuildPackId(SourceCode, TargetCode);
    internal FallbackPack? Fallback { get; init; }
}

public sealed class WiktionaryCatalogClient
{
    public const string MetadataUrl = "https://raw.githubusercontent.com/yomidevs/wiktionary-to-yomitan/master/docs/release_metadata_yomitan.json";
    public const string BaseDownloadUrl = "https://huggingface.co/datasets/daxida/wty-release/resolve/main/latest/dict";

    private const int MaxPackIdLength = 96;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly SemaphoreSlim FetchLock = new(1, 1);
    private static IReadOnlyList<WiktionaryLanguagePair>? cachedMainPairs;

    // Most used languages are listed first in pickers; the rest follow alphabetically.
    private static readonly string[] CommonLanguageOrder = { "en", "pt", "ja", "es", "fr", "de", "it", "zh", "ko", "ru" };

    private static readonly Dictionary<string, string> LanguageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = "English",
        ["pt"] = "Portuguese",
        ["ja"] = "Japanese",
        ["es"] = "Spanish",
        ["fr"] = "French",
        ["de"] = "German",
        ["it"] = "Italian",
        ["zh"] = "Chinese",
        ["ko"] = "Korean",
        ["ru"] = "Russian",
        ["ar"] = "Arabic",
        ["nl"] = "Dutch",
        ["pl"] = "Polish",
        ["tr"] = "Turkish",
        ["sv"] = "Swedish",
        ["hi"] = "Hindi",
        ["vi"] = "Vietnamese",
        ["th"] = "Thai",
        ["uk"] = "Ukrainian",
        ["cs"] = "Czech",
        ["el"] = "Greek",
        ["he"] = "Hebrew",
        ["id"] = "Indonesian",
        ["fi"] = "Finnish",
        ["no"] = "Norwegian",
        ["da"] = "Danish",
        ["ro"] = "Romanian",
        ["hu"] = "Hungarian",
        ["la"] = "Latin",
        ["ca"] = "Catalan",
        ["bg"] = "Bulgarian",
        ["hr"] = "Croatian",
        ["sr"] = "Serbian",
        ["sk"] = "Slovak",
        ["lt"] = "Lithuanian",
        ["lv"] = "Latvian",
        ["et"] = "Estonian",
        ["sl"] = "Slovenian",
        ["fa"] = "Persian",
        ["tl"] = "Tagalog",
        ["ms"] = "Malay",
        ["eo"] = "Esperanto",
        ["simple"] = "Simple English",
    };

    public static IReadOnlyList<WiktionaryLanguagePair> BuiltInPopularPairs { get; } = new[]
    {
        CreatePair("en", "pt", "1.0 MB"),
        CreatePair("en", "en", "106.4 MB"),
        CreatePair("pt", "en", "11.2 MB"),
        CreatePair("pt", "pt", "12.1 MB"),
        CreatePair("ja", "en", "16.0 MB"),
        CreatePair("ja", "pt", "438 KB"),
        CreatePair("es", "en", "21.4 MB"),
        CreatePair("es", "pt", "409 KB"),
        CreatePair("fr", "en", "10.7 MB"),
        CreatePair("de", "en", "16.6 MB"),
        CreatePair("zh", "en", "20.5 MB"),
        CreatePair("ko", "en", "7.2 MB"),
    };

    public static string BuildPackId(string sourceCode, string targetCode)
    {
        string raw = $"wty-{sourceCode}-{targetCode}".ToLowerInvariant();
        var slug = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            bool isSlugChar = c is >= 'a' and <= 'z' or >= '0' and <= '9';
            if (isSlugChar)
            {
                slug.Append(c);
                continue;
            }

            if (slug.Length > 0 && slug[^1] != '-')
            {
                slug.Append('-');
            }
        }

        if (slug.Length > MaxPackIdLength)
        {
            slug.Length = MaxPackIdLength;
        }

        return slug.ToString().Trim('-');
    }

    public static string BuildDownloadUrl(string sourceCode, string targetCode)
    {
        string source = Uri.EscapeDataString(sourceCode);
        string target = Uri.EscapeDataString(targetCode);
        return $"{BaseDownloadUrl}/{source}/{target}/wty-{source}-{target}.zip";
    }

    public static string GetLanguageDisplayName(string isoCode)
    {
        string code = isoCode.ToUpperInvariant();
        return LanguageNames.TryGetValue(isoCode, out string? name) ? $"{name} ({code})" : code;
    }

    public static async Task<IReadOnlyList<WiktionaryLanguagePair>> FetchAllMainPairsAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<WiktionaryLanguagePair>? cached = Volatile.Read(ref cachedMainPairs);
        if (cached is not null)
        {
            return cached;
        }

        await FetchLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cached = Volatile.Read(ref cachedMainPairs);
            if (cached is not null)
            {
                return cached;
            }

            using HttpResponseMessage response = await Http.GetAsync(MetadataUrl, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

            IReadOnlyList<WiktionaryLanguagePair> pairs = SortPairs(ParseMainPairs(document.RootElement));
            Volatile.Write(ref cachedMainPairs, pairs);
            return pairs;
        }
        finally
        {
            FetchLock.Release();
        }
    }

    internal static WiktionaryLanguagePair? FindPair(string id) =>
        (Volatile.Read(ref cachedMainPairs) ?? BuiltInPopularPairs).FirstOrDefault(p => p.PackId.Equals(id, StringComparison.OrdinalIgnoreCase));

    private static List<WiktionaryLanguagePair> ParseMainPairs(JsonElement root)
    {
        JsonElement sources = root.GetProperty("dicts").GetProperty("main").GetProperty("sources");
        JsonElement glossary = default;
        if (root.GetProperty("dicts").TryGetProperty("glossary", out var section))
            section.TryGetProperty("sources", out glossary);
        var pairs = new List<WiktionaryLanguagePair>();
        foreach (JsonProperty source in sources.EnumerateObject())
        {
            foreach (JsonProperty target in source.Value.GetProperty("targets").EnumerateObject())
            {
                string displaySize = target.Value.GetString()
                    ?? throw new InvalidDataException($"Missing size for Wiktionary pair {source.Name}->{target.Name}.");
                string? extra = glossary.ValueKind == JsonValueKind.Object && glossary.TryGetProperty(source.Name, out var lang)
                    && lang.GetProperty("targets").TryGetProperty(target.Name, out var size) ? size.GetString() : null;
                pairs.Add(CreatePair(source.Name, target.Name, displaySize, extra));
            }
        }

        return pairs;
    }

    private static IReadOnlyList<WiktionaryLanguagePair> SortPairs(IEnumerable<WiktionaryLanguagePair> pairs)
    {
        return pairs
            .OrderBy(pair => GetCommonRank(pair.SourceCode))
            .ThenBy(pair => GetLanguageDisplayName(pair.SourceCode), StringComparer.OrdinalIgnoreCase)
            .ThenBy(pair => GetCommonRank(pair.TargetCode))
            .ThenBy(pair => GetLanguageDisplayName(pair.TargetCode), StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static int GetCommonRank(string isoCode)
    {
        int index = Array.FindIndex(CommonLanguageOrder, code => string.Equals(code, isoCode, StringComparison.OrdinalIgnoreCase));
        return index < 0 ? CommonLanguageOrder.Length : index;
    }

    private static WiktionaryLanguagePair CreatePair(string sourceCode, string targetCode, string displaySize, string? glossarySize = null)
    {
        string url = BuildDownloadUrl(sourceCode, targetCode);
        var fallback = FallbackPack.Select(sourceCode, targetCode, url, glossarySize);
        if (fallback is not null) displaySize += $" + {fallback.Size} ({fallback.Name})";
        return new WiktionaryLanguagePair(sourceCode, targetCode, displaySize, url) { Fallback = fallback };
    }
}
