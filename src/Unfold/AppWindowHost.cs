using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using Unfold.Dictionary;
using Unfold.Models;
using Unfold.Overlays;
using Unfold.Providers;
using Unfold.Services;
using Unfold.Storage;
using Unfold.UI;
using Unfold.UI.Dictionary;
using Unfold.UI.Views;

namespace Unfold;

/// <summary>
/// Owns the app's top-level windows: the single settings window and one Ask Deeper chat window per term/topic.
/// </summary>
internal sealed class AppWindowHost
{
    private readonly HashSet<DeepChatWindow> _openChatWindows = new();
    private readonly SettingsStore _settingsStore;
    private readonly WordsStore _wordsStore;
    private readonly ChatHistoryStore _chatHistoryStore;
    private readonly UnfoldLookupService _lookupService;
    private readonly DebugLogStore _debugLogStore;
    private readonly LocalAiRuntimeManager _localAiRuntimeManager;
    private readonly LocalAiServerClient _localAiServerClient;
    private readonly DeepChatService _deepChatService;
    private readonly PopupStackManager _popupStackManager;
    private readonly DictionaryPopupManager _dictionaryPopupManager;
    private readonly DictionaryPackManager _dictionaryPackManager;
    private readonly Func<bool> _isExiting;
    private readonly Action<Action> _runOnUi;

    private SettingsWindow? _settingsWindow;

    public AppWindowHost(
        SettingsStore settingsStore,
        WordsStore wordsStore,
        ChatHistoryStore chatHistoryStore,
        UnfoldLookupService lookupService,
        DebugLogStore debugLogStore,
        LocalAiRuntimeManager localAiRuntimeManager,
        LocalAiServerClient localAiServerClient,
        DeepChatService deepChatService,
        PopupStackManager popupStackManager,
        DictionaryPopupManager dictionaryPopupManager,
        DictionaryPackManager dictionaryPackManager,
        Func<bool> isExiting,
        Action<Action> runOnUi)
    {
        _settingsStore = settingsStore;
        _wordsStore = wordsStore;
        _chatHistoryStore = chatHistoryStore;
        _lookupService = lookupService;
        _debugLogStore = debugLogStore;
        _localAiRuntimeManager = localAiRuntimeManager;
        _localAiServerClient = localAiServerClient;
        _deepChatService = deepChatService;
        _popupStackManager = popupStackManager;
        _dictionaryPopupManager = dictionaryPopupManager;
        _dictionaryPackManager = dictionaryPackManager;
        _isExiting = isExiting;
        _runOnUi = runOnUi;
    }

    public void OpenChatWindow(DeepChatContext context, IReadOnlyList<DeepChatTurn>? savedTurns)
    {
        if (_isExiting() || context is null) return;
        _runOnUi(() =>
        {
            IReadOnlyList<DeepChatTurn>? turns = savedTurns;
            if (turns is null && _chatHistoryStore.TryGet(context.Term, context.Topic, out SavedChatThread? saved) && saved is not null)
            {
                turns = saved.Turns;
                if (string.IsNullOrWhiteSpace(context.Topic) && !string.IsNullOrWhiteSpace(saved.Context.Topic))
                    context = context with { Topic = saved.Context.Topic };
            }

            string key = ChatHistoryStore.BuildKey(context.Term, context.Topic);
            foreach (DeepChatWindow existing in _openChatWindows)
            {
                if (!string.Equals(existing.ChatKey, key, StringComparison.OrdinalIgnoreCase)) continue;
                if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
                existing.Activate();
                return;
            }

            var win = new DeepChatWindow(context, _deepChatService, _settingsStore, _chatHistoryStore, turns)
            {
                Icon = ModeIconFactory.CreateWindowIcon(_settingsStore.Current.ActiveMode)
            };
            _openChatWindows.Add(win);
            win.Closed += OnChatWindowClosed;
            win.Show();
            win.Activate();
        });
    }

