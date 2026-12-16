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
    private sealed record FeatureCard(string Badge, string Title, string Description);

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

        FeatureCards.ItemsSource = new FeatureCard[]
        {
            new($"Hold {hoverKey} + Hover", "Unfold any word",
                "Point at a word in any app, chat, browser, or PDF to get a short explanation in context."),
            new(selectionShortcut, "Explain a phrase",
                "Highlight a full phrase or tricky line anywhere and press the shortcut to explain it."),
            new("Rest or Pin", "Lock & stack deeper",
                "Keep your pointer on a card (or click Pin) to lock it open, then hover underlined words inside it to keep unfolding."),
            new("Save · Translate", "Adapt as you learn",
                "Click Save on words you want to keep for offline review, or tap the language pill for instant translation."),
        };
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
