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
            ? AppSettings.DefaultSelectionShortcutDisplay
            : settings.SelectionShortcutDisplay.Trim();

        SetupNoticeBorder.Visibility = anyProviderReady ? Visibility.Collapsed : Visibility.Visible;
        TryItSection.Visibility = anyProviderReady ? Visibility.Visible : Visibility.Collapsed;

        HoverBadgeText.Text = $"Hold {hoverKey} + Hover";
        SelectionBadgeText.Text = selectionShortcut;
        TryPromptText.Text = $"Hold {hoverKey} and hover any word below, or press {selectionShortcut} and drag a box around a phrase:";
        GeneralTabDescText.Text = "Change your hover key, shortcut, AI engine, speed, language, or start with Windows.";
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
