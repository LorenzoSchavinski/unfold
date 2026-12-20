# Dictionary sources

Unfold's MIT license covers the application. Dictionary data is licensed separately. The portable app includes documentation and notices. You choose which packs to download or import.

## Japanese words and kanji

Unfold uses the [JMdict](https://www.edrdg.org/dokuwiki/doku.php?id=wiki_index.php_jmdict-edict_dictionary_project) and [KANJIDIC2](https://www.edrdg.org/dokuwiki/doku.php?id=wiki_index.php_kanjidic_project) files compiled by the Electronic Dictionary Research and Development Group (EDRDG). Copyright belongs to their respective rights holders as listed in the [EDRDG licence statement](https://www.edrdg.org/edrdg/licence.html). The files are available under [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/). [JMdict for Yomitan](https://github.com/yomidevs/jmdict-yomitan) converts them to the packs offered by Unfold.

Offline copies include the [JMdict documentation](JMdict.txt), [KANJIDIC documentation](KANJIDIC.txt) and [EDRDG licence](EDRDG-licence.html). The documentation uses the original wiki text. The offline licence omits images and expands relative links.

## Wiktionary

The language packs contain entries by [Wiktionary contributors](https://www.wiktionary.org/). See an entry's history on its source wiki for individual authors. [Wiktextract](https://github.com/tatuylonen/wiktextract) extracts the data published by [Kaikki](https://kaikki.org/). [Wiktionary to Yomitan](https://github.com/yomidevs/wiktionary-to-yomitan) converts it into [downloadable packs](https://huggingface.co/datasets/daxida/wty-release). Unfold uses the text under [CC BY-SA 4.0](https://creativecommons.org/licenses/by-sa/4.0/). See [Wiktionary copyright information](https://en.wiktionary.org/wiki/Wiktionary:Copyrights) and the notices in each pack.

## Additional sources for missing words

Some pairs download a second pack directly from its publisher. Unfold checks it when the main pack has no answer for the same text. Wiktionary glossary packs use the Wiktionary terms above.

[Elementare](https://github.com/elementare/jmdict_portuguese) provides a Portuguese adaptation of JMdict under [GPL v3](https://github.com/elementare/jmdict_portuguese/blob/master/LICENSE). The original JMdict credits and licence appear above.

[KOReader dictionaries](https://github.com/DanielGregorini/koreader-dicts/releases/tag/v1.5.0) by Daniel Gregorini and contributors supply translations and inflected forms. See the source credits and CC BY-SA 4.0 licence included in each archive. [FreeDict](https://freedict.org/downloads/) supplies Italian and Russian translations into Portuguese from WikDict. See each archive for its contributors and licence. Unfold extracts translations and indexes them locally.

## How Unfold uses the data

Unfold indexes entries locally, groups meanings, shortens previews and can generate romanized readings. Adapted dictionary content remains under the applicable source license. Attribution does not imply endorsement.

For imported Yomitan ZIP files, check the publisher's terms before sharing entries. Open **General → Dictionaries → Installed dictionaries** to see the attribution supplied by a pack.
