using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Unfold.Models;
using Unfold.Services;
using Unfold.Storage;

namespace Unfold.UI;

public partial class KnownWordsView : UserControl, IDisposable
{
    private readonly WordsStore _wordsStore;
    private readonly SettingsStore? _settingsStore;
    private readonly ChatHistoryStore? _chatHistoryStore;
    private readonly DispatcherTimer _hoverPreviewTimer;
    private readonly DispatcherTimer _searchDebounceTimer;

    // Volatile: read on store event threads.
    private volatile UnfoldMode _activeMode;
    private WordCollectionKind _activeCollection = WordCollectionKind.Recent;
    private WordRow? _pendingPreviewRow;
    private FrameworkElement? _pendingPreviewTarget;
    private Window? _hostWindow;
    private ScrollViewer? _listScrollViewer;
    private (UnfoldMode, WordCollectionKind, string)? _lastRefreshKey;
    private Action? _retryAction;
    private int _refreshQueued;
    private bool _refreshPending = true;
    private bool _syncingExpirationToggle;
    private bool _isInitialized;
    private bool _isDisposed;

    public event Action<WordRecordHeader, ExplainSnapshotPayload, ScreenPoint>? OpenSavedExplainCardRequested;
    public event Action<WordRecordHeader, DictionarySnapshotPayload, ScreenPoint>? OpenSavedDictionaryCardRequested;
    public event Action<SavedChatThread>? OpenSavedChatRequested;

    public KnownWordsView(
        WordsStore wordsStore,
        SettingsStore? settingsStore = null, ChatHistoryStore? chatHistoryStore = null)
    {
        _wordsStore = wordsStore ?? throw new ArgumentNullException(nameof(wordsStore));
        _settingsStore = settingsStore;
        _chatHistoryStore = chatHistoryStore;
        _activeMode = settingsStore?.Current.ActiveMode ?? UnfoldMode.Explain;

        _hoverPreviewTimer = new() { Interval = TimeSpan.FromMilliseconds(110) };
        _hoverPreviewTimer.Tick += HoverPreviewTimer_Tick;
        _searchDebounceTimer = new() { Interval = TimeSpan.FromMilliseconds(60) };
        _searchDebounceTimer.Tick += SearchDebounceTimer_Tick;

        InitializeComponent();
        SyncExpirationToggle(_settingsStore?.Current.RecentHistoryExpirationEnabled ?? true);
        _isInitialized = true;

        _wordsStore.Changed += OnWordsChanged;
        if (_chatHistoryStore is not null) _chatHistoryStore.Changed += QueueRefresh;
        if (_settingsStore is not null) _settingsStore.SettingsChanged += OnSettingsChanged;
    }

    public void OnActivated()
    {
        if (_isDisposed) return;
        KnownWordsFeedbackText.Visibility = Visibility.Collapsed;
        if (_settingsStore is not null)
        {
            _activeMode = _settingsStore.Current.ActiveMode;
            SyncExpirationToggle(_settingsStore.Current.RecentHistoryExpirationEnabled);
        }

        RefreshList();
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        DetachHostWindow();
        HidePreview();
        _hoverPreviewTimer.Tick -= HoverPreviewTimer_Tick;
        _searchDebounceTimer.Stop();
        _wordsStore.Changed -= OnWordsChanged;
        if (_chatHistoryStore is not null) _chatHistoryStore.Changed -= QueueRefresh;
        if (_settingsStore is not null) _settingsStore.SettingsChanged -= OnSettingsChanged;
    }

    private void OnSettingsChanged(AppSettings updated)
    {
        if (_isDisposed) return;
        if (Dispatcher.CheckAccess()) ApplySettingsChanged(updated);
        else if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(() => ApplySettingsChanged(updated));
    }

    private void ApplySettingsChanged(AppSettings updated)
    {
        if (_isDisposed) return;
        bool modeChanged = updated.ActiveMode != _activeMode;
        _activeMode = updated.ActiveMode;
        SyncExpirationToggle(updated.RecentHistoryExpirationEnabled);
        if (!modeChanged) return;

        KnownWordsFeedbackText.Visibility = Visibility.Collapsed;
        _refreshPending = true;
        RefreshIfStale();
    }

    private void SyncExpirationToggle(bool enabled)
    {
        _syncingExpirationToggle = true;
        try { ExpireRecentCheckBox.IsChecked = enabled; }
        finally { _syncingExpirationToggle = false; }
    }

