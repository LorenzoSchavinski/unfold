using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Unfold.Dictionary;
using Unfold.Models;
using Unfold.UI.Views;

namespace Unfold.UI.Dictionary;

public static class DictionaryCardSnapshotHelper
{
    private const int MaxSnippetChars = 140;
    private const int CompactTargetSenses = 4;
    private const int CompactMaxSenses = 5;

    // primary is the entry the card displays for the active surface and pack, so the saved inflection matches what the user saw.
    public static WordUpsertRequest BuildWordRequest(
        WordCollectionKind collection,
        string query,
        string expression,
        string? reading,
        DictionaryPackMatch? pack,
        FormattedPackView view,
        DictionaryTermMatch primary,
        DictionaryKanjiMatch? kanjiTab,
        CaptureContext? capture)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(primary);
        string expr = !string.IsNullOrWhiteSpace(expression) ? expression.Trim() : query.Trim();
        string cleanQuery = !string.IsNullOrWhiteSpace(query) ? query.Trim() : expr;
        string? read = Opt(reading);
        string packTitle = Opt(pack?.PackTitle ?? primary.PackTitle) ?? string.Empty;
        IReadOnlyList<string>? reasons = primary.InflectionReasons.Count > 0 ? primary.InflectionReasons.ToArray() : null;

        var groups = new SavedDictionaryGroup[view.AllGroups.Count];
        for (int i = 0; i < view.AllGroups.Count; i++)
        {
            FormattedSenseGroup g = view.AllGroups[i];
            var senses = new SavedDictionarySense[g.Senses.Count];
            for (int j = 0; j < g.Senses.Count; j++)
            {
                FormattedSense s = g.Senses[j];
                senses[j] = new SavedDictionarySense(s.Gloss, s.Warnings.Count == 0 ? Array.Empty<string>() : s.Warnings.ToArray());
            }
            groups[i] = new SavedDictionaryGroup(g.Expression, g.Reading, g.Heading, senses);
        }

        string? sourceApp = Opt(capture?.SourceAppTitle);
        var payload = new DictionarySnapshotPayload(
            cleanQuery, expr, read,
            Opt(pack?.PackId ?? primary.PackId), packTitle,
            Opt(pack?.PackSourceLanguage ?? primary.PackSourceLanguage),
            Opt(pack?.PackTargetLanguage ?? primary.PackTargetLanguage),
            Opt(pack?.Author), Opt(pack?.PackAttribution ?? primary.PackAttribution), Opt(pack?.SourceHomeUrl),
            reasons is not null ? Opt(primary.MatchedSurface) : null, reasons,
            groups, null, ContextLine(capture), sourceApp, kanjiTab is null ? null : SnapshotKanji(kanjiTab));

