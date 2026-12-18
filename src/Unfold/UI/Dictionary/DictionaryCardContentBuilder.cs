using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using Unfold.Dictionary;
using Unfold.UI.Views;

namespace Unfold.UI.Dictionary;

internal sealed record DictionaryPackOption(
    string PackId,
    string Label,
    string Tooltip,
    string FooterSummary,
    IReadOnlyList<DictionaryTermMatch> Entries,
    DictionaryPackMatch? PackMatch);

// Callers pass null while the romanization setting is off, so disabled cards never reach DictionaryRomanizer.
internal readonly record struct RomanizationSource(string? Language);

internal static class DictionaryCardContentBuilder
{
    private const string Separator = " · ";

    // Kanji packs carry no source language, and On and Kun readings are Japanese by definition.
    public const string KanjiReadingLanguage = "ja";

    // Marks rendered elements that are layout decoration, not dictionary text, so hover lookups skip them.
    public static readonly object NonContentTag = new();

    public static IReadOnlyList<DictionaryPackOption> BuildPackOptions(
        IReadOnlyList<DictionaryTermMatch> surfaceMatches,
        IReadOnlyDictionary<string, DictionaryPackMatch>? packs = null)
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
            DictionaryPackMatch? packMatch = null;
            packs?.TryGetValue(packId, out packMatch);

            string label = rawLabels[i].Label;
            if (rawLabels[i].IsLangPair && langPairCounts[label] > 1)
            {
                string cleanedTitle = CleanPackTitle(first.PackTitle);
                if (cleanedTitle.Length > 0) label = cleanedTitle;
            }

