using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using Unfold.Dictionary;

namespace Unfold.UI.Dictionary;

internal sealed record DictionaryPackOption(
    string PackId,
    string Label,
    string Tooltip,
    IReadOnlyList<DictionaryTermMatch> Entries);

internal static class DictionaryCardContentBuilder
{
    private const int MaxEntriesPerPack = 6;
    private const int MaxGlossesPerEntry = 10;
    private const int MaxTagsPerEntry = 5;
    private const string Separator = " · ";

    public static IReadOnlyList<DictionaryPackOption> BuildPackOptions(IReadOnlyList<DictionaryTermMatch> surfaceMatches)
    {
        var order = new List<string>();
        var grouped = new Dictionary<string, List<DictionaryTermMatch>>(StringComparer.Ordinal);
        foreach (DictionaryTermMatch match in surfaceMatches)
        {
            if (!grouped.TryGetValue(match.PackId, out List<DictionaryTermMatch>? list))
            {
                list = new List<DictionaryTermMatch>();
                grouped[match.PackId] = list;
                order.Add(match.PackId);
            }

            list.Add(match);
        }

        var langPairCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var rawLabels = new (string Label, bool IsLangPair)[order.Count];
        for (int i = 0; i < order.Count; i++)
        {
            DictionaryTermMatch first = grouped[order[i]][0];
            if (!string.IsNullOrWhiteSpace(first.PackSourceLanguage) && !string.IsNullOrWhiteSpace(first.PackTargetLanguage))
            {
                string pair = $"{first.PackSourceLanguage.Trim().ToUpperInvariant()} → {first.PackTargetLanguage.Trim().ToUpperInvariant()}";
                rawLabels[i] = (pair, true);
                langPairCounts[pair] = langPairCounts.GetValueOrDefault(pair) + 1;
            }
            else
            {
                rawLabels[i] = (CleanPackTitle(first.PackTitle), false);
            }
        }

        var options = new List<DictionaryPackOption>(order.Count);
        for (int i = 0; i < order.Count; i++)
        {
            string packId = order[i];
            List<DictionaryTermMatch> entries = grouped[packId];
            DictionaryTermMatch first = entries[0];

            string label = rawLabels[i].Label;
            if (rawLabels[i].IsLangPair && langPairCounts[label] > 1)
            {
                string cleanedTitle = CleanPackTitle(first.PackTitle);
                if (cleanedTitle.Length > 0) label = cleanedTitle;
            }

            string tooltip = FormatKanjiFooter(first.PackTitle, first.PackAttribution);
            options.Add(new DictionaryPackOption(packId, label, tooltip, entries));
        }

        return options;
    }

    public static void RenderEntries(
        Panel container,
        IReadOnlyList<DictionaryTermMatch> entries,
        string cardExpression,
        string cardReading,
        ResourceDictionary resources)
    {
        container.Children.Clear();
        int entryCount = Math.Min(entries.Count, MaxEntriesPerPack);
        for (int i = 0; i < entryCount; i++)
        {
            DictionaryTermMatch entry = entries[i];
            var body = new StackPanel();
            if (NeedsEntryHeader(entry, cardExpression, cardReading))
            {
                body.Children.Add(CreateEntryHeader(entry, resources));
            }

            if (entry.Tags.Count > 0)
            {
                body.Children.Add(CreateTagRow(entry.Tags, resources));
            }

            int glossCount = Math.Min(entry.Glosses.Count, MaxGlossesPerEntry);
            for (int g = 0; g < glossCount; g++)
            {
                body.Children.Add(CreateGlossRow(g + 1, entry.Glosses[g], resources));
            }

            var wrapper = new Border { Child = body };
            if (i > 0) wrapper.Style = LocalStyle(resources, "EntryDividerStyle");
            container.Children.Add(wrapper);
        }
    }

