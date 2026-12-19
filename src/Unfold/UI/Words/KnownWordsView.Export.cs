using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using Unfold.Dictionary;
using Unfold.Models;
using Unfold.Services;
using Unfold.Storage;
using Unfold.UI.Dictionary;

namespace Unfold.UI;

public partial class KnownWordsView
{
    private async void ExportAnkiButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            FileName = "Unfold.tsv", Filter = "Anki tab-separated file (*.tsv)|*.tsv", DefaultExt = ".tsv"
        };
        if (dialog.ShowDialog(_hostWindow ?? Window.GetWindow(this)) != true) return;

        ClearErrorBanner();
        ExportAnkiButton.IsEnabled = false;
        try
        {
            string path = dialog.FileName;
            int count = await Task.Run(() => ExportAnki(_wordsStore, path));
            ShowFeedback(count == 1 ? "Exported 1 card for Anki." : $"Exported {count} cards for Anki.");
        }
        catch (Exception ex)
        {
            AppErrorLog.Write("Anki export failed", ex);
            ShowError("Could not export all saved entries. No file was replaced.", () => ExportAnkiButton_Click(sender, e));
        }
        finally { ExportAnkiButton.IsEnabled = true; }
    }

    internal static int ExportAnki(WordsStore store, string path)
    {
        var entries = store.Query(UnfoldMode.Dictionary, WordCollectionKind.Saved);
        int count = 0;
        string temp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        try
        {
            using (var writer = new StreamWriter(temp))
            {
                writer.WriteLine("#separator:tab");
                writer.WriteLine("#html:true");
                writer.WriteLine("#columns:Front\tBack");
                // Headers collapse whitespace. Load one term at a time and keep exact fronts distinct.
                foreach (var term in entries.GroupBy(entry => entry.Term))
                foreach (var card in term.Select(entry => store.TryLoadPayload(entry)?.Dictionary
                    ?? throw new InvalidDataException("Saved dictionary entry unavailable."))
                    .GroupBy(word => word.Expression))
                {
                    writer.Write($"<div class='unfold-front' style='{TitleStyle}'>{Html(card.Key)}</div>\t");
                    writer.Write(AnswerStyle);
                    writer.WriteLine(string.Join("<hr>", card.Select(AnkiAnswer).Distinct()));
                    count++;
                }
            }
            File.Move(temp, path, overwrite: true);
            return count;
        }
        finally { File.Delete(temp); }
    }

    private static string Html(string text) => WebUtility.HtmlEncode(text).Replace('\t', ' ').ReplaceLineEndings("<br>");

    private static string Furigana(string word, string reading)
    {
        static string Ruby(string text, string kana) => $"<ruby>{Html(text)}<rt>{Html(kana)}</rt></ruby>";
        string whole = Ruby(word, reading);
        var anchors = new List<(int Start, int Length)>();
        int offset = 0;
        foreach (var rune in word.EnumerateRunes())
        {
            if (WordScanHelpers.IsKana(rune))
            {
                if (anchors.Count > 0 && anchors[^1].Start + anchors[^1].Length == offset)
                    anchors[^1] = (anchors[^1].Start, anchors[^1].Length + rune.Utf16SequenceLength);
                else anchors.Add((offset, rune.Utf16SequenceLength));
            }
            else if (!WordScanHelpers.IsCjkIdeograph(rune)) return whole;
            offset += rune.Utf16SequenceLength;
        }
        if (anchors.Count == 0) return whole;

        // Each kanji group needs at least one kana. Only split when the earliest
        // and latest possible placements of every written kana run agree.
        string folded = DictionaryTextNormalizer.KatakanaToHiragana(reading);
        string expression = DictionaryTextNormalizer.KatakanaToHiragana(word);
        var positions = new int[anchors.Count];
        int end = reading.Length;
        for (int i = anchors.Count - 1; i >= 0; i--)
        {
            var (start, length) = anchors[i];
            bool suffix = start + length == word.Length;
            if (!suffix) end--;
            if (end < length) return whole;
            int pos = folded.AsSpan(0, end).LastIndexOf(expression.AsSpan(start, length));
            if (pos < 0 || (suffix && pos + length != end)) return whole;
            positions[i] = end = start == 0 ? 0 : pos;
        }

        var result = new StringBuilder();
        int w = 0, r = 0;
        for (int i = 0; i < anchors.Count; i++)
        {
            var (start, length) = anchors[i];
            int pos = positions[i];
            if (start > w)
            {
                if (pos <= r) return whole;
                if (start + length < word.Length &&
                    folded.IndexOf(expression.Substring(start, length), r + 1, StringComparison.Ordinal) != pos) return whole;
                result.Append(Ruby(word[w..start], reading[r..pos]));
            }
            else if (!folded.StartsWith(expression[..length], StringComparison.Ordinal)) return whole;
            result.Append(word, start, length);
            w = start + length;
            r = pos + length;
        }
        if (w < word.Length) result.Append(Ruby(word[w..], reading[r..]));
        return result.ToString();
    }

    private const string AnswerStyle = "<style>hr#answer,.unfold-front{display:none}.unfold-word rt{font-size:0.46em;position:relative;bottom:0.25em}" +
            ".unfold-kana{align-self:center;text-align:left;margin-left:1em;font-size:0.43em;opacity:0.72}.unfold-kana span{white-space:nowrap}" +
            "@media(max-width:540px){.unfold-kana{grid-column:1/-1;text-align:center;margin:0.4em 0 0}}</style>";

    private const string TitleStyle = "font-size:44px;line-height:1.4;overflow-wrap:anywhere";

    private static string AnkiAnswer(DictionarySnapshotPayload word)
    {
        var readings = new List<string>();
        string term = Html(word.Expression);
        string? ruby = null;
        string? roman = null;
        IEnumerable<string> meanings;
        if (word.Kanji is { } kanji)
        {
            if (kanji.OnReadings.Count + kanji.KunReadings.Count == 1 &&
                kanji.OnReadings.Concat(kanji.KunReadings).Single() is { Length: > 0 } kana &&
                kana.EnumerateRunes().All(WordScanHelpers.IsKana))
            {
                ruby = Furigana(word.Expression, kana);
                roman = DictionaryRomanizer.TryRomanizeReading(kana, "ja", allowStandaloneParticles: true);
            }
            else
            {
                static string Kana(IEnumerable<string> values) =>
                    string.Join("、<wbr>", values.Select(value => $"<span>{Html(value)}</span>"));
                if (kanji.OnReadings.Count > 0) readings.Add("On: " + Kana(kanji.OnReadings));
                if (kanji.KunReadings.Count > 0) readings.Add("Kun: " + Kana(kanji.KunReadings));
            }
            meanings = [string.Join(", ", kanji.Meanings)];
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(word.Reading) && word.Reading != word.Expression)
            {
                if (word.Expression.EnumerateRunes().Any(WordScanHelpers.IsCjkIdeograph)
                    && word.Reading.EnumerateRunes().All(WordScanHelpers.IsKana))
                    ruby = Furigana(word.Expression, word.Reading);
                else readings.Add(Html(word.Reading));
            }
            roman = DictionaryRomanizer.TryGetSecondaryRomanization(word.Expression, word.Reading, word.SourceLanguage);

            // A lookup can also contain other headwords or readings for the same search.
            meanings = word.Groups
                .Where(g => (string.IsNullOrEmpty(g.Expression) || g.Expression == word.Expression)
                    && (string.IsNullOrEmpty(g.Reading) || g.Reading == word.Reading))
                .SelectMany(g => g.Senses).Select(s => s.Gloss).Distinct().Take(3);
        }

        string source = word.PackId is { } id && PackUpgradePlanner.IsWiktionaryPackId(id)
            ? "Wiktionary" : DictionaryCardContentBuilder.CleanPackTitle(word.PackTitle);
        string title = TitleStyle;
        if (word.SourceLanguage == "ja" || word.Kanji is not null || ruby is not null)
            title += ";font-family:Hiragino Kaku Gothic Pro,Noto Sans JP,Noto Sans CJK JP,Meiryo,sans-serif";
        // Anki Basic repeats the front and adds a divider before the answer.
        string romanization = roman is null ? "" :
            $"<span style='text-align:left;margin-left:0.6em;font-size:0.43em;opacity:0.65'>({Html(roman)})</span>";
        string reading = string.Join("<br>", readings);
        string side = word.Kanji is not null && readings.Count > 0
            ? $"<span class='unfold-kana'>{reading}</span>" : romanization;
        string header =
            $"<div class='unfold-word' style='{title};padding-top:0.24em;display:grid;grid-template-columns:minmax(0,1fr) auto minmax(0,1fr);align-items:baseline'>" +
            $"<span style='grid-column:2'>{ruby ?? term}</span>{side}</div>";
        string subtitle = word.Kanji is null && readings.Count > 0
            ? $"<div style='font-size:0.85em;margin-bottom:0.55em'>{reading}</div>" : "";
        return header + "<div style='max-width:30em;margin:0.5em auto;font-size:clamp(18px,5vw,25px);line-height:1.45;overflow-wrap:anywhere'>" +
            subtitle + string.Join("<br>", meanings.Select(Html)) +
            $"<div style='margin-top:1.2em;font-size:0.6em;opacity:0.6'>{Html(source)}</div></div>";
    }
}