        return new WordUpsertRequest(
            UnfoldMode.Dictionary, collection, expr, read,
            WordTopic(groups, packTitle), WordSnippet(groups), sourceApp, new WordRecordPayload(Dictionary: payload));
    }

    public static WordUpsertRequest BuildKanjiRequest(
        WordCollectionKind collection,
        DictionaryKanjiMatch kanji,
        CaptureContext? capture)
    {
        ArgumentNullException.ThrowIfNull(kanji);
        DictionaryKanjiEntry e = kanji.Entry;
        string? attr = Opt(kanji.PackAttribution);
        var saved = SnapshotKanji(kanji);
        string? read = e.Onyomi.Length > 0 ? Opt(e.Onyomi[0]) : (e.Kunyomi.Length > 0 ? Opt(e.Kunyomi[0]) : null);
        string? sourceApp = Opt(capture?.SourceAppTitle);

        var payload = new DictionarySnapshotPayload(
            e.Character, e.Character, read, Opt(kanji.PackId), kanji.PackTitle,
            null, null, null, attr, null, null, null,
            Array.Empty<SavedDictionaryGroup>(), saved, ContextLine(capture), sourceApp);

        return new WordUpsertRequest(
            UnfoldMode.Dictionary, collection, e.Character, read,
            Opt(kanji.PackTitle) ?? "Kanji", TrimSnippet(string.Join(", ", e.Meanings)),
            sourceApp, new WordRecordPayload(Dictionary: payload));
    }

    public static WordUpsertRequest BuildFromSnapshot(
        WordCollectionKind collection,
        DictionarySnapshotPayload payload,
        CaptureContext? capture)
    {
        ArgumentNullException.ThrowIfNull(payload);
        string? sourceApp = payload.SourceAppTitle ?? Opt(capture?.SourceAppTitle);
        if (payload.Kanji is { } k)
        {
            return new WordUpsertRequest(
                UnfoldMode.Dictionary, collection, k.Character, payload.Reading,
                Opt(k.PackTitle) ?? "Kanji", TrimSnippet(string.Join(", ", k.Meanings)),
                sourceApp, new WordRecordPayload(Dictionary: payload));
        }

        string term = !string.IsNullOrWhiteSpace(payload.Expression) ? payload.Expression.Trim() : payload.Query.Trim();
        return new WordUpsertRequest(
            UnfoldMode.Dictionary, collection, term, payload.Reading,
            WordTopic(payload.Groups, payload.PackTitle), WordSnippet(payload.Groups),
            sourceApp, new WordRecordPayload(Dictionary: payload));
    }

    public static FormattedPackView HydrateFormattedView(
        DictionarySnapshotPayload payload,
        int compactTarget = CompactTargetSenses,
        int compactMax = CompactMaxSenses)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return DictionaryDefinitions.Format(DictionaryDefinitions.FromSnapshot(payload),
            payload.Expression, payload.Reading, compactTarget, compactMax);
    }

    internal static SavedKanjiSnapshot SnapshotKanji(DictionaryKanjiMatch match)
    {
        DictionaryKanjiEntry e = match.Entry;
        return new(e.Character, e.Meanings.ToArray(), e.Onyomi.ToArray(), e.Kunyomi.ToArray(),
            e.Strokes, e.Grade, e.Frequency, match.PackTitle, Opt(match.PackAttribution), e.Tags.ToArray(), Opt(match.PackId));
    }

    public static DictionaryKanjiMatch HydrateKanjiMatch(SavedKanjiSnapshot kanji)
    {
        ArgumentNullException.ThrowIfNull(kanji);
        var entry = new DictionaryKanjiEntry(
            kanji.Character, kanji.OnReadings.ToArray(), kanji.KunReadings.ToArray(), kanji.Meanings.ToArray(),
            kanji.Tags?.ToArray() ?? Array.Empty<string>(), kanji.StrokeCount, kanji.Grade, kanji.FrequencyRank);
        return new DictionaryKanjiMatch(entry, kanji.PackId ?? string.Empty, kanji.PackTitle, kanji.Attribution ?? string.Empty);
    }

    internal static (string Text, string Tooltip) FormatOfflineFooter(DictionarySnapshotPayload p)
    {
        string label = !string.IsNullOrWhiteSpace(p.SourceLanguage) && !string.IsNullOrWhiteSpace(p.TargetLanguage)
            ? $"{p.SourceLanguage.Trim().ToUpperInvariant()} → {p.TargetLanguage.Trim().ToUpperInvariant()}"
            : DictionaryCardContentBuilder.CleanPackTitle(p.PackTitle);
        string footer = DictionaryCardContentBuilder.FormatPackFooter(p.PackId, label, p.PackTitle, p.Author, p.Attribution);
        string tooltip = DictionaryCardContentBuilder.FormatPackTooltip(p.PackTitle, p.Author, p.Attribution, p.SourceHomeUrl);
        return (footer, tooltip.Length > 0 ? tooltip : footer);
    }

    internal static void ApplyAppearance(DictionaryCardWindow w, AppearanceSettings appearance)
    {
        AppearanceSettings c = appearance.Sanitize();
        w.Width = c.PopupWidth;
        w.MaxWidth = c.PopupWidth + 24.0;
        w.FontFamily = ThemeApplicator.CreateFontFamily(c.FontFamily);

        CardTypography.BindTitle(w.HeadwordText, c, setLineHeight: true);
        CardTypography.BindTitle(w.KanjiGlyphText, c, setLineHeight: true);
        ApplyTypography(w.Resources, c);
    }

    internal static void ApplyTypography(ResourceDictionary resources, AppearanceSettings c)
    {
        // Word and kanji tabs share one heading size. Readings stay large enough that
        // dakuten, handakuten and other diacritics (ぶ vs ぷ) remain distinct.
        double body = c.PopupFontSize, read = Math.Max(15.5, body + 2.0);
        resources["BodyFontSize"] = body;
        resources["BodyLineHeight"] = Math.Round(body * 1.48);
        resources["BodyFontWeight"] = ThemeApplicator.ParseFontWeight(c.PopupFontWeight);
        resources["ReadingFontSize"] = read;
        resources["ReadingLineHeight"] = Math.Round(read * 1.45);
        resources["ReadingChipFontSize"] = Math.Max(15.0, body + 1.5);
        resources["CandidatePillFontSize"] = Math.Max(12.5, body - 1.0);
        resources["HeadingFontSize"] = Math.Max(11.5, body - 2.0);
        resources["WarningChipFontSize"] = Math.Max(10.5, body - 2.5);
    }

    internal static void ApplySavedButtonState(Button b, bool isSaved)
    {
        b.Content = isSaved ? "Saved ✓" : "Save";
        b.ToolTip = isSaved ? "Saved · Click to remove" : "Save this entry";
        b.SetResourceReference(Control.ForegroundProperty, isSaved ? "AccentTermBrush" : "TextPrimaryBrush");
    }

    internal static void FillKanjiStats(Panel statsPanel, DictionaryKanjiEntry entry, ResourceDictionary res)
    {
        statsPanel.Children.Clear();
        if (entry.Strokes is int s) statsPanel.Children.Add(DictionaryCardContentBuilder.CreateChip($"Strokes {s}", "StatChipTextStyle", res));
        if (entry.Grade is int g) statsPanel.Children.Add(DictionaryCardContentBuilder.CreateChip($"Grade {g}", "StatChipTextStyle", res));
        if (entry.Frequency is int f) statsPanel.Children.Add(DictionaryCardContentBuilder.CreateChip($"Freq #{f}", "StatChipTextStyle", res));
        statsPanel.Visibility = statsPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal static void RenderHeadword(TextBlock headwordText, TextBlock readingText, string expr, string read)
    {
        headwordText.Text = expr;
        bool show = DictionaryCardContentBuilder.IsDistinctReading(expr, read);
        readingText.Text = show ? read : string.Empty;
        readingText.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    // A secondary aid only: hidden when it would repeat the headword or the reading already shown.
    internal static void RenderRomanization(
        TextBlock romanizationText, TextBlock readingText, string expr, string read, RomanizationSource? source)
    {
        string? roman = source is { } s ? DictionaryRomanizer.TryGetSecondaryRomanization(expr, read, s.Language, s.HeadTags) : null;
        string shown = roman is null || string.Equals(roman, readingText.Text, StringComparison.OrdinalIgnoreCase)
            || string.Equals(roman, expr, StringComparison.OrdinalIgnoreCase) ? string.Empty : roman;
        romanizationText.Text = shown;
        romanizationText.Visibility = shown.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string? WordTopic(IReadOnlyList<SavedDictionaryGroup> groups, string packTitle)
    {
        for (int i = 0; i < groups.Count; i++) if (Opt(groups[i].Heading) is string h) return h;
        return Opt(packTitle);
    }

    private static string WordSnippet(IReadOnlyList<SavedDictionaryGroup> groups)
    {
        for (int i = 0; i < groups.Count; i++)
            if (groups[i].Senses.Count > 0 && !string.IsNullOrWhiteSpace(groups[i].Senses[0].Gloss))
                return TrimSnippet(groups[i].Senses[0].Gloss);
        return string.Empty;
    }

    private static string TrimSnippet(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string clean = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length <= MaxSnippetChars ? clean : clean[..(MaxSnippetChars - 1)].TrimEnd() + "…";
    }

    private static string? ContextLine(CaptureContext? c) => Opt(c?.CursorSpan?.LineText) ?? Opt(c?.SurroundingParagraph);

    private static string? Opt(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
}
