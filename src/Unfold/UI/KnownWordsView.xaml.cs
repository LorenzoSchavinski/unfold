using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Unfold.Models;
using Unfold.Storage;

namespace Unfold.UI;

public partial class KnownWordsView : UserControl, IDisposable
{
    private readonly KnownWordsStore _knownWordsStore;
    private readonly DefinitionCacheStore _cacheStore;

    private bool _isDisposed;

    public KnownWordsView(KnownWordsStore knownWordsStore, DefinitionCacheStore cacheStore)
    {
        _knownWordsStore = knownWordsStore ?? throw new ArgumentNullException(nameof(knownWordsStore));
        _cacheStore = cacheStore ?? throw new ArgumentNullException(nameof(cacheStore));

        InitializeComponent();

        _knownWordsStore.Changed += OnKnownWordsChanged;
        RefreshKnownWordsList();
    }

    public void OnActivated()
    {
        if (_isDisposed)
        {
            return;
        }

        KnownWordsFeedbackText.Visibility = Visibility.Collapsed;
        RefreshKnownWordsList();
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _knownWordsStore.Changed -= OnKnownWordsChanged;
    }

    private void OnKnownWordsChanged()
    {
        if (_isDisposed)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted)
            {
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_isDisposed)
                    {
                        RefreshKnownWordsList();
                    }
                }));
            }

            return;
        }

        RefreshKnownWordsList();
    }

    private void RefreshKnownWordsList()
    {
        IReadOnlyList<KnownWordEntry> allEntries = _knownWordsStore.GetAll();
        string query = KnownWordsSearchTextBox.Text.Trim();

        KnownWordsCountText.Text = allEntries.Count == 1
            ? "1 word"
            : $"{allEntries.Count} words";
        ResetKnownWordsButton.IsEnabled = allEntries.Count > 0;

        IEnumerable<KnownWordEntry> filtered = allEntries;
        if (query.Length > 0)
        {
            filtered = allEntries.Where(entry =>
                entry.DisplayTerm.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                entry.NormalizedTerm.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                entry.Topic.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        List<KnownWordRow> rows = filtered
            .Select(static entry => new KnownWordRow(
                entry.NormalizedTerm,
                entry.DisplayTerm,
                entry.Topic,
                string.IsNullOrWhiteSpace(entry.Topic) ? Visibility.Collapsed : Visibility.Visible))
            .ToList();

        KnownWordsItemsControl.ItemsSource = rows;

        if (rows.Count > 0)
        {
            KnownWordsScrollViewer.Visibility = Visibility.Visible;
            KnownWordsEmptyState.Visibility = Visibility.Collapsed;
            return;
        }

        KnownWordsScrollViewer.Visibility = Visibility.Collapsed;
        KnownWordsEmptyState.Visibility = Visibility.Visible;

        if (allEntries.Count == 0)
        {
            EmptyStateTitleText.Text = "No known words yet";
            EmptyStateSubtitleText.Text = "Words you mark as known in popups appear here.";
        }
        else
        {
            EmptyStateTitleText.Text = "No matching words";
            EmptyStateSubtitleText.Text = "Try a different search term.";
        }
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
        RefreshKnownWordsList();
    }

    private void RestoreWordButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string normalizedTerm })
        {
            _knownWordsStore.Remove(normalizedTerm);
        }
    }

    private void ClearCacheButton_Click(object sender, RoutedEventArgs e)
    {
        _cacheStore.ClearAll();
        KnownWordsFeedbackText.Text = "Saved meanings cache cleared.";
        KnownWordsFeedbackText.Visibility = Visibility.Visible;
    }

    private void ResetKnownWordsButton_Click(object sender, RoutedEventArgs e)
    {
        _knownWordsStore.ClearAll();
        KnownWordsFeedbackText.Text = "All known words reset.";
        KnownWordsFeedbackText.Visibility = Visibility.Visible;
    }

    private sealed record KnownWordRow(
        string NormalizedTerm,
        string DisplayTerm,
        string Topic,
        Visibility TopicVisibility
    );
}