            string title = !string.IsNullOrWhiteSpace(packMatch?.PackTitle) ? packMatch.PackTitle : first.PackTitle;
            string attribution = !string.IsNullOrWhiteSpace(packMatch?.PackAttribution) ? packMatch.PackAttribution : first.PackAttribution;
            string tooltip = FormatPackTooltip(title, packMatch?.Author, attribution, packMatch?.SourceHomeUrl);
            string footerSummary = FormatPackFooter(packId, label, title, packMatch?.Author, attribution);
            options.Add(new DictionaryPackOption(packId, label, tooltip, footerSummary, entries, packMatch));
        }

        return options;
    }

    public static void RenderPackView(
        Panel container,
        FormattedPackView view,
        bool isExpanded,
        string cardExpression,
        string cardReading,
        RomanizationSource? romanization,
        Action? onToggleExpand,
        ResourceDictionary resources)
    {
        RenderGroups(container, isExpanded ? view.AllGroups : view.CompactGroups,
            cardExpression, cardReading, romanization, resources);
        if (view.RemainingSenseCount > 0 && onToggleExpand is not null)
        {
            container.Children.Add(CreateExpandToggleButton(isExpanded, view.RemainingSenseCount, onToggleExpand));
        }
    }

    private static void RenderGroups(Panel container, IReadOnlyList<FormattedSenseGroup> groups,
        string cardExpression, string cardReading, RomanizationSource? romanization, ResourceDictionary resources)
    {
        container.Children.Clear();
        string? lastHeaderExpr = null;
        string? lastHeaderRead = null;

        for (int i = 0; i < groups.Count; i++)
        {
            FormattedSenseGroup group = groups[i];
            var body = new StackPanel();

            string expr = group.Expression ?? string.Empty;
            string read = group.Reading ?? string.Empty;
            if (NeedsGroupHeader(expr, read, cardExpression, cardReading))
            {
                if (!string.Equals(expr, lastHeaderExpr, StringComparison.Ordinal)
                    || !string.Equals(read, lastHeaderRead, StringComparison.Ordinal))
                {
                    body.Children.Add(CreateEntryHeader(expr, read, romanization, resources));
                    lastHeaderExpr = expr;
                    lastHeaderRead = read;
                }
            }
            else
            {
                lastHeaderExpr = null;
                lastHeaderRead = null;
            }

            bool hasHeading = !string.IsNullOrWhiteSpace(group.Heading);
            if (hasHeading)
            {
                var heading = new DockPanel { Tag = NonContentTag, Margin = new Thickness(0, 0, 0, 4) };
                heading.Children.Add(new TextBlock
                {
                    Style = LocalStyle(resources, "SenseHeadingTextStyle"),
                    Text = group.Heading
                });
                var line = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Center };
                line.SetResourceReference(Border.BackgroundProperty, "BorderSubtleBrush");
                heading.Children.Add(line);
                body.Children.Add(heading);
            }

            for (int g = 0; g < group.Senses.Count; g++)
            {
                body.Children.Add(CreateSenseRow(g + 1, group.Senses[g], resources));
            }

            var wrapper = new Border { Child = body };
            if (i > 0)
            {
                if (hasHeading) wrapper.Margin = new Thickness(0, 10, 0, 0);
                else wrapper.Style = LocalStyle(resources, "EntryDividerStyle");
            }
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
        SourceLinks.SetText(fallbackText, single.FooterSummary);
        fallbackText.ToolTip = single.Tooltip;
        fallbackText.Visibility = Visibility.Visible;
    }

    public static void FillReadingRow(
        UIElement row, Panel chips, string[] readings, RomanizationSource? romanization, ResourceDictionary resources)
    {
        chips.Children.Clear();
        foreach (string reading in readings)
        {
            Border chip = CreateChip(reading, "ReadingChipTextStyle", resources);
            chip.Padding = new Thickness(8, 3, 8, 3);
            if (romanization is { } source
                && DictionaryRomanizer.TryRomanizeReading(reading, source.Language, allowStandaloneParticles: true) is string roman)
            {
                TextBlock romanText = CreateRomanizationText("  " + roman);
                romanText.SetResourceReference(TextBlock.FontSizeProperty, "HeadingFontSize");
                romanText.VerticalAlignment = VerticalAlignment.Center;
                UIElement readingText = chip.Child;
                var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                chip.Child = content;
                content.Children.Add(readingText);
                content.Children.Add(romanText);
            }

            chips.Children.Add(chip);
        }

        row.Visibility = readings.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public static Border CreateChip(string text, string textStyleKey, ResourceDictionary resources) => new()
    {
        Style = LocalStyle(resources, "ChipStyle"),
        Child = new CardText { Style = LocalStyle(resources, textStyleKey), Text = text }
    };

    public static ToggleButton CreatePill(string label, bool isActive, Action select, ResourceDictionary resources)
    {
        var pill = new ToggleButton
        {
            Style = LocalStyle(resources, "CandidatePillStyle"),
            Content = label,
            IsChecked = isActive
        };
        CardText.ApplyRendering(pill, label);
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

    public static string FormatKanjiFooter(string? packId, string title, string attribution) =>
        DictionaryPackCatalog.FindStarterPack(packId)?.FooterLabel ?? (string.IsNullOrWhiteSpace(attribution) ? title : title + Separator + attribution);

    internal static string FormatPackFooter(string? packId, string label, string title, string? author, string? attribution)
    {
        if (packId is not null && PackUpgradePlanner.IsWiktionaryPackId(packId))
            return $"{label}{Separator}[Wiktionary]({DictionaryPackCatalog.WiktionaryUrl})";
        if (DictionaryPackCatalog.FindStarterPack(packId)?.FooterLabel is string shortName) return shortName;

        string? detail = !string.IsNullOrWhiteSpace(attribution) ? attribution.Trim()
            : !string.IsNullOrWhiteSpace(author) ? author.Trim() : CleanPackTitle(title);
        if (string.IsNullOrWhiteSpace(detail) || string.Equals(detail, label, StringComparison.OrdinalIgnoreCase)) return label;
        return string.IsNullOrWhiteSpace(label) ? detail : label + Separator + detail;
    }

    internal static string FormatPackTooltip(string title, string? author, string? attribution, string? sourceHomeUrl)
    {
        var parts = new List<string>(3);
        string cleanTitle = title.Trim();
        if (cleanTitle.Length > 0) parts.Add(cleanTitle);

        string cleanAuthor = author?.Trim() ?? string.Empty;
        string cleanAttribution = attribution?.Trim() ?? string.Empty;
        if (cleanAuthor.Length > 0
            && !cleanTitle.Contains(cleanAuthor, StringComparison.OrdinalIgnoreCase)
            && !cleanAttribution.Contains(cleanAuthor, StringComparison.OrdinalIgnoreCase))
        {
            parts.Add(cleanAuthor);
        }

        if (cleanAttribution.Length > 0
            && !string.Equals(cleanAttribution, cleanTitle, StringComparison.OrdinalIgnoreCase))
        {
            parts.Add(cleanAttribution);
        }

        string header = string.Join(Separator, parts);
        string cleanUrl = sourceHomeUrl?.Trim() ?? string.Empty;
        if (cleanUrl.Length == 0) return header;
        return header.Length > 0 ? header + "\n" + cleanUrl : cleanUrl;
    }

    private static bool NeedsGroupHeader(string expression, string reading, string cardExpression, string cardReading) =>
        (expression.Length > 0 && !string.Equals(expression, cardExpression, StringComparison.Ordinal))
        || (IsDistinctReading(expression.Length > 0 ? expression : cardExpression, reading)
            && !string.Equals(reading, cardReading, StringComparison.Ordinal));

    private static TextBlock CreateEntryHeader(
        string expression, string reading, RomanizationSource? romanization, ResourceDictionary resources)
    {
        var header = new TextBlock { Style = LocalStyle(resources, "EntryHeaderTextStyle") };
        CardText.ApplyRendering(header, expression + reading);
        header.SetResourceReference(TextBlock.LineHeightProperty, "ReadingLineHeight");
        if (expression.Length > 0) header.Inlines.Add(new Run(expression));
        if (IsDistinctReading(expression, reading))
        {
            var readingRun = new Run(expression.Length > 0 ? " " + reading : reading) { FontWeight = FontWeights.Normal };
            readingRun.SetResourceReference(TextElement.ForegroundProperty, "AccentTermBrush");
            readingRun.SetResourceReference(TextElement.FontSizeProperty, "ReadingFontSize");
            header.Inlines.Add(readingRun);
        }

        if (romanization is { } source
            && DictionaryRomanizer.TryGetSecondaryRomanization(expression, reading, source.Language) is string roman)
        {
            header.Inlines.Add(new InlineUIContainer(CreateRomanizationText($" ({roman})")));
        }

        return header;
    }

    // Romanization is excluded from nested lookups.
    private static TextBlock CreateRomanizationText(string text)
    {
        var block = new TextBlock { Text = text, FontWeight = FontWeights.Normal, Tag = NonContentTag };
        block.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        return block;
    }

    private static Grid CreateSenseRow(int number, FormattedSense sense, ResourceDictionary resources)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.Children.Add(new TextBlock
        {
            Style = LocalStyle(resources, "GlossNumberTextStyle"),
            Text = $"{number}.",
            Tag = NonContentTag
        });

        var glossText = new CardText { Style = LocalStyle(resources, "GlossTextStyle") };
        SourceLinks.SetText(glossText, sense.Gloss);
        if (sense.Warnings.Count == 0)
        {
            Grid.SetColumn(glossText, 1);
            row.Children.Add(glossText);
            return row;
        }

        var content = new StackPanel();
        content.Children.Add(glossText);
        content.Children.Add(CreateWarningRow(sense.Warnings, resources));
        Grid.SetColumn(content, 1);
        row.Children.Add(content);
        return row;
    }

    private static WrapPanel CreateWarningRow(IReadOnlyList<string> warnings, ResourceDictionary resources)
    {
        var row = new WrapPanel { Style = LocalStyle(resources, "WarningRowStyle"), Tag = NonContentTag };
        foreach (string warning in warnings)
        {
            Border chip = CreateChip(warning, "WarningChipTextStyle", resources);
            chip.Tag = NonContentTag;
            row.Children.Add(chip);
        }

        return row;
    }

    private static Button CreateExpandToggleButton(bool isExpanded, int remainingCount, Action onToggleExpand)
    {
        var button = new Button
        {
            Content = isExpanded ? "Show less" : $"Show more (+{remainingCount})",
            Margin = new Thickness(0, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Cursor = Cursors.Hand,
            Focusable = true,
            Tag = NonContentTag
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "CompactButtonStyle");
        button.SetResourceReference(Control.FontSizeProperty, "HeadingFontSize");
        button.Click += (_, _) => onToggleExpand();
        return button;
    }

    internal static string CleanPackTitle(string title)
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
