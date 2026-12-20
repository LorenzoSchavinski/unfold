using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Unfold.Storage;

namespace Unfold.Dictionary;

internal sealed record YomitanImportOptions(
    string SourceKind = "",
    string? SourceUrl = null,
    string? SourceSha256 = null,
    string? SourceFilePath = null,
    int DisplayOrder = int.MaxValue,
    bool Enabled = true);

internal sealed class YomitanZipImporter
{
    private const int SupportedFormat = 3;
    private const string ImportStage = "Importing";
    private const string NonLemmaTag = "non-lemma";

    // [0-9] rather than \d: \d matches non-ASCII digits that long.TryParse rejects.
    private static readonly Regex TermBankPattern = new(@"^term_bank_([0-9]+)\.json$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex KanjiBankPattern = new(@"^kanji_bank_([0-9]+)\.json$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TagBankPattern = new(@"^tag_bank_([0-9]+)\.json$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex MetaBankPattern = new(@"^(term|kanji)_meta_bank_([0-9]+)\.json$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private sealed record YomitanIndex(
        string Title,
        string Revision,
        string? SourceLanguage,
        string? TargetLanguage,
        string? Attribution,
        string? Author,
        string? Url);

    public DictionaryPackManifest ImportZip(
        string zipPath,
        string destinationDirectory,
        string packId,
        bool isStarterPack,
        IProgress<DictionaryDownloadProgress>? progress,
        CancellationToken cancellationToken,
        YomitanImportOptions? options = null, string root = "", bool saveManifest = true)
    {
        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        List<ZipArchiveEntry> rootEntries = archive.Entries
            .Where(entry => entry.Name.Length > 0 && entry.FullName == root + entry.Name)
            .ToList();

        ZipArchiveEntry indexEntry = rootEntries.FirstOrDefault(entry => string.Equals(entry.Name, "index.json", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("Zip archive has no index.json at its root, so it is not a Yomitan dictionary.");
        YomitanIndex index = ReadIndex(indexEntry);

        List<ZipArchiveEntry> termBanks = SelectBanks(rootEntries, TermBankPattern);
        List<ZipArchiveEntry> kanjiBanks = SelectBanks(rootEntries, KanjiBankPattern);
        List<ZipArchiveEntry> tagBanks = SelectBanks(rootEntries, TagBankPattern);
        if (termBanks.Count == 0 && kanjiBanks.Count == 0)
        {
            if (rootEntries.Any(entry => MetaBankPattern.IsMatch(entry.FullName)))
            {
                throw new InvalidDataException("Frequency or pitch metadata-only Yomitan packs are not supported yet. Import a word or kanji dictionary zip.");
            }

            throw new InvalidDataException("Zip archive does not contain any Yomitan term or kanji banks.");
        }

        // Parse tag banks first so term import can classify entry flags using full tag_bank metadata.
        var tagBank = new Dictionary<string, DictionaryTagInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (ZipArchiveEntry bank in tagBanks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using Stream stream = bank.Open();
            YomitanTagBank.ReadTagBank(stream, tagBank, cancellationToken);
        }

        long totalBytes = termBanks.Concat(kanjiBanks).Sum(entry => entry.Length);
        long processedBytes = 0;
        int termCount;
        int kanjiCount;
        int keyCount;

        using (CompiledPackWriter writer = new CompiledPackWriter(destinationDirectory))
        {
            foreach (ZipArchiveEntry bank in termBanks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ImportTermBank(bank, tagBank, writer, cancellationToken);
                processedBytes += bank.Length;
                Report(progress, packId, processedBytes, totalBytes);
            }

            foreach (ZipArchiveEntry bank in kanjiBanks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ImportKanjiBank(bank, writer, cancellationToken);
                processedBytes += bank.Length;
                Report(progress, packId, processedBytes, totalBytes);
            }

            if (tagBank.Count > 0)
            {
                writer.WriteTagBank(tagBank);
            }

            cancellationToken.ThrowIfCancellationRequested();
            (termCount, kanjiCount, keyCount) = writer.Complete();
        }

        if (termCount == 0 && kanjiCount == 0)
        {
            throw new InvalidDataException("Yomitan banks contained no entries with text definitions.");
        }

        YomitanImportOptions importOptions = options ?? new YomitanImportOptions();
        DictionaryPackManifest manifest = new DictionaryPackManifest(
            Id: packId,
            Title: index.Title,
            Revision: index.Revision,
            SourceLanguage: index.SourceLanguage ?? string.Empty,
            TargetLanguage: index.TargetLanguage ?? string.Empty,
            Attribution: index.Attribution ?? string.Empty,
            Kind: termCount > 0 && kanjiCount > 0
                ? DictionaryPackKind.Mixed
                : termCount > 0 ? DictionaryPackKind.Terms : DictionaryPackKind.Kanji,
            Enabled: importOptions.Enabled,
            IsStarterPack: isStarterPack,
            TermCount: termCount,
            KanjiCount: kanjiCount,
            KeyCount: keyCount,
            InstalledBytes: new DirectoryInfo(destinationDirectory)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .Sum(file => file.Length),
            InstalledAtUtc: DateTimeOffset.UtcNow,
            ContentVersion: CompiledPackFormat.CurrentContentVersion,
            IndexVersion: CompiledPackFormat.CurrentIndexVersion,
            SourceKind: importOptions.SourceKind,
            SourceUrl: importOptions.SourceUrl,
            SourceSha256: importOptions.SourceSha256,
            SourceFilePath: importOptions.SourceFilePath,
            DisplayOrder: importOptions.DisplayOrder,
            Author: index.Author,
            SourceHomeUrl: index.Url);

        if (saveManifest) JsonFileStore.SaveAtomic(Path.Combine(destinationDirectory, CompiledPackFormat.ManifestFileName), manifest);
        return manifest;
    }

    private static void Report(IProgress<DictionaryDownloadProgress>? progress, string packId, long processedBytes, long totalBytes)
    {
        if (progress is null)
            return;

        double fraction = totalBytes > 0 ? (double)processedBytes / totalBytes : 1d;
        progress.Report(new DictionaryDownloadProgress(packId, ImportStage, processedBytes, totalBytes, fraction, false));
    }

    private static YomitanIndex ReadIndex(ZipArchiveEntry entry)
    {
        using Stream stream = entry.Open();
        using JsonDocument document = JsonDocument.Parse(stream);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Yomitan index.json must be a JSON object.");
        }

        int? format = ReadInt(root, "format") ?? ReadInt(root, "version");
        if (format != SupportedFormat)
        {
            string found = format?.ToString(CultureInfo.InvariantCulture) ?? "missing";
            throw new InvalidDataException($"Yomitan dictionary format {found} is not supported; only format {SupportedFormat} can be imported.");
        }

        string title = ReadText(root, "title") ?? string.Empty;
        if (title.Length == 0)
        {
            throw new InvalidDataException("Yomitan index.json has no title.");
        }

        string revision = ReadText(root, "revision")
            ?? throw new InvalidDataException("Yomitan index.json has no revision.");

        return new YomitanIndex(
            title,
            revision,
            ReadText(root, "sourceLanguage"),
            ReadText(root, "targetLanguage"),
            ReadText(root, "attribution"),
            ReadText(root, "author"),
            ReadText(root, "url"));
    }

    // Bank numbers too large for a long are skipped; no real pack numbers banks that high.
    private static List<ZipArchiveEntry> SelectBanks(List<ZipArchiveEntry> rootEntries, Regex pattern)
    {
        List<(long Number, ZipArchiveEntry Entry)> banks = new();
        foreach (ZipArchiveEntry entry in rootEntries)
        {
            Match match = pattern.Match(entry.Name);
            if (match.Success && long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long number))
            {
                banks.Add((number, entry));
            }
        }

        return banks.OrderBy(bank => bank.Number).Select(bank => bank.Entry).ToList();
    }

    private static void ImportTermBank(
        ZipArchiveEntry bank,
        IReadOnlyDictionary<string, DictionaryTagInfo> tagBank,
        CompiledPackWriter writer,
        CancellationToken cancellationToken)
    {
        var glosses = new List<string>();
        var redirects = new List<YomitanFormRedirect>();
        var extractedTags = new List<string>();

        using Stream stream = bank.Open();
        JsonArrayStreamReader.ForEachRow(stream, bank.FullName, row =>
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() < 8 || row[0].ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException($"{bank.FullName} contains a term row that is not an 8-element Yomitan tuple.");
            }

            string expression = row[0].GetString()!;
            string reading = AsString(row[1]) ?? string.Empty;
            string? rawDefinitionTags = AsString(row[2]);
            string? rules = AsString(row[3]);
            int score = AsInt(row[4]) ?? 0;
            int sequence = AsInt(row[6]) ?? 0;
            string? rawTermTags = AsString(row[7]);

            glosses.Clear();
            redirects.Clear();
            extractedTags.Clear();
            YomitanContentExtractor.ExtractGlossary(row[5], glosses, redirects, extractedTags);

            if (glosses.Count == 0 && redirects.Count == 0)
                return;

            string[] allDefTags = CombineTags(SplitWords(rawDefinitionTags), extractedTags);
            string[] allTermTags = SplitWords(rawTermTags);
            DictionaryEntryFlags flags = YomitanTagBank.ClassifyMetadataFlags(expression, allDefTags, allTermTags, tagBank);

            string[] defTags = StripNonLemma(allDefTags);
            string[] termTags = StripNonLemma(allTermTags);
            string[] mergedTags = MergeDistinctTags(defTags, termTags);
            uint posMask = DictionaryTextNormalizer.ParsePosMask(rules, rawDefinitionTags);

            if (glosses.Count > 0)
            {
                writer.AddTerm(new DictionaryTermEntry(
                    expression,
                    reading,
                    glosses.ToArray(),
                    mergedTags,
                    posMask,
                    score,
                    null,
                    null,
                    defTags,
                    termTags,
                    sequence,
                    flags));
            }

            if (redirects.Count > 0)
            {
                string[] targets = new string[redirects.Count];
                string[] reasons = new string[redirects.Count];
                for (int i = 0; i < redirects.Count; i++)
                {
                    targets[i] = redirects[i].TargetLemma;
                    reasons[i] = redirects[i].Reason;
                }

                writer.AddTerm(new DictionaryTermEntry(
                    expression,
                    reading,
                    Array.Empty<string>(),
                    mergedTags,
                    posMask,
                    score,
                    targets,
                    reasons,
                    defTags,
                    termTags,
                    sequence,
                    flags));
            }
        }, cancellationToken);
    }

