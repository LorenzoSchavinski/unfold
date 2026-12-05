using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Unfold.Services;
using Unfold.Storage;
using Unfold.UI.Views;

namespace Unfold.UI;

public partial class SettingsWindow : Window
{
    private readonly GeneralSettingsView _generalView;
    private readonly AppearanceSettingsView _appearanceView;
    private readonly KnownWordsView _knownWordsView;
    private readonly DebugLogView _debugView;

    private bool _isClosed;

    public SettingsWindow(
        SettingsStore settingsStore,
        KnownWordsStore knownWordsStore,
        DefinitionCacheStore cacheStore,
        UnfoldLookupService lookupService,
        DebugLogStore debugLogStore,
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

        if (debugLogStore is null)
        {
            throw new ArgumentNullException(nameof(debugLogStore));
        }

        InitializeComponent();

        _generalView = new GeneralSettingsView(settingsStore, lookupService);
        _appearanceView = new AppearanceSettingsView(settingsStore);
        _knownWordsView = new KnownWordsView(knownWordsStore, cacheStore);
        _debugView = new DebugLogView(settingsStore, debugLogStore);

        ContentHost.Children.Add(_generalView);
        ContentHost.Children.Add(_appearanceView);
        ContentHost.Children.Add(_knownWordsView);
        ContentHost.Children.Add(_debugView);

        SelectTab(initialTabIndex);
    }

    public void SelectTab(int tabIndex)
    {
        if (_isClosed)
        {
            return;
        }

        int activeIndex = tabIndex is >= 0 and <= 3 ? tabIndex : 0;

        _generalView.Visibility = activeIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        _appearanceView.Visibility = activeIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        _knownWordsView.Visibility = activeIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        _debugView.Visibility = activeIndex == 3 ? Visibility.Visible : Visibility.Collapsed;

        ApplyTabButtonState(GeneralTabButton, activeIndex == 0);
        ApplyTabButtonState(AppearanceTabButton, activeIndex == 1);
        ApplyTabButtonState(KnownWordsTabButton, activeIndex == 2);
        ApplyTabButtonState(DebugTabButton, activeIndex == 3);

        switch (activeIndex)
        {
            case 0:
                _generalView.OnActivated();
                break;
            case 1:
                _appearanceView.OnActivated();
                break;
            case 2:
                _knownWordsView.OnActivated();
                break;
            case 3:
                _debugView.OnActivated();
                break;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        _generalView.Dispose();
        _appearanceView.Dispose();
        _knownWordsView.Dispose();
        _debugView.Dispose();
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

    private void AppearanceTabButton_Click(object sender, RoutedEventArgs e)
    {
        SelectTab(1);
    }

    private void KnownWordsTabButton_Click(object sender, RoutedEventArgs e)
    {
        SelectTab(2);
    }

    private void DebugTabButton_Click(object sender, RoutedEventArgs e)
    {
        SelectTab(3);
    }
}
