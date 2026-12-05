using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Unfold.Services;
using Unfold.Storage;

namespace Unfold.UI;

public partial class SettingsWindow : Window
{
    private readonly GeneralSettingsView _generalView;
    private readonly KnownWordsView _knownWordsView;

    private bool _isClosed;

    public SettingsWindow(
        SettingsStore settingsStore,
        KnownWordsStore knownWordsStore,
        DefinitionCacheStore cacheStore,
        UnfoldLookupService lookupService,
        int initialTabIndex = 0)
    {
        if (settingsStore is null)
        {
            throw new ArgumentNullException(nameof(settingsStore));
        }

        if (knownWordsStore is null)
        {
            throw new ArgumentNullException(nameof(knownWordsStore));
        }

        if (cacheStore is null)
        {
            throw new ArgumentNullException(nameof(cacheStore));
        }

        if (lookupService is null)
        {
            throw new ArgumentNullException(nameof(lookupService));
        }

        InitializeComponent();

        _generalView = new GeneralSettingsView(settingsStore, lookupService);
        _knownWordsView = new KnownWordsView(knownWordsStore, cacheStore);

        ContentHost.Children.Add(_generalView);
        ContentHost.Children.Add(_knownWordsView);

        SelectTab(initialTabIndex);
    }

    public void SelectTab(int tabIndex)
    {
        if (_isClosed)
        {
            return;
        }

        int activeIndex = tabIndex == 1 ? 1 : 0;

        _generalView.Visibility = activeIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        _knownWordsView.Visibility = activeIndex == 1 ? Visibility.Visible : Visibility.Collapsed;

        ApplyTabButtonState(GeneralTabButton, activeIndex == 0);
        ApplyTabButtonState(KnownWordsTabButton, activeIndex == 1);

        if (activeIndex == 0)
        {
            _generalView.OnActivated();
        }
        else
        {
            _knownWordsView.OnActivated();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        _generalView.Dispose();
        _knownWordsView.Dispose();
        ContentHost.Children.Clear();
        base.OnClosed(e);
    }

    private static void ApplyTabButtonState(Button button, bool isActive)
    {
        if (isActive)
        {
            button.SetResourceReference(BackgroundProperty, "SurfaceElevatedBrush");
            button.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
            button.FontWeight = FontWeights.SemiBold;
        }
        else
        {
            button.Background = Brushes.Transparent;
            button.SetResourceReference(ForegroundProperty, "TextSecondaryBrush");
            button.FontWeight = FontWeights.Normal;
        }
    }

    private void GeneralTabButton_Click(object sender, RoutedEventArgs e)
    {
        SelectTab(0);
    }

    private void KnownWordsTabButton_Click(object sender, RoutedEventArgs e)
    {
        SelectTab(1);
    }
}
