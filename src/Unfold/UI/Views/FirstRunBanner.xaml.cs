using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Unfold.Models;
using Unfold.Services;
using Unfold.Storage;

namespace Unfold.UI.Views;

public sealed partial class FirstRunBanner : UserControl
{
    private readonly SettingsStore _settingsStore;
    private readonly UnfoldLookupService _lookupService;

    public event Action? DismissRequested;

    public FirstRunBanner(SettingsStore settingsStore, UnfoldLookupService lookupService)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _lookupService = lookupService ?? throw new ArgumentNullException(nameof(lookupService));
        InitializeComponent();
        RefreshState();
    }

    public bool HasAnyProviderReady()
        => _lookupService.GetProviderAvailabilities().Any(static p => p.IsAvailable);

    public void RefreshState(bool reopenedFromHelp = false)
    {
        bool anyProviderReady = HasAnyProviderReady();
        AppSettings settings = _settingsStore.Current;

        string hoverKey = settings.HoverModifier.ToString();
        string selectionShortcut = string.IsNullOrWhiteSpace(settings.SelectionShortcutDisplay)
            ? "Ctrl+Shift+U"
            : settings.SelectionShortcutDisplay.Trim();
        string toggleShortcut = string.IsNullOrWhiteSpace(settings.LearningToggleShortcutDisplay)
            ? "Ctrl+Shift+L"
            : settings.LearningToggleShortcutDisplay.Trim();

        SetupNoticeBorder.Visibility = anyProviderReady ? Visibility.Collapsed : Visibility.Visible;
        TryItSection.Visibility = anyProviderReady ? Visibility.Visible : Visibility.Collapsed;

        HoverBadgeText.Text = $"Hold {hoverKey} + Hover";
        SelectionBadgeText.Text = selectionShortcut;
        TryPromptText.Text = $"Hold {hoverKey} and hover any word below, or highlight a phrase and press {selectionShortcut}:";
        GeneralTabDescText.Text = $"Turn Unfold on or off ({toggleShortcut}), change hover key, shortcut, AI model, speed, language, or start with Windows.";
        DismissButton.Content = reopenedFromHelp ? "Back to Settings" : "Start using Unfold";
    }

    private void DismissButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_settingsStore.Current.HasCompletedFirstRun)
        {
            _settingsStore.Update(static s => s with { HasCompletedFirstRun = true });
        }

        DismissRequested?.Invoke();
    }
}