    public void ShowSettingsWindow(int tabIndex)
    {
        if (_isExiting()) return;
        _runOnUi(() =>
        {
            if (_settingsWindow is null)
            {
                _settingsWindow = new SettingsWindow(
                    _settingsStore, _wordsStore, _chatHistoryStore, _lookupService,
                    _debugLogStore, _localAiRuntimeManager, _localAiServerClient, tabIndex,
                    _dictionaryPackManager)
                {
                    Icon = ModeIconFactory.CreateWindowIcon(_settingsStore.Current.ActiveMode)
                };
                _settingsWindow.OpenSavedExplainCardRequested += OnOpenSavedExplainCardRequested;
                _settingsWindow.OpenSavedDictionaryCardRequested += OnOpenSavedDictionaryCardRequested;
                _settingsWindow.OpenSavedChatRequested += OnOpenSavedChatRequested;
                _settingsWindow.Closed += OnSettingsWindowClosed;
                _settingsWindow.Show();
            }
            else
            {
                _settingsWindow.SelectTab(tabIndex);
                if (_settingsWindow.WindowState == WindowState.Minimized)
                    _settingsWindow.WindowState = WindowState.Normal;
                if (!_settingsWindow.IsVisible)
                    _settingsWindow.Show();
            }

            _settingsWindow.Activate();
            _settingsWindow.Focus();
        });
    }

    public void ApplyModeIcon(UnfoldMode mode)
    {
        _runOnUi(() =>
        {
            if (_settingsWindow is null && _openChatWindows.Count == 0) return;
            System.Windows.Media.ImageSource icon = ModeIconFactory.CreateWindowIcon(mode);
            if (_settingsWindow is not null) _settingsWindow.Icon = icon;
            foreach (DeepChatWindow win in _openChatWindows) win.Icon = icon;
        });
    }

    public void CloseAll()
    {
        if (_openChatWindows.Count > 0)
        {
            DeepChatWindow[] chatWindows = _openChatWindows.ToArray();
            _openChatWindows.Clear();
            foreach (DeepChatWindow win in chatWindows)
            {
                win.Closed -= OnChatWindowClosed;
                win.Close();
            }
        }

        if (_settingsWindow is not null)
        {
            _settingsWindow.OpenSavedExplainCardRequested -= OnOpenSavedExplainCardRequested;
            _settingsWindow.OpenSavedDictionaryCardRequested -= OnOpenSavedDictionaryCardRequested;
            _settingsWindow.OpenSavedChatRequested -= OnOpenSavedChatRequested;
            _settingsWindow.Closed -= OnSettingsWindowClosed;
            _settingsWindow.Close();
            _settingsWindow = null;
        }
    }

    private void OnChatWindowClosed(object? sender, EventArgs e)
    {
        if (sender is DeepChatWindow win)
        {
            win.Closed -= OnChatWindowClosed;
            _openChatWindows.Remove(win);
        }
    }

    private void OnOpenSavedChatRequested(SavedChatThread thread)
    {
        if (thread is not null) OpenChatWindow(thread.Context, thread.Turns);
    }

    private void OnOpenSavedExplainCardRequested(WordRecordHeader header, ExplainSnapshotPayload payload, ScreenPoint anchor)
    {
        if (_isExiting()) return;
        _runOnUi(() => _popupStackManager.ShowSavedPinnedCard(header, payload, anchor));
    }

    private void OnOpenSavedDictionaryCardRequested(WordRecordHeader header, DictionarySnapshotPayload payload, ScreenPoint anchor)
    {
        if (_isExiting()) return;
        _runOnUi(() => _dictionaryPopupManager.ShowSavedPinnedCard(header, payload, anchor));
    }

    private void OnSettingsWindowClosed(object? sender, EventArgs e)
    {
        if (_settingsWindow is not null)
        {
            _settingsWindow.OpenSavedExplainCardRequested -= OnOpenSavedExplainCardRequested;
            _settingsWindow.OpenSavedDictionaryCardRequested -= OnOpenSavedDictionaryCardRequested;
            _settingsWindow.OpenSavedChatRequested -= OnOpenSavedChatRequested;
            _settingsWindow.Closed -= OnSettingsWindowClosed;
            _settingsWindow = null;
        }
    }
}
