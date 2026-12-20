using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Unfold.Dictionary;

// Only the pinned publisher layouts below are supported, not arbitrary StarDict imports.
internal sealed record StarDictPack(string Pair, string Size, string Hash, bool FreeDict = false)
    : FallbackPack(FreeDict ? "FreeDict" : "KOReader", Size,
        FreeDict ? $"https://download.freedict.org/dictionaries/{Pair}/2026.12.07/freedict-{Pair}-2026.12.07.stardict.tar.xz"
            : $"https://github.com/DanielGregorini/koreader-dicts/releases/download/v1.5.0/{Pair}.zip",
        FreeDict ? "https://freedict.org/downloads/" : "https://github.com/DanielGregorini/koreader-dicts", Hash)
{
    internal static StarDictPack? Select(string source) => source switch
    {
        "en" => new("en-pt", "14.9 MB", "db7042eb092d567101b6f04fb8fe11e0f77d3c94f0b38e112866a6b470deeab0"),
        "de" => new("de-pt", "2.3 MB", "67f6c1222d148ff4a8044de746caeea36910f81e9e30801d8ba670a873dbb603"),
        "es" => new("es-pt", "3.0 MB", "6438e3a35d1129aa9f4070841089a3aee9f4bce50ece8ebc6592d10279909ecc"),
        "fr" => new("fr-pt", "2.6 MB", "5efa85f1f71cfe1bc8dc39db0c93f2d1b4ecaa4b1d44f5da140e38116cf50888"),
        "it" => new("ita-por", "457 KB", "67bdaf02d73a99dfcea2d7723f28e70ebb7668843eed07a6a1f3c8aee3cfcfe0", true),
        "ru" => new("rus-por", "436 KB", "afe3fa9f3e56ee51d2c8c08185498e8eca64ec65adb4913d7c21364ff84af460", true),
        _ => null
    };

    internal DictionaryPackManifest Import(string archive, string path, string id, CancellationToken token)
    {
        using var zip = FreeDict ? null : ZipFile.OpenRead(archive);
        byte[] Read(string extension)
        {
            token.ThrowIfCancellationRequested();
            string name = $"{Pair}/{Pair}.{extension}";
            using var tar = zip is null ? OpenTar(archive, name) : null;
            using var input = tar?.StandardOutput.BaseStream ?? zip?.GetEntry(name)?.Open()
                ?? throw new InvalidDataException($"Missing {name}");
            using var gzip = extension is "idx.gz" or "dict.dz" ? new GZipStream(input, CompressionMode.Decompress) : null;
            using var output = new MemoryStream();
            (gzip ?? input).CopyToAsync(output, token).GetAwaiter().GetResult();
            tar?.WaitForExit();
            if (tar is { ExitCode: not 0 }) throw new InvalidDataException($"Could not read {name} from FreeDict.");
            return output.ToArray();
        }

        using var writer = new CompiledPackWriter(path);
        var postings = FreeDict ? null : new List<DictionaryKeyPosting?>();
        var headwords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var translations = new Regex(FreeDict ? "<div>([^<>]+)</div>" : "<b>([^<>]+)</b>");
        byte[] data = Read(FreeDict ? "dict" : "dict.dz");
        ReadOnlySpan<byte> index = Read(FreeDict ? "idx.gz" : "idx");
        while (!index.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            string word = ReadWord(ref index);
            int offset = ReadNumber(ref index);
            int length = ReadNumber(ref index);
            string html = Encoding.UTF8.GetString(data, offset, length);
            string[] meanings = translations.Matches(html).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value).Trim())
                .Where(t => t.Length > 0).Distinct().ToArray();
            DictionaryKeyPosting? posting = meanings.Length == 0 ? null : writer.AddTerm(new(word, "", meanings, [], 0, 0));
            if (postings is not null && posting is not null) headwords.Add(word);
            postings?.Add(posting);
        }

        // .syn positions refer to the original index, including rows without translations.
        if (postings is not null)
        {
            ReadOnlySpan<byte> aliases = Read("syn");
            while (!aliases.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                string alias = ReadWord(ref aliases);
                if (postings[ReadNumber(ref aliases)] is { } posting && !headwords.Contains(alias))
                    writer.AddAlias(alias, posting);
            }
        }
        var counts = writer.Complete();
        if (counts.TermCount == 0) throw new InvalidDataException($"No translations found in {Name}.");
        return new(id, Name, FreeDict ? "2026.12.07" : "1.5.0", "", "", Name, DictionaryPackKind.Terms,
            TermCount: counts.TermCount, KeyCount: counts.KeyCount, InstalledAtUtc: DateTimeOffset.UtcNow,
            InstalledBytes: new DirectoryInfo(path).EnumerateFiles().Sum(f => f.Length),
            ContentVersion: CompiledPackFormat.CurrentContentVersion, IndexVersion: CompiledPackFormat.CurrentIndexVersion);
    }

    private static string ReadWord(ref ReadOnlySpan<byte> input)
    {
        int end = input.IndexOf((byte)0);
        string word = Encoding.UTF8.GetString(input[..end]);
        input = input[(end + 1)..];
        return word;
    }

    private static int ReadNumber(ref ReadOnlySpan<byte> input)
    {
        int value = BinaryPrimitives.ReadInt32BigEndian(input);
        input = input[4..];
        return value;
    }

    // Windows tar streams just the requested member of the verified xz archive.
    private static Process OpenTar(string archive, string name) =>
        Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "tar.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            ArgumentList = { "-xOf", archive, name }
        }) ?? throw new IOException("Could not start Windows tar.");
}
