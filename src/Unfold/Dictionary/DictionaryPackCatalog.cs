using System;
using System.Collections.Generic;

namespace Unfold.Dictionary;

public static class DictionaryPackCatalog
{
    public static readonly Uri JmdictUrl = new("https://www.edrdg.org/dokuwiki/doku.php?id=wiki_index.php_jmdict-edict_dictionary_project");
    public static readonly Uri KanjidicUrl = new("https://www.edrdg.org/dokuwiki/doku.php?id=wiki_index.php_kanjidic_project");
    public static readonly Uri WiktionaryUrl = new("https://www.wiktionary.org/");

    public const string YomitanDirectoryUrl = "https://yomitan.wiki/dictionaries/";
    public const string MultilingualHubUrl = "https://yomidevs.github.io/wiktionary-to-yomitan/download/";

    // Pinned to one jmdict-yomitan release so the SHA-256 hashes stay valid.
    private const string JmdictYomitanReleaseUrl =
        "https://github.com/yomidevs/jmdict-yomitan/releases/download/2026-12-13/";

    // Tracks the rolling "latest" wty release, so these packs change upstream and carry no pinned hash.
    private const string WiktionaryLatestDictUrl =
        "https://huggingface.co/datasets/daxida/wty-release/resolve/main/latest/dict/";

    public static IReadOnlyList<DictionaryStarterPack> StarterPacks { get; } = new[]
    {
        new DictionaryStarterPack(
            Id: "wty-en-pt",
            Title: "English → Portuguese (Wiktionary)",
            Description: "English words with Portuguese translations",
            SourceLanguage: "en",
            TargetLanguage: "pt",
            Kind: DictionaryPackKind.Terms,
            DownloadUrl: WiktionaryLatestDictUrl + "en/pt/wty-en-pt.zip",
            Sha256: "",
            DisplaySize: "~16 MB including KOReader",
            LicenseNotice: "Wiktionary and KOReader (CC BY-SA 4.0)"),
        new DictionaryStarterPack(
            Id: "wty-en-en",
            Title: "English Definitions (Wiktionary)",
            Description: "Full English dictionary definitions",
            SourceLanguage: "en",
            TargetLanguage: "en",
            Kind: DictionaryPackKind.Terms,
            DownloadUrl: WiktionaryLatestDictUrl + "en/en/wty-en-en.zip",
            Sha256: "",
            DisplaySize: "~106 MB",
            LicenseNotice: "Wiktionary (CC BY-SA 4.0)"),
        new DictionaryStarterPack(
            Id: "jmdict-english",
            Title: "Japanese → English (JMdict)",
            Description: "Japanese words, kana readings, and English meanings",
            SourceLanguage: "ja",
            TargetLanguage: "en",
            Kind: DictionaryPackKind.Terms,
            DownloadUrl: JmdictYomitanReleaseUrl + "JMdict_english.zip",
            Sha256: "4add45e77058773d9ec18934f5ac6bd19720871999272f9e5fc321cfb7dd55c2",
            DisplaySize: "~15 MB",
            LicenseNotice: "EDRDG JMdict (CC BY-SA 4.0)",
            FooterLabel: $"[JMdict]({JmdictUrl})"),
        new DictionaryStarterPack(
            Id: "kanjidic-english",
            Title: "Japanese Kanji → English (KANJIDIC)",
            Description: "Single-kanji on/kun readings, meanings, strokes, and frequency",
            SourceLanguage: "ja",
            TargetLanguage: "en",
            Kind: DictionaryPackKind.Kanji,
            DownloadUrl: JmdictYomitanReleaseUrl + "KANJIDIC_english.zip",
            Sha256: "c8842d90c3c890ca2c767ff6da472bf01784270a8e529cd2dbdfb829b7711dc5",
            DisplaySize: "~704 KB",
            LicenseNotice: "EDRDG KANJIDIC2 (CC BY-SA 4.0)",
            FooterLabel: $"[KANJIDIC]({KanjidicUrl})"),
    };

    public static DictionaryStarterPack? FindStarterPack(string? id)
    {
        foreach (var pack in StarterPacks)
        {
            if (string.Equals(pack.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                return pack;
            }
        }

        return null;
    }
}
