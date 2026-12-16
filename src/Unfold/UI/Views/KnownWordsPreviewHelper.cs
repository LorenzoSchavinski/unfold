using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Unfold.UI.Dictionary;
using Unfold.UI.Views;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Unfold.Capture;
using Unfold.Models;
using Unfold.Storage;

namespace Unfold.UI;

internal sealed record WordRow(
    WordRecordHeader Header, string DisplayTerm, string Reading, Visibility ReadingVisibility,
    string Topic, Visibility TopicVisibility, string TimestampText, string ActionLabel, string ActionToolTip,
    bool IsSaved, bool HasSavedChat, Visibility ChatButtonVisibility, Visibility RemoveRecentVisibility)
{
    public string ListTerm { get; } = ShortenTitle(DisplayTerm);

    public double TermFontSize => CardTypography.ListSize(ListTerm, 13);
    public double ReadingFontSize => CardTypography.ListSize(Reading, 11.5);

    private static string ShortenTitle(string term)
    {
        const int limit = 23;
        var text = new StringInfo(term);
        if (text.LengthInTextElements <= limit) return term;

        string prefix = text.SubstringByTextElements(0, limit);
        int boundary = prefix.LastIndexOf(' ');
        if (boundary > 0 && !char.IsWhiteSpace(term[prefix.Length]))
            prefix = prefix[..boundary];
        return prefix.TrimEnd().TrimEnd('.') + "\u2026";
    }
}

internal static class KnownWordsPreviewHelper
{
    public static string ModeLabel(UnfoldMode mode) => mode == UnfoldMode.Dictionary ? "Dictionary" : "Explain";

    public static string SearchPlaceholder(UnfoldMode mode, WordCollectionKind collection)
        => $"Search {(collection == WordCollectionKind.Recent ? "recent" : "saved")} {ModeLabel(mode).ToLowerInvariant()} words...";

    public static (string Title, string Subtitle) EmptyStateText(UnfoldMode mode, WordCollectionKind collection, bool hasRecords)
    {
        if (hasRecords) return ("No matching words", "Try a different search term.");
        string label = ModeLabel(mode).ToLowerInvariant();
        return collection == WordCollectionKind.Recent
            ? ($"No recent {label} lookups yet", "Words you look up appear here for quick review.")
            : ($"No saved {label} words yet", "Click Save on any popup card or recent word to keep it for offline review.");
    }

    public static (string Title, string Prompt, string Done) ClearCollectionText(UnfoldMode mode, WordCollectionKind collection)
    {
        string label = ModeLabel(mode);
        return collection == WordCollectionKind.Recent
            ? ("Clear recent history", $"Clear all recent {label} history? Saved words will not be affected.", $"Recent {label} history cleared.")
            : ("Remove all saved words", $"Remove all saved {label} words? Recent history will not be affected.", $"All saved {label} words removed.");
    }

    public static string ExpirationPrompt(int expiredCount)
        => $"Re-enabling 14-day expiration will remove {expiredCount} recent {(expiredCount == 1 ? "entry" : "entries")} older than 14 days "
            + "across Explain and Dictionary. Saved words are never expired.\n\nContinue?";

    public static string MissingSnapshotMessage(WordRecordHeader header) => header.HasPayload
        ? "Offline snapshot unavailable for this entry."
        : "Saved before offline snapshots were added. Look up again to save a full card.";

    public static List<WordRow> BuildRows(
        WordsStore wordsStore, UnfoldMode mode, WordCollectionKind collection, string query, ChatHistoryStore? chatHistoryStore)
    {
        IReadOnlyList<WordRecordHeader> headers = wordsStore.Query(mode, collection, query);
        if (mode == UnfoldMode.Dictionary)
            headers = headers.GroupBy(h => h.NormalizedTerm).SelectMany(group => group).ToArray();

        List<WordRow> rows = new(headers.Count);
        ChatPresenceSnapshot? chatPresence = mode == UnfoldMode.Explain ? chatHistoryStore?.GetChatPresenceSnapshot() : null;
        bool savedView = collection == WordCollectionKind.Saved;
        Visibility removeRecentVisibility = collection == WordCollectionKind.Recent ? Visibility.Visible : Visibility.Collapsed;

        for (int i = 0; i < headers.Count; i++)
        {
            WordRecordHeader header = headers[i];
            bool isSaved = savedView || wordsStore.HasMatchingSave(mode, header.DedupeKey);
            string actionLabel = savedView ? "Remove" : (isSaved ? "Saved \u2713" : "Save");
            string actionToolTip = isSaved ? "Remove from saved words" : "Save word for offline review";
            string reading = header.Reading ?? string.Empty;
            bool showReading = reading.Length > 0 && !string.Equals(reading, header.Term, StringComparison.Ordinal);
            string topic = header.Topic ?? string.Empty;
            string timestamp = FormatRelativeTime(header.LastSeenAtUtc);
            if (savedView) timestamp = "Saved " + timestamp;
            if (mode == UnfoldMode.Dictionary &&
                ((i > 0 && headers[i - 1].NormalizedTerm == header.NormalizedTerm) ||
                 (i + 1 < headers.Count && headers[i + 1].NormalizedTerm == header.NormalizedTerm)))
                timestamp = header.Snippet + " · " + timestamp;
            bool hasSavedChat = chatPresence?.HasChat(header.Term, topic) == true;

            rows.Add(new WordRow(
                header, header.Term, reading, showReading ? Visibility.Visible : Visibility.Collapsed,
                topic, topic.Length > 0 ? Visibility.Visible : Visibility.Collapsed, timestamp, actionLabel, actionToolTip,
                isSaved, hasSavedChat, hasSavedChat ? Visibility.Visible : Visibility.Collapsed, removeRecentVisibility));
        }

        return rows;
    }

