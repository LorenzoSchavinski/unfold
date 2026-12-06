using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Unfold.Models;
using Unfold.Storage;

namespace Unfold.UI;

public partial class KnownWordsView : UserControl, IDisposable
{
    private enum LibraryTab
    {
        Recent,
        Known
    }

    private readonly KnownWordsStore _knownWordsStore;
    private readonly DefinitionCacheStore _cacheStore;
    private readonly SettingsStore? _settingsStore;
    private readonly DispatcherTimer _hoverPreviewTimer;

    private LibraryTab _activeTab = LibraryTab.Recent;
    private WordRow? _pendingPreviewRow;
    private FrameworkElement? _pendingPreviewTarget;
    private Window? _hostWindow;
    private bool _isInitialized;
    private bool _isDisposed;

    public KnownWordsView(KnownWordsStore knownWordsStore, DefinitionCacheStore cacheStore, SettingsStore? settingsStore = null)
    {
        _knownWordsStore = knownWordsStore ?? throw new ArgumentNullException(nameof(knownWordsStore));
        _cacheStore = cacheStore ?? throw new ArgumentNullException(nameof(cacheStore));
        _settingsStore = settingsStore;

        _hoverPreviewTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(110)
        };
        _hoverPreviewTimer.Tick += HoverPreviewTimer_Tick;

        InitializeComponent();
        _isInitialized = true;