    public static void RenderFooterPacks(
        Panel packsPanel,
        TextBlock fallbackText,
        IReadOnlyList<DictionaryPackOption> packs,
        string activePackId,
        Action<string> onSelectPack,
        ResourceDictionary resources)
    {
        packsPanel.Children.Clear();
        if (packs.Count == 0)
        {
            packsPanel.Visibility = Visibility.Collapsed;
            fallbackText.Visibility = Visibility.Collapsed;
            return;
        }

        if (packs.Count > 1)
        {
            fallbackText.Visibility = Visibility.Collapsed;
            Style pillStyle = LocalStyle(resources, "PackSwitcherPillStyle");
            foreach (DictionaryPackOption pack in packs)
            {
                bool isActive = string.Equals(pack.PackId, activePackId, StringComparison.Ordinal);
                var pill = new ToggleButton
                {
                    Style = pillStyle,
                    Content = pack.Label,
                    IsChecked = isActive,
                    ToolTip = pack.Tooltip,
                    Cursor = Cursors.Hand
                };
                pill.Click += (_, _) =>
                {
                    if (isActive)
                    {
                        pill.IsChecked = true;
                        return;
                    }

                    onSelectPack(pack.PackId);
                };
                packsPanel.Children.Add(pill);
            }

            packsPanel.Visibility = Visibility.Visible;
            return;
        }

        packsPanel.Visibility = Visibility.Collapsed;
        DictionaryPackOption single = packs[0];
        DictionaryTermMatch first = single.Entries[0];
        string shortAttribution = !string.IsNullOrWhiteSpace(first.PackAttribution)
            ? first.PackAttribution.Trim()
            : CleanPackTitle(first.PackTitle);
        fallbackText.Text = shortAttribution.Length > 0 && !string.Equals(shortAttribution, single.Label, StringComparison.Ordinal)
            ? single.Label + Separator + shortAttribution
            : single.Label;
        fallbackText.ToolTip = single.Tooltip;
        fallbackText.Visibility = Visibility.Visible;
    }

    public static void FillReadingRow(UIElement row, Panel chips, string[] readings, ResourceDictionary resources)
    {
        chips.Children.Clear();
        foreach (string reading in readings)
        {
            chips.Children.Add(CreateChip(reading, "ReadingChipTextStyle", resources));
        }

        row.Visibility = readings.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public static Border CreateChip(string text, string textStyleKey, ResourceDictionary resources) => new()
    {
        Style = LocalStyle(resources, "ChipStyle"),
        Child = new TextBlock { Style = LocalStyle(resources, textStyleKey), Text = text }
    };

    public static ToggleButton CreatePill(string label, bool isActive, Action select, ResourceDictionary resources)
    {
        var pill = new ToggleButton
        {
            Style = LocalStyle(resources, "CandidatePillStyle"),
            Content = label,
            IsChecked = isActive
        };
        pill.Click += (_, _) =>
        {
            if (isActive)
            {
                pill.IsChecked = true;
                return;
            }

            select();
        };
        return pill;
    }

    public static bool IsDistinctReading(string expression, string reading) =>
        reading.Length > 0 && !string.Equals(reading, expression, StringComparison.Ordinal);

    public static string FormatKanjiFooter(string title, string attribution) =>
        string.IsNullOrWhiteSpace(attribution) ? title : title + Separator + attribution;

    private static bool NeedsEntryHeader(DictionaryTermMatch entry, string cardExpression, string cardReading) =>
        !string.Equals(entry.Expression, cardExpression, StringComparison.Ordinal)
        || (IsDistinctReading(entry.Expression, entry.Reading)
            && !string.Equals(entry.Reading, cardReading, StringComparison.Ordinal));

    private static TextBlock CreateEntryHeader(DictionaryTermMatch entry, ResourceDictionary resources)
    {
        var header = new TextBlock { Style = LocalStyle(resources, "EntryHeaderTextStyle") };
        header.Inlines.Add(new Run(entry.Expression));
        if (!IsDistinctReading(entry.Expression, entry.Reading)) return header;

        var reading = new Run(" " + entry.Reading) { FontWeight = FontWeights.Normal };
        reading.SetResourceReference(TextElement.ForegroundProperty, "AccentTermBrush");
        header.Inlines.Add(reading);
        return header;
    }

    private static WrapPanel CreateTagRow(IReadOnlyList<string> tags, ResourceDictionary resources)
    {
        var row = new WrapPanel { Style = LocalStyle(resources, "TagRowStyle") };
        foreach (string tag in tags.Take(MaxTagsPerEntry))
        {
            row.Children.Add(CreateChip(tag, "TagChipTextStyle", resources));
        }

        return row;
    }

    private static Grid CreateGlossRow(int number, string gloss, ResourceDictionary resources)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        var glossText = new TextBlock { Style = LocalStyle(resources, "GlossTextStyle"), Text = gloss };
        Grid.SetColumn(glossText, 1);
        row.Children.Add(new TextBlock { Style = LocalStyle(resources, "GlossNumberTextStyle"), Text = $"{number}." });
        row.Children.Add(glossText);
        return row;
    }

    private static string CleanPackTitle(string title)
    {
        string trimmed = title.Trim();
        while (trimmed.EndsWith(']'))
        {
            int open = trimmed.LastIndexOf('[');
            if (open <= 0) break;
            trimmed = trimmed[..open].TrimEnd();
        }

        return trimmed;
    }

    private static Style LocalStyle(ResourceDictionary resources, string key) => (Style)resources[key];
}