    public static void LimitHeight(FrameworkElement frame, FrameworkElement target)
    {
        Point point = target.PointToScreen(new Point());
        var (area, _, scale) = NativeMethods.GetMonitorMetricsAtPoint((int)point.X, (int)point.Y);
        frame.MaxHeight = Math.Max(0, (area.Bottom - area.Top) / scale - frame.Margin.Top - frame.Margin.Bottom);
    }

    public static ScreenPoint ComputeCardAnchor(Popup? previewPopup, FrameworkElement? sourceElement, ItemsControl? itemsControl)
    {
        if (previewPopup is { IsOpen: true, Child: FrameworkElement { IsLoaded: true } previewChild } && PresentationSource.FromVisual(previewChild) is not null)
            return ToScreenPoint(previewChild.PointToScreen(new Point(0, 0)));

        if (sourceElement is not null && PresentationSource.FromVisual(sourceElement) is not null)
        {
            const double previewMarginDip = 10.0;
            return ToScreenPoint(sourceElement.PointToScreen(new Point(previewMarginDip, sourceElement.ActualHeight + 6.0 + previewMarginDip)));
        }

        if (itemsControl is not null)
        {
            if (itemsControl.Items.Count > 0 && itemsControl.ItemContainerGenerator.ContainerFromIndex(0) is FrameworkElement firstContainer
                && PresentationSource.FromVisual(firstContainer) is not null)
            {
                FrameworkElement target = VisualTreeHelper.GetChildrenCount(firstContainer) > 0 &&
                    VisualTreeHelper.GetChild(firstContainer, 0) is FrameworkElement firstRow &&
                    PresentationSource.FromVisual(firstRow) is not null ? firstRow : firstContainer;
                return ToScreenPoint(target.PointToScreen(new Point(0, target.ActualHeight + 6.0)));
            }

            if (PresentationSource.FromVisual(itemsControl) is not null)
                return ToScreenPoint(itemsControl.PointToScreen(new Point(0, 42.0)));
        }

        return NativeMethods.GetCursorPos(out NativeMethods.POINT cursor) ? new ScreenPoint(cursor.X, cursor.Y) : new ScreenPoint(200, 200);
    }

    private static ScreenPoint ToScreenPoint(Point pt) => new((int)Math.Round(pt.X), (int)Math.Round(pt.Y));

    public static bool IsInsideButton(DependencyObject? source, DependencyObject stopAt)
    {
        for (DependencyObject? current = source; current is not null && !ReferenceEquals(current, stopAt);)
        {
            if (current is ButtonBase) return true;
            current = (current is Visual or Visual3D ? VisualTreeHelper.GetParent(current) : null) ?? LogicalTreeHelper.GetParent(current);
        }
        return false;
    }

    // Focus on a row button is left alone; only a focused row container counts.
    public static bool HasRowKeyboardFocus(ListBox list) => list.IsKeyboardFocusWithin && Keyboard.FocusedElement is ListBoxItem;

    // Run at Loaded priority: containers exist only after layout.
    public static void FocusSelectedContainer(ListBox list)
    {
        if (list.SelectedItem is object selected && list.ItemContainerGenerator.ContainerFromItem(selected) is ListBoxItem item) item.Focus();
    }

    public static MessageBoxResult Confirm(Window? owner, string message, string title) => owner is not null
        ? MessageBox.Show(owner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning) : MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning);

    public static void ShowPreview(Decorator host, WordRow row, WordRecordPayload? payload,
        AppSettings settings, WordsStore words)
    {
        if (row.Header.Mode == UnfoldMode.Dictionary && payload?.Dictionary is { } dictionary)
        {
            var entry = LookupCard.Preview<DictionaryCard>(host);
            entry.ApplySettings(settings);
            entry.SetSavedSnapshot(dictionary);
        }
        else
        {
            var explanation = LookupCard.Preview<ExplainCard>(host);
            if (row.Header.Mode == UnfoldMode.Explain && payload?.Explain is { } saved)
                explanation.SetSavedSnapshot(saved, settings, words.IsExplainTermSaved, row.IsSaved, row.HasSavedChat);
            else
            {
                explanation.ApplyAppearance(settings.Appearance);
                string message = MissingSnapshotMessage(row.Header);
                if (!string.IsNullOrWhiteSpace(row.Header.Snippet)) message += "\n" + row.Header.Snippet;
                explanation.SetNotice(row.Header.Term, message);
            }
        }
    }

    public static string FormatRelativeTime(DateTime timestampUtc)
    {
        DateTime utc = timestampUtc.Kind switch
        {
            DateTimeKind.Utc => timestampUtc,
            DateTimeKind.Local => timestampUtc.ToUniversalTime(),
            _ => DateTime.SpecifyKind(timestampUtc, DateTimeKind.Utc),
        };
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        DateTimeOffset ts = new(utc);
        TimeSpan elapsed = nowUtc - ts;
        if (elapsed.TotalSeconds < 60) return "just now";
        if (elapsed.TotalMinutes < 60) return $"{(int)elapsed.TotalMinutes}m ago";
        if (elapsed.TotalHours < 24) return $"{(int)elapsed.TotalHours}h ago";
        if (elapsed.TotalDays < 7) return $"{(int)elapsed.TotalDays}d ago";

        DateTimeOffset local = ts.ToLocalTime();
        return local.ToString(local.Year == nowUtc.ToLocalTime().Year ? "MMM d" : "MMM d, yyyy", CultureInfo.CurrentCulture);
    }
}
