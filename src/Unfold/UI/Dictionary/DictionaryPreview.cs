using System.Collections.Generic;
using System.Windows;
using Unfold.Models;

namespace Unfold.UI.Dictionary;

internal static class DictionaryPreview
{
    internal static string? Render(in PreviewElements elements, WordRecordHeader header,
        DictionarySnapshotPayload dict, string expression, AppearanceSettings? appearance)
    {
        string? reading = !string.IsNullOrWhiteSpace(dict.Reading) && dict.Reading != expression ? dict.Reading : null;
        var groups = DictionaryDefinitions.FromSnapshot(dict, limit: 4);
        if (groups.Count == 0)
        {
            elements.SummaryText.Text = dict.Kanji is { } kanji ? FormatKanjiLine(kanji)
                : !string.IsNullOrWhiteSpace(header.Snippet) ? header.Snippet : "No meanings recorded.";
            return reading ?? header.Topic;
        }

        var entries = elements.DictionaryEntries;
        DictionaryCardSnapshotHelper.ApplyTypography(entries.Resources, appearance ?? new AppearanceSettings());
        DictionaryCardContentBuilder.RenderGroups(entries, groups, expression, dict.Reading ?? string.Empty,
            null, entries.Resources);
        elements.SummaryText.Visibility = Visibility.Collapsed;
        entries.Visibility = Visibility.Visible;
        return reading;
    }

    internal static string FormatKanjiLine(SavedKanjiSnapshot kanji)
    {
        var parts = new List<string>(3);
        if (kanji.Meanings.Count > 0) parts.Add(string.Join(", ", kanji.Meanings));
        if (kanji.OnReadings.Count > 0) parts.Add($"On: {string.Join(" / ", kanji.OnReadings)}");
        if (kanji.KunReadings.Count > 0) parts.Add($"Kun: {string.Join(" / ", kanji.KunReadings)}");
        return parts.Count > 0 ? string.Join("\n", parts) : kanji.Character;
    }
}
