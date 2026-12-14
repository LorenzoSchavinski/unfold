using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Unfold.Storage;

namespace Unfold.Dictionary;

public static class PackUpgradePlanner
{
    private const string WiktionaryPackPrefix = "wty-";

    public static PackUpgradePlan Plan(string packDir, DictionaryPackManifest manifest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packDir);
        ArgumentNullException.ThrowIfNull(manifest);

        CompiledPackReader.ReadFormatHeaders(packDir, out int entriesVersion, out int indexVersion);

        bool hasTerms = manifest.TermCount > 0 || entriesVersion > 0;
        bool contentCurrent = hasTerms
            ? manifest.ContentVersion >= CompiledPackFormat.CurrentContentVersion
                && entriesVersion >= CompiledPackFormat.EntriesFormatVersionV3
            : manifest.ContentVersion >= CompiledPackFormat.CurrentContentVersion;

        if (contentCurrent)
        {
            if (!hasTerms)
                return new PackUpgradePlan(manifest, PackUpgradeAction.None, null, null, null);

            int effectiveIndexVersion = Math.Min(manifest.IndexVersion, indexVersion);
            if (effectiveIndexVersion >= CompiledPackFormat.CurrentIndexVersion)
                return new PackUpgradePlan(manifest, PackUpgradeAction.None, null, null, null);

            return new PackUpgradePlan(manifest, PackUpgradeAction.RebuildIndexLocally, null, null, null);
        }