    private void OnWordsChanged(WordsChangedEventArgs e) { if (e.Mode is not UnfoldMode mode || mode == _activeMode) QueueRefresh(); }

    // Any thread; one pending dispatcher hop absorbs a burst.
    private void QueueRefresh()
    {
        if (_isDisposed || Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _refreshQueued, 1) == 1) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            Volatile.Write(ref _refreshQueued, 0);
            _refreshPending = true;
            RefreshIfStale();
        });
    }

    private void RefreshIfStale() { if (!_isDisposed && _refreshPending && IsVisible) RefreshList(); }

    private void RefreshList()
    {
        HidePreview();
        _searchDebounceTimer.Stop();
        _refreshPending = false;

        UnfoldMode mode = _activeMode;
        WordCollectionKind collection = _activeCollection;
        string query = KnownWordsSearchTextBox.Text.Trim();
        int recentCount = _wordsStore.GetCount(mode, WordCollectionKind.Recent);
        int savedCount = _wordsStore.GetCount(mode, WordCollectionKind.Saved);

        RecentTabButton.Content = $"Recent ({recentCount})";
        SavedTabButton.Content = $"Saved ({savedCount})";
        ClearRecentButton.IsEnabled = recentCount > 0;
        ClearRecentButton.Visibility = collection == WordCollectionKind.Recent ? Visibility.Visible : Visibility.Collapsed;
        RemoveAllSavedButton.IsEnabled = savedCount > 0;
        ExportAnkiButton.Visibility = mode == UnfoldMode.Dictionary && collection == WordCollectionKind.Saved && savedCount > 0
            ? Visibility.Visible : Visibility.Collapsed;
        KnownWordsSearchTextBox.Tag = KnownWordsPreviewHelper.SearchPlaceholder(mode, collection);
        ModeHintText.Text = ModeHint(mode);

        var key = (mode, collection, query);
        bool sameView = _lastRefreshKey == key;
        _lastRefreshKey = key;
        string? selectedId = (KnownWordsListBox.SelectedItem as WordRow)?.Header.Id;
        double offset = _listScrollViewer?.VerticalOffset ?? 0;
        bool rowHadFocus = KnownWordsPreviewHelper.HasRowKeyboardFocus(KnownWordsListBox);

        List<WordRow> rows = KnownWordsPreviewHelper.BuildRows(_wordsStore, mode, collection, query, _chatHistoryStore);
        KnownWordsListBox.ItemsSource = rows;
        if (sameView)
        {
            KnownWordsListBox.SelectedItem = rows.Find(r => r.Header.Id == selectedId);
            _listScrollViewer?.ScrollToVerticalOffset(offset);
            if (rowHadFocus) _ = Dispatcher.InvokeAsync(() => KnownWordsPreviewHelper.FocusSelectedContainer(KnownWordsListBox), DispatcherPriority.Loaded);
        }

        if (rows.Count > 0) return;
        bool hasRecords = (collection == WordCollectionKind.Recent ? recentCount : savedCount) > 0;
        (EmptyStateTitleText.Text, EmptyStateSubtitleText.Text) = KnownWordsPreviewHelper.EmptyStateText(mode, collection, hasRecords);
    }

    private static string ModeHint(UnfoldMode mode) => mode == UnfoldMode.Dictionary
        ? "Showing Dictionary words. Tap the icon to switch."
        : "Showing Explain words. Tap the icon to switch.";

    private void TabButton_Checked(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _isDisposed) return;
        _activeCollection = ReferenceEquals(sender, SavedTabButton) ? WordCollectionKind.Saved : WordCollectionKind.Recent;
        RefreshList();
    }

    private void KnownWordsSearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isDisposed) return;
        _searchDebounceTimer.Stop();
        if (KnownWordsSearchTextBox.Text.Length == 0) RefreshList();
        else _searchDebounceTimer.Start();
    }

    private void SearchDebounceTimer_Tick(object? sender, EventArgs e) => RefreshList();

    private void SearchTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_isDisposed || e.IsRepeat || e.Key != Key.Enter) return;
        if (_searchDebounceTimer.IsEnabled) RefreshList();
        if (KnownWordsListBox.ItemsSource is not IReadOnlyList<WordRow> { Count: > 0 } rows) return;
        TryOpenSavedCard(rows[0], null);
        e.Handled = true;
    }

    private void KnownWordsListBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Enter on a focused row button has the button as source.
        if (_isDisposed || e.IsRepeat || e.Key != Key.Enter || e.OriginalSource is not ListBoxItem { DataContext: WordRow row } item) return;
        TryOpenSavedCard(row, item);
        e.Handled = true;
    }

    private void KnownWordsListBox_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is ScrollViewer viewer) _listScrollViewer = viewer;
        if (e.VerticalChange != 0 || e.HorizontalChange != 0) HidePreview();
    }

    private void KnownWordsView_Loaded(object sender, RoutedEventArgs e) { if (!_isDisposed) AttachHostWindow(); }

    private void KnownWordsView_Unloaded(object sender, RoutedEventArgs e)
    {
        DetachHostWindow();
        HidePreview();
        _refreshPending |= _searchDebounceTimer.IsEnabled;
        _searchDebounceTimer.Stop();
    }

    private void AttachHostWindow()
    {
        Window? hostWindow = Window.GetWindow(this);
        if (ReferenceEquals(_hostWindow, hostWindow)) return;
        DetachHostWindow();
        if (hostWindow is null) return;
        _hostWindow = hostWindow;
        _hostWindow.Deactivated += HostWindow_DeactivatedOrMoved;
        _hostWindow.LocationChanged += HostWindow_DeactivatedOrMoved;
    }

    private void DetachHostWindow()
    {
        if (_hostWindow is null) return;
        _hostWindow.Deactivated -= HostWindow_DeactivatedOrMoved;
        _hostWindow.LocationChanged -= HostWindow_DeactivatedOrMoved;
        _hostWindow = null;
    }

    private void HostWindow_DeactivatedOrMoved(object? sender, EventArgs e) => HidePreview();

    private void KnownWordsView_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        // Deferred so the OnActivated after a tab switch rebuilds once.
        if (!IsVisible) HidePreview();
        else if (_refreshPending) _ = Dispatcher.InvokeAsync(RefreshIfStale);
    }

    private void WordRow_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_isDisposed || sender is not Border { DataContext: WordRow row } rowBorder) return;
        _pendingPreviewRow = row;
        _pendingPreviewTarget = rowBorder;
        _hoverPreviewTimer.Stop();
        _hoverPreviewTimer.Start();
    }

    private void WordRow_MouseLeave(object sender, MouseEventArgs e) => HidePreview();

    private void WordRow_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDisposed || sender is not Border { DataContext: WordRow row } rowBorder) return;
        if (KnownWordsPreviewHelper.IsInsideButton(e.OriginalSource as DependencyObject, rowBorder)) return;
        TryOpenSavedCard(row, rowBorder);
        e.Handled = true;
    }

    private void TryOpenSavedCard(WordRow row, FrameworkElement? sourceElement)
    {
        ScreenPoint anchor = KnownWordsPreviewHelper.ComputeCardAnchor(DefinitionPreviewPopup, sourceElement, KnownWordsListBox);
        HidePreview();

        WordRecordHeader header = row.Header;
        WordRecordPayload? payload = _wordsStore.TryLoadPayload(header);
        if (header.Mode == UnfoldMode.Explain && payload?.Explain is ExplainSnapshotPayload explain)
            OpenSavedExplainCardRequested?.Invoke(header, explain, anchor);
        else if (header.Mode == UnfoldMode.Dictionary && payload?.Dictionary is DictionarySnapshotPayload dict)
            OpenSavedDictionaryCardRequested?.Invoke(header, dict, anchor);
        else { ShowFeedback(KnownWordsPreviewHelper.MissingSnapshotMessage(header)); return; }
        KnownWordsFeedbackText.Visibility = Visibility.Collapsed;
    }

    private void HoverPreviewTimer_Tick(object? sender, EventArgs e)
    {
        _hoverPreviewTimer.Stop();
        if (_isDisposed || !IsVisible || _pendingPreviewRow is null || _pendingPreviewTarget is null || !_pendingPreviewTarget.IsMouseOver) return;

        WordRecordPayload? payload = _wordsStore.TryLoadPayload(_pendingPreviewRow.Header);
        KnownWordsPreviewHelper.ShowPreview(PreviewHost, _pendingPreviewRow, payload,
            _settingsStore?.Current ?? new AppSettings(), _wordsStore);
        KnownWordsPreviewHelper.LimitHeight(PreviewHost, _pendingPreviewTarget);
        DefinitionPreviewPopup.PlacementTarget = _pendingPreviewTarget;
        DefinitionPreviewPopup.IsOpen = true;
    }

    private void HidePreview()
    {
        _hoverPreviewTimer.Stop();
        _pendingPreviewRow = null;
        _pendingPreviewTarget = null;
        if (DefinitionPreviewPopup is not null) DefinitionPreviewPopup.IsOpen = false;
    }

    private void RowChatButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || sender is not Button { Tag: WordRow row }) return;
        HidePreview();
        e.Handled = true;
        if (_chatHistoryStore?.TryGet(row.DisplayTerm, row.Topic, out SavedChatThread? thread) == true && thread is not null)
            OpenSavedChatRequested?.Invoke(thread);
    }

    private void RowActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || sender is not Button { Tag: WordRow row }) return;
        HidePreview();
        e.Handled = true;
        string id = row.Header.Id;
        if (_activeCollection == WordCollectionKind.Saved) RunWrite(() => _wordsStore.TryRemove(id));
        else if (!row.IsSaved) RunWrite(() => _wordsStore.TrySaveFromRecent(id));
        else if (_wordsStore.FindMatchingSave(row.Header.Mode, row.Header.DedupeKey) is WordRecordHeader save)
            RunWrite(() => _wordsStore.TryRemove(save.Id));
    }

    private void RowRemoveRecentButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || sender is not Button { Tag: WordRow row }) return;
        HidePreview();
        e.Handled = true;
        string id = row.Header.Id;
        RunWrite(() => _wordsStore.TryRemove(id));
    }

    private void ExpireRecentCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _isDisposed || _syncingExpirationToggle) return;
        if (ExpireRecentCheckBox.IsChecked != true)
        {
            _settingsStore?.Update(static s => s with { RecentHistoryExpirationEnabled = false });
            return;
        }

        // One cutoff so count, prune and Retry cover the same entries.
        DateTime cutoffNowUtc = DateTime.UtcNow;
        int expired = _wordsStore.CountExpiredRecent(cutoffNowUtc);
        if (expired > 0 && ShowConfirm(KnownWordsPreviewHelper.ExpirationPrompt(expired), "Re-enable recent expiration") != MessageBoxResult.Yes)
        {
            SyncExpirationToggle(false);
            return;
        }

        _settingsStore?.Update(static s => s with { RecentHistoryExpirationEnabled = true });
        RunWrite(() => _wordsStore.TryPruneExpiredRecent(force: true, nowUtc: cutoffNowUtc));
    }

    private void ClearRecentButton_Click(object sender, RoutedEventArgs e) => ConfirmAndClearCollection(WordCollectionKind.Recent);

    private void RemoveAllSavedButton_Click(object sender, RoutedEventArgs e) => ConfirmAndClearCollection(WordCollectionKind.Saved);

    private void ConfirmAndClearCollection(WordCollectionKind collection)
    {
        if (_isDisposed) return;
        HidePreview();

        // Captured before the dialog so a mode switch cannot redirect the clear.
        UnfoldMode targetMode = _activeMode;
        var (title, prompt, done) = KnownWordsPreviewHelper.ClearCollectionText(targetMode, collection);
        if (ShowConfirm(prompt, title) != MessageBoxResult.Yes) return;
        RunWrite(() => _wordsStore.TryClearCollection(targetMode, collection), done);
    }

    private void RetryActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || _retryAction is not Action retry) return;
        // A failing retry reopens it.
        ClearErrorBanner();
        retry();
    }

    private void DismissErrorButton_Click(object sender, RoutedEventArgs e) => ClearErrorBanner();

    private void RunWrite(Func<WordsWriteResult> writeAction, string? successFeedback = null)
    {
        WordsWriteResult result = writeAction();
        if (!result.Succeeded)
        {
            AppErrorLog.Write("Saving word list changes failed", new IOException(result.ErrorMessage));
            ShowError("Could not save changes. Please try again.", () => RunWrite(writeAction, successFeedback));
        }
        else if (!string.IsNullOrEmpty(successFeedback)) ShowFeedback(successFeedback);
    }

    private void ShowError(string message, Action retry)
    {
        KnownWordsFeedbackText.Visibility = Visibility.Collapsed;
        _retryAction = retry;
        ErrorBannerText.Text = message;
        ErrorBanner.Visibility = Visibility.Visible;
    }

    private void ClearErrorBanner()
    {
        _retryAction = null;
        ErrorBanner.Visibility = Visibility.Collapsed;
    }

    private void ShowFeedback(string message)
    {
        KnownWordsFeedbackText.Text = message;
        KnownWordsFeedbackText.Visibility = Visibility.Visible;
    }

    private MessageBoxResult ShowConfirm(string message, string title) => KnownWordsPreviewHelper.Confirm(_hostWindow ?? Window.GetWindow(this), message, title);
}
