using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Providers;
using Unfold.Storage;

namespace Unfold.Dictionary;

internal record FallbackPack(string Name, string Size, string Url, string Home, string? Hash = null,
    string Root = "", string? Attribution = null)
{
    internal const string DirectoryName = "fallback";
    private const string ElementareRevision = "d916dcbcf1ac282b833a8e2a4b5d9a323a4f60ff";
    private const string Prefix = "fallback-";
    internal static string Id(string primary) => Prefix + primary;
    internal static string PrimaryId(string id) => id.StartsWith(Prefix, StringComparison.Ordinal) ? id[Prefix.Length..] : id;

    internal static FallbackPack? Select(string source, string target, string url, string? glossarySize)
    {
        if (source == target) return null;
        if (source == "ja" && target == "pt")
            return new("Elementare", "7.6 MB", "https://codeload.github.com/elementare/jmdict_portuguese/zip/" + ElementareRevision,
                "https://github.com/elementare/jmdict_portuguese", "583a167a25598be83ee238b12a90ace4ddddfbbe703ee530d7a38b8f77bc1ba3",
                $"jmdict_portuguese-{ElementareRevision}/", "Elementare / EDRDG JMdict");

        if (target == "pt" && StarDictPack.Select(source) is { } pack) return pack;
        return glossarySize is null ? null : new("Wiktionary glossary", glossarySize,
            url[..^4] + "-gloss.zip", DictionaryPackCatalog.MultilingualHubUrl);
    }

    internal async Task<DictionaryPackManifest> InstallAsync(DictionaryPackManager manager, WiktionaryLanguagePair pair,
        DictionaryPackManifest main, string staging, IProgress<DictionaryDownloadProgress>? progress, CancellationToken token)
    {
        string archive = Path.Combine(staging, "extra.part");
        string path = Path.Combine(staging, DirectoryName);
        DictionaryPackManifest extra;
        try
        {
            await LocalAiArchiveHelper.DownloadFileAsync(manager.HttpClient, Url, archive, $"Downloading {Name}...", null,
                Hash, PackFileHelpers.ToDownloadCallback(main.Id, progress), token).ConfigureAwait(false);
            Directory.CreateDirectory(path);
            string id = Id(main.Id);
            progress?.Report(new(main.Id, $"Importing {Name}...", 0, 0, 0, true));
            extra = await Task.Run(() => this is StarDictPack star
                ? star.Import(archive, path, id, token)
                : new YomitanZipImporter().ImportZip(archive, path, id, false, progress, token,
                    root: Root, saveManifest: false), token).ConfigureAwait(false);

            extra = extra with
            {
                Title = Name, SourceLanguage = pair.SourceCode, TargetLanguage = pair.TargetCode,
                SourceHomeUrl = Home, SourceUrl = Url, SourceSha256 = Hash,
                Attribution = Attribution ?? Name
            };
            JsonFileStore.SaveAtomic(Path.Combine(path, CompiledPackFormat.ManifestFileName), extra);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            if (!PackFileHelpers.TryDeleteDirectoryWithRetry(path)) throw;
            var result = Preserve(Path.Combine(manager.DictionariesDirectory, main.Id), staging, main);
            string status = result == main ? "Only the main dictionary is available." : "Kept the previous fallback.";
            return result with { InstallWarning = $"{Name} failed. {status} Reinstall to retry." };
        }
        finally { File.Delete(archive); }
        return Attach(staging, main, extra);
    }

    // Copy the companion intact: its aliases are absent from the primary entry stream.
    internal static DictionaryPackManifest Preserve(string installed, string staging, DictionaryPackManifest main, bool rebuilding = false)
    {
        string source = Path.Combine(installed, DirectoryName);
        if (PackFileHelpers.LoadManifest(source) is not { } extra || extra.Id != Id(main.Id)) return main;
        string dest = Directory.CreateDirectory(Path.Combine(staging, DirectoryName)).FullName;
        foreach (string file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)));
        return Attach(staging, main, extra, rebuilding);
    }

    private static DictionaryPackManifest Attach(string staging, DictionaryPackManifest main, DictionaryPackManifest extra, bool rebuilding = false)
    {
        main = main with
        {
            InstalledBytes = main.InstalledBytes + extra.InstalledBytes,
            Attribution = rebuilding ? main.Attribution :
                $"{main.Attribution} \u00b7 Fallback: {extra.Attribution}".TrimStart(' ', '\u00b7')
        };
        JsonFileStore.SaveAtomic(Path.Combine(staging, CompiledPackFormat.ManifestFileName), main);
        return main;
    }
}