    private static void ImportKanjiBank(ZipArchiveEntry bank, CompiledPackWriter writer, CancellationToken cancellationToken)
    {
        using Stream stream = bank.Open();
        JsonArrayStreamReader.ForEachRow(stream, bank.FullName, row =>
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() < 6 || row[0].ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException($"{bank.FullName} contains a kanji row that is not a 6-element Yomitan tuple.");
            }

            string[] meanings = row[4].ValueKind == JsonValueKind.Array
                ? row[4].EnumerateArray()
                    .Select(AsString)
                    .Select(value => value?.Trim() ?? string.Empty)
                    .Where(value => value.Length > 0)
                    .ToArray()
                : Array.Empty<string>();

            JsonElement stats = row[5];
            writer.AddKanji(new DictionaryKanjiEntry(
                row[0].GetString()!,
                SplitWords(AsString(row[1])),
                SplitWords(AsString(row[2])),
                meanings,
                SplitWords(AsString(row[3])),
                ReadInt(stats, "strokes"),
                ReadInt(stats, "grade"),
                ReadInt(stats, "freq") ?? ReadInt(stats, "frequency")));
        }, cancellationToken);
    }

    private static string[] CombineTags(string[] baseTags, List<string> extractedTags)
    {
        if (extractedTags.Count == 0)
            return baseTags;

        var combined = new List<string>(baseTags.Length + extractedTags.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string tag in baseTags)
        {
            if (seen.Add(tag)) combined.Add(tag);
        }

        foreach (string tag in extractedTags)
        {
            if (seen.Add(tag)) combined.Add(tag);
        }

        return combined.ToArray();
    }

    private static string[] StripNonLemma(string[] tags)
    {
        bool hasNonLemma = false;
        for (int i = 0; i < tags.Length; i++)
        {
            if (string.Equals(tags[i], NonLemmaTag, StringComparison.OrdinalIgnoreCase))
            {
                hasNonLemma = true;
                break;
            }
        }

        if (!hasNonLemma)
            return tags;

        return tags.Where(tag => !string.Equals(tag, NonLemmaTag, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    private static string[] MergeDistinctTags(string[] first, string[] second)
    {
        if (second.Length == 0)
            return first;
        if (first.Length == 0)
            return second;

        return first.Concat(second).Distinct(StringComparer.Ordinal).ToArray();
    }

    private static string[] SplitWords(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? Array.Empty<string>()
            : value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static string? AsString(JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static string? ReadText(JsonElement obj, string propertyName)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(propertyName, out JsonElement value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static int? ReadInt(JsonElement obj, string propertyName) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(propertyName, out JsonElement value)
            ? AsInt(value)
            : null;

    // Yomitan stores scores as numbers but kanji stats as strings, so both shapes are accepted.
    private static int? AsInt(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Number)
        {
            if (element.TryGetInt32(out int whole))
                return whole;

            double value = element.GetDouble();
            return value is >= int.MinValue and <= int.MaxValue ? (int)Math.Round(value) : null;
        }

        if (element.ValueKind == JsonValueKind.String
            && int.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return parsed;
        }

        return null;
    }
}