        return PlanContentReimport(manifest);
    }

    internal static string ResolveSourceKind(string packId, bool isStarterPack)
    {
        if (isStarterPack || DictionaryPackCatalog.FindStarterPack(packId) is not null)
            return PackSourceKinds.Starter;
        if (IsWiktionaryPackId(packId))
            return PackSourceKinds.Wiktionary;
        return PackSourceKinds.Manual;
    }

    internal static bool IsWiktionaryPackId(string packId) =>
        packId.StartsWith(WiktionaryPackPrefix, StringComparison.OrdinalIgnoreCase);

    internal static void RebuildIndexLocally(
        string packDir,
        string stagingDir,
        DictionaryPackManifest manifest,
        CancellationToken cancellationToken)
    {
        CopyIfExists(packDir, stagingDir, CompiledPackFormat.EntriesFileName);
        CopyIfExists(packDir, stagingDir, CompiledPackFormat.KanjiFileName);
        CopyIfExists(packDir, stagingDir, CompiledPackFormat.TagsFileName);

        int keyCount = 0;
        string entriesPath = Path.Combine(stagingDir, CompiledPackFormat.EntriesFileName);
        if (File.Exists(entriesPath))
        {
            using var stream = new FileStream(
                entriesPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            int entriesVersion = CompiledPackFormat.ReadHeader(
                reader,
                CompiledPackFormat.EntriesMagic,
                CompiledPackFormat.EntriesFileName,
                CompiledPackFormat.EntriesFormatVersionV3);
            if (entriesVersion < CompiledPackFormat.EntriesFormatVersionV3)
                throw new InvalidDataException($"Cannot locally rebuild index for entries format v{entriesVersion}.");

            var entryKeys = new HashSet<string>(StringComparer.Ordinal);
            using var keyBuilder = new DiskKeyIndexBuilder(stagingDir);
            while (stream.Position < stream.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long offset = stream.Position;
                DictionaryTermEntry entry = CompiledPackFormat.ReadTermRecord(reader, entriesVersion, tagBank: null);
                string expressionKey = DictionaryTextNormalizer.NormalizeKey(entry.Expression);
                string readingKey = DictionaryTextNormalizer.NormalizeKey(entry.Reading);
                entryKeys.Clear();
                entryKeys.Add(expressionKey);
                entryKeys.Add(DictionaryTextNormalizer.KatakanaToHiragana(expressionKey));
                entryKeys.Add(readingKey);
                entryKeys.Add(DictionaryTextNormalizer.KatakanaToHiragana(readingKey));

                var posting = new DictionaryKeyPosting(offset, entry.PosMask, entry.Score, entry.Sequence, entry.Flags);
                foreach (string key in entryKeys)
                {
                    if (key.Length > 0) keyBuilder.Add(key, posting);
                }
            }

            keyCount = keyBuilder.Complete(
                Path.Combine(stagingDir, CompiledPackFormat.KeysFileName),
                Path.Combine(stagingDir, DiskKeyIndexFormat.PostingsFileName));
        }

        DictionaryPackManifest updated = manifest with
        {
            KeyCount = keyCount,
            InstalledBytes = new DirectoryInfo(stagingDir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length),
            IndexVersion = CompiledPackFormat.CurrentIndexVersion,
        };
        JsonFileStore.SaveAtomic(Path.Combine(stagingDir, CompiledPackFormat.ManifestFileName), updated);
    }

    internal static DictionaryPackManifest VerifyStagedPack(string stagingDir, string expectedPackId)
    {
        DictionaryPackManifest manifest = PackFileHelpers.LoadManifest(stagingDir)
            ?? throw new InvalidDataException("Upgraded pack is missing manifest.json.");

        if (!string.Equals(manifest.Id, expectedPackId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Upgraded pack id '{manifest.Id}' does not match '{expectedPackId}'.");
        if (manifest.ContentVersion < CompiledPackFormat.CurrentContentVersion)
            throw new InvalidDataException($"Upgraded pack content version {manifest.ContentVersion} is outdated.");
        if (manifest.IndexVersion < CompiledPackFormat.CurrentIndexVersion)
            throw new InvalidDataException($"Upgraded pack index version {manifest.IndexVersion} is outdated.");
        if (manifest.TermCount <= 0 && manifest.KanjiCount <= 0)
            throw new InvalidDataException("Upgraded pack contains no entries.");

        using var reader = new CompiledPackReader(stagingDir, manifest);
        if (manifest.TermCount > 0)
        {
            if (reader.EntriesFormatVersion < CompiledPackFormat.EntriesFormatVersionV3)
                throw new InvalidDataException($"Upgraded entries.bin version {reader.EntriesFormatVersion} is outdated.");
            if (reader.IndexFormatVersion < CompiledPackFormat.CurrentIndexVersion)
                throw new InvalidDataException($"Upgraded keys.bin version {reader.IndexFormatVersion} is outdated.");
            if (reader.ReadTermEntry(CompiledPackFormat.HeaderSize) is null)
                throw new InvalidDataException("Upgraded entries.bin failed entry read verification.");
        }
        else if (!CompiledPackFormat.TryReadHeaderVersion(
                     Path.Combine(stagingDir, CompiledPackFormat.KanjiFileName),
                     CompiledPackFormat.KanjiMagic,
                     out int kanjiVersion)
                 || kanjiVersion < CompiledPackFormat.FormatVersion)
        {
            throw new InvalidDataException("Upgraded kanji.bin failed header verification.");
        }

        return manifest;
    }

    private static PackUpgradePlan PlanContentReimport(DictionaryPackManifest manifest)
    {
        DictionaryStarterPack? starter = DictionaryPackCatalog.FindStarterPack(manifest.Id);
        if (string.Equals(manifest.SourceKind, PackSourceKinds.Starter, StringComparison.OrdinalIgnoreCase)
            || starter is not null)
        {
            string? url = !string.IsNullOrWhiteSpace(manifest.SourceUrl)
                ? manifest.SourceUrl
                : starter?.DownloadUrl;
            string? sha256 = !string.IsNullOrWhiteSpace(manifest.SourceSha256)
                ? manifest.SourceSha256
                : starter?.Sha256;
            if (!string.IsNullOrWhiteSpace(url))
            {
                return new PackUpgradePlan(
                    manifest,
                    PackUpgradeAction.ReimportManaged,
                    url,
                    string.IsNullOrWhiteSpace(sha256) ? null : sha256,
                    null);
            }
        }

        if (string.Equals(manifest.SourceKind, PackSourceKinds.Wiktionary, StringComparison.OrdinalIgnoreCase)
            || IsWiktionaryPackId(manifest.Id))
        {
            return new PackUpgradePlan(manifest, PackUpgradeAction.ReimportManaged, ResolveStaticWiktionaryUrl(manifest), null, null);
        }

        if (!string.IsNullOrWhiteSpace(manifest.SourceFilePath) && File.Exists(manifest.SourceFilePath))
            return new PackUpgradePlan(manifest, PackUpgradeAction.ReimportLocalZip, null, null, manifest.SourceFilePath);

        return new PackUpgradePlan(manifest, PackUpgradeAction.NeedsManualReselect, null, null, null);
    }

    private static string? ResolveStaticWiktionaryUrl(DictionaryPackManifest manifest)
    {
        if (!string.IsNullOrWhiteSpace(manifest.SourceUrl))
            return manifest.SourceUrl;

        foreach (WiktionaryLanguagePair pair in WiktionaryCatalogClient.BuiltInPopularPairs)
        {
            if (string.Equals(
                    WiktionaryCatalogClient.BuildPackId(pair.SourceCode, pair.TargetCode),
                    manifest.Id,
                    StringComparison.OrdinalIgnoreCase))
            {
                return pair.DownloadUrl;
            }
        }

        if (!string.IsNullOrWhiteSpace(manifest.SourceLanguage)
            && !string.IsNullOrWhiteSpace(manifest.TargetLanguage)
            && string.Equals(
                WiktionaryCatalogClient.BuildPackId(manifest.SourceLanguage, manifest.TargetLanguage),
                manifest.Id,
                StringComparison.OrdinalIgnoreCase))
        {
            return WiktionaryCatalogClient.BuildDownloadUrl(manifest.SourceLanguage, manifest.TargetLanguage);
        }

        return null;
    }

    private static void CopyIfExists(string sourceDir, string destinationDir, string fileName)
    {
        string sourcePath = Path.Combine(sourceDir, fileName);
        if (File.Exists(sourcePath))
            File.Copy(sourcePath, Path.Combine(destinationDir, fileName), overwrite: true);
    }
}