        _knownWordsStore.Changed += OnStoreChanged;
        _cacheStore.Changed += OnStoreChanged;
        RefreshList();
    }

    public void OnActivated()
    {
        if (_isDisposed)
        {
            return;
        }

        KnownWordsFeedbackText.Visibility = Visibility.Collapsed;
        HidePreview();
        RefreshList();
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        DetachHostWindow();
        HidePreview();
        _hoverPreviewTimer.Tick -= HoverPreviewTimer_Tick;
        _knownWordsStore.Changed -= OnStoreChanged;
        _cacheStore.Changed -= OnStoreChanged;
    }

    private void OnStoreChanged()
    {
        if (_isDisposed)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted)
            {
                Dispatcher.BeginInvoke(new Action(RefreshIfAlive));
            }

            return;
        }

        RefreshList();
    }

    private void RefreshIfAlive()
    {
        if (!_isDisposed)
        {
            RefreshList();
        }
    }

    private void RefreshList()
    {
        HidePreview();

        IReadOnlyList<CachedDefinitionEntry> recentEntries = _cacheStore.GetRecentEntries();
        IReadOnlyList<KnownWordEntry> knownEntries = _knownWordsStore.GetAll();
        string query = KnownWordsSearchTextBox.Text.Trim();

        RecentTabButton.Content = $"Recent ({recentEntries.Count})";
        KnownTabButton.Content = $"Known ({knownEntries.Count})";
        ClearCacheButton.IsEnabled = recentEntries.Count > 0;
        ResetKnownWordsButton.IsEnabled = knownEntries.Count > 0;
        SearchPlaceholderText.Text = _activeTab == LibraryTab.Recent
            ? "Search recent words..."
            : "Search known words...";

        List<WordRow> rows = _activeTab == LibraryTab.Recent
            ? BuildRecentRows(recentEntries, knownEntries, query)
            : BuildKnownRows(knownEntries, query);

        KnownWordsItemsControl.ItemsSource = rows;

        if (rows.Count > 0)
        {
            KnownWordsScrollViewer.Visibility = Visibility.Visible;
            KnownWordsEmptyState.Visibility = Visibility.Collapsed;
            return;
        }

        KnownWordsScrollViewer.Visibility = Visibility.Collapsed;
        KnownWordsEmptyState.Visibility = Visibility.Visible;

        bool hasBackingEntries = _activeTab == LibraryTab.Recent
            ? recentEntries.Count > 0
            : knownEntries.Count > 0;

        if (!hasBackingEntries)
        {
            if (_activeTab == LibraryTab.Recent)
            {
                EmptyStateTitleText.Text = "No recent lookups yet";
                EmptyStateSubtitleText.Text = "Words you look up appear here for quick review.";
            }
            else
            {
                EmptyStateTitleText.Text = "No known words yet";
                EmptyStateSubtitleText.Text = "Words you mark as known in popups appear here.";
            }
        }
        else
        {
            EmptyStateTitleText.Text = "No matching words";
            EmptyStateSubtitleText.Text = "Try a different search term.";
        }
    }

    private List<WordRow> BuildRecentRows(
        IReadOnlyList<CachedDefinitionEntry> recentEntries,
        IReadOnlyList<KnownWordEntry> knownEntries,
        string query)
    {
        HashSet<string> knownTerms = new HashSet<string>(
            knownEntries.Select(static entry => entry.NormalizedTerm),
            StringComparer.Ordinal);

        List<WordRow> rows = new List<WordRow>(recentEntries.Count);

        foreach (CachedDefinitionEntry entry in recentEntries)
        {
            UnfoldDefinition def = entry.Definition;
            string topic = def.Topic ?? string.Empty;

            if (query.Length > 0 &&
                !def.Term.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !topic.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !def.Summary.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string normalizedTerm = KnownWordsStore.NormalizeTerm(def.Term);
            bool isKnown = knownTerms.Contains(normalizedTerm);

            rows.Add(new WordRow(
                normalizedTerm,
                def.Term,
                topic,
                string.IsNullOrWhiteSpace(topic) ? Visibility.Collapsed : Visibility.Visible,
                FormatRelativeTime(entry.SavedAtUtc),
                isKnown ? "Known ✓" : "Mark known",
                isKnown ? "Remove from known words" : "Mark this word as known",
                isKnown,
                entry));
        }

        return rows;
    }

    private List<WordRow> BuildKnownRows(IReadOnlyList<KnownWordEntry> knownEntries, string query)
    {
        List<WordRow> rows = new List<WordRow>(knownEntries.Count);

        foreach (KnownWordEntry entry in knownEntries)
        {
            CachedDefinitionEntry? cached = _cacheStore.TryFindLatestForTerm(entry.DisplayTerm);
            string topic = !string.IsNullOrWhiteSpace(entry.Topic)
                ? entry.Topic
                : cached?.Definition.Topic ?? string.Empty;

            if (query.Length > 0 &&
                !entry.DisplayTerm.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !entry.NormalizedTerm.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !topic.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            rows.Add(new WordRow(
                entry.NormalizedTerm,
                entry.DisplayTerm,
                topic,
                string.IsNullOrWhiteSpace(topic) ? Visibility.Collapsed : Visibility.Visible,
                $"Added {FormatRelativeTime(entry.MarkedKnownAtUtc)}",
                "Restore",
                "Remove from known words",
                true,
                cached));
        }

        return rows;
    }

    private void TabButton_Checked(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _isDisposed)
        {
            return;
        }

        _activeTab = ReferenceEquals(sender, KnownTabButton)
            ? LibraryTab.Known
            : LibraryTab.Recent;

        HidePreview();
        RefreshList();
    }

    private void KnownWordsSearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        SearchPlaceholderText.Visibility = string.IsNullOrEmpty(KnownWordsSearchTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        RefreshList();
    }

    private void KnownWordsScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange != 0 || e.HorizontalChange != 0)
        {
            HidePreview();
        }
    }

    private void KnownWordsView_Loaded(object sender, RoutedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        AttachHostWindow();
    }

    private void KnownWordsView_Unloaded(object sender, RoutedEventArgs e)
    {
        DetachHostWindow();
        HidePreview();
    }

    private void AttachHostWindow()
    {
        Window? hostWindow = Window.GetWindow(this);
        if (ReferenceEquals(_hostWindow, hostWindow))
        {
            return;
        }

        DetachHostWindow();

        if (hostWindow is null)
        {
            return;
        }

        _hostWindow = hostWindow;
        _hostWindow.Deactivated += HostWindow_DeactivatedOrMoved;
        _hostWindow.LocationChanged += HostWindow_DeactivatedOrMoved;
    }

    private void DetachHostWindow()
    {
        if (_hostWindow is null)
        {
            return;
        }

        _hostWindow.Deactivated -= HostWindow_DeactivatedOrMoved;
        _hostWindow.LocationChanged -= HostWindow_DeactivatedOrMoved;
        _hostWindow = null;
    }

    private void HostWindow_DeactivatedOrMoved(object? sender, EventArgs e)
    {
        HidePreview();
    }

    private void KnownWordsView_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible)
        {
            HidePreview();
        }
    }

    private void WordRow_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_isDisposed || sender is not Border { DataContext: WordRow row } rowBorder)
        {
            return;
        }

        _pendingPreviewRow = row;
        _pendingPreviewTarget = rowBorder;
        _hoverPreviewTimer.Stop();
        _hoverPreviewTimer.Start();
    }

    private void WordRow_MouseLeave(object sender, MouseEventArgs e)
    {
        HidePreview();
    }

    private void HoverPreviewTimer_Tick(object? sender, EventArgs e)
    {
        _hoverPreviewTimer.Stop();

        if (_isDisposed || !IsVisible || _pendingPreviewRow is null || _pendingPreviewTarget is null)
        {
            return;
        }

        if (!_pendingPreviewTarget.IsMouseOver)
        {
            return;
        }

        CachedDefinitionEntry? entry = _pendingPreviewRow.CachedEntry
            ?? _cacheStore.TryFindLatestForTerm(_pendingPreviewRow.DisplayTerm);

        if (entry is not null)
        {
            UnfoldDefinition def = entry.Definition;
            PreviewTermText.Text = def.Term;

            if (!string.IsNullOrWhiteSpace(def.Topic))
            {
                PreviewTopicText.Text = def.Topic;
                PreviewTopicPill.Visibility = Visibility.Visible;
            }
            else
            {
                PreviewTopicPill.Visibility = Visibility.Collapsed;
            }

            bool bionicEnabled = _settingsStore?.Current.BionicReadingEnabled == true;
            FontWeight baseWeight = _settingsStore is not null
                ? ThemeApplicator.ParseFontWeight(_settingsStore.Current.Appearance.PopupFontWeight)
                : (TryFindResource("PopupBodyFontWeight") is FontWeight weight ? weight : FontWeights.Normal);

            PreviewSummaryText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            PreviewSummaryText.FontStyle = FontStyles.Normal;
            PreviewSummaryText.LineHeight = double.IsFinite(PreviewSummaryText.FontSize)
                ? Math.Round(PreviewSummaryText.FontSize * 1.48)
                : 19;
            PreviewSummaryText.Inlines.Clear();
            SummaryInlineRenderer.Render(
                PreviewSummaryText.Inlines,
                def.Summary,
                Array.Empty<string>(),
                static _ => false,
                bionicEnabled,
                baseWeight,
                static _ => { },
                static () => { },
                static _ => { });

            if (!string.IsNullOrWhiteSpace(def.QuickExample))
            {
                PreviewExampleText.Text = def.QuickExample;
                PreviewExampleBorder.Visibility = Visibility.Visible;
            }
            else
            {
                PreviewExampleBorder.Visibility = Visibility.Collapsed;
            }

            PreviewMetaText.Text = $"{FormatRelativeTime(entry.SavedAtUtc)} · hover preview · from cache";
            PreviewMetaText.Visibility = Visibility.Visible;
        }
        else
        {
            PreviewTermText.Text = _pendingPreviewRow.DisplayTerm;

            if (!string.IsNullOrWhiteSpace(_pendingPreviewRow.Topic))
            {
                PreviewTopicText.Text = _pendingPreviewRow.Topic;
                PreviewTopicPill.Visibility = Visibility.Visible;
            }
            else
            {
                PreviewTopicPill.Visibility = Visibility.Collapsed;
            }

            PreviewSummaryText.Inlines.Clear();
            PreviewSummaryText.Text = "Summary no longer in cache";
            PreviewSummaryText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            PreviewSummaryText.FontStyle = FontStyles.Italic;
            PreviewSummaryText.LineHeight = double.IsFinite(PreviewSummaryText.FontSize)
                ? Math.Round(PreviewSummaryText.FontSize * 1.48)
                : 19;
            PreviewExampleBorder.Visibility = Visibility.Collapsed;
            PreviewMetaText.Visibility = Visibility.Collapsed;
        }

        DefinitionPreviewPopup.PlacementTarget = _pendingPreviewTarget;
        DefinitionPreviewPopup.IsOpen = true;
    }

    private void HidePreview()
    {
        _hoverPreviewTimer.Stop();
        _pendingPreviewRow = null;
        _pendingPreviewTarget = null;

        if (DefinitionPreviewPopup is not null)
        {
            DefinitionPreviewPopup.IsOpen = false;
        }
    }

    private void RowActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: WordRow row })
        {
            return;
        }

        HidePreview();

        if (row.IsKnown)
        {
            _knownWordsStore.Remove(row.NormalizedTerm);
        }
        else
        {
            _knownWordsStore.MarkKnown(row.DisplayTerm, row.Topic);
        }
    }

    private void ClearCacheButton_Click(object sender, RoutedEventArgs e)
    {
        HidePreview();
        _cacheStore.ClearAll();
        KnownWordsFeedbackText.Text = "Saved meanings cache cleared.";
        KnownWordsFeedbackText.Visibility = Visibility.Visible;
    }

    private void ResetKnownWordsButton_Click(object sender, RoutedEventArgs e)
    {
        HidePreview();
        _knownWordsStore.ClearAll();
        KnownWordsFeedbackText.Text = "All known words reset.";
        KnownWordsFeedbackText.Visibility = Visibility.Visible;
    }

    private static string FormatRelativeTime(DateTimeOffset timestampUtc)
    {
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        TimeSpan elapsed = nowUtc - timestampUtc;

        if (elapsed.TotalSeconds < 60)
        {
            return "just now";
        }

        if (elapsed.TotalMinutes < 60)
        {
            return $"{(int)elapsed.TotalMinutes}m ago";
        }

        if (elapsed.TotalHours < 24)
        {
            return $"{(int)elapsed.TotalHours}h ago";
        }

        if (elapsed.TotalDays < 7)
        {
            return $"{(int)elapsed.TotalDays}d ago";
        }

        DateTimeOffset local = timestampUtc.ToLocalTime();
        string format = local.Year == nowUtc.ToLocalTime().Year ? "MMM d" : "MMM d, yyyy";
        return local.ToString(format, CultureInfo.CurrentCulture);
    }

    private sealed record WordRow(
        string NormalizedTerm,
        string DisplayTerm,
        string Topic,
        Visibility TopicVisibility,
        string TimestampText,
        string ActionLabel,
        string ActionToolTip,
        bool IsKnown,
        CachedDefinitionEntry? CachedEntry
    );
}
