using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Unfold.Dictionary;
using Unfold.Models;
using Unfold.Overlays;
using Unfold.Providers;
using Unfold.Services;
using Unfold.Storage;
using Unfold.UI.Views;

namespace Unfold.UI;

public partial class SettingsWindow : Window
{
    private readonly SettingsStore _settingsStore;
    private readonly GeneralSettingsView _generalView;
    private readonly AppearanceSettingsView _appearanceView;
    private readonly KnownWordsView _knownWordsView;
    private readonly DebugLogView _debugView;
    private readonly FirstRunBanner _firstRunBanner;

    private bool _isClosed;
    private bool _showingGuide;
    private bool _reopenedGuideFromHelp;
    private int _activeTabIndex;

    public event Action<UnfoldDefinition, string?, ScreenPoint>? OpenSavedCardRequested;
    public event Action<SavedChatThread>? OpenSavedChatRequested;

    public SettingsWindow(
        SettingsStore settingsStore,
        KnownWordsStore knownWordsStore,
        DefinitionCacheStore cacheStore,
        ChatHistoryStore chatHistoryStore,
        UnfoldLookupService lookupService,
        DebugLogStore debugLogStore,
        LocalAiRuntimeManager localAiRuntimeManager,
        LocalAiServerClient localAiServerClient,
        int initialTabIndex,
        DictionaryPackManager dictionaryPackManager)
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

        if (chatHistoryStore is null)
        {
            throw new ArgumentNullException(nameof(chatHistoryStore));
        }

        if (lookupService is null)
        {
            throw new ArgumentNullException(nameof(lookupService));
        }

        if (debugLogStore is null)
        {
            throw new ArgumentNullException(nameof(debugLogStore));
        }

        if (localAiRuntimeManager is null)
        {
            throw new ArgumentNullException(nameof(localAiRuntimeManager));
        }

        if (localAiServerClient is null)
        {
            throw new ArgumentNullException(nameof(localAiServerClient));
        }

        if (dictionaryPackManager is null)
        {
            throw new ArgumentNullException(nameof(dictionaryPackManager));
        }

        InitializeComponent();

        _settingsStore = settingsStore;
        _firstRunBanner = new FirstRunBanner(settingsStore, lookupService);
        _firstRunBanner.DismissRequested += OnGuideDismissRequested;
        WelcomeHost.Content = _firstRunBanner;

        _generalView = new GeneralSettingsView(settingsStore, lookupService, localAiRuntimeManager, localAiServerClient, dictionaryPackManager);
        _appearanceView = new AppearanceSettingsView(settingsStore);
        _knownWordsView = new KnownWordsView(knownWordsStore, cacheStore, settingsStore, chatHistoryStore);
        _knownWordsView.OpenSavedCardRequested += OnKnownWordsOpenSavedCardRequested;
        _knownWordsView.OpenSavedChatRequested += OnKnownWordsOpenSavedChatRequested;
        _debugView = new DebugLogView(settingsStore, debugLogStore);

        ContentHost.Children.Add(_generalView);
        ContentHost.Children.Add(_appearanceView);
        ContentHost.Children.Add(_knownWordsView);
        ContentHost.Children.Add(_debugView);

        _settingsStore.SettingsChanged += OnSettingsChanged;
        Activated += OnWindowActivated;
        RefreshModeButton();

        _activeTabIndex = initialTabIndex is >= 0 and <= 3 ? initialTabIndex : 0;
        if ((!settingsStore.Current.HasCompletedFirstRun || !_firstRunBanner.HasAnyProviderReady())
            && initialTabIndex == 0)
        {
            ShowGuide(reopenedFromHelp: false);
        }
        else
        {
            SelectTab(initialTabIndex);
        }
    }

    public void SelectTab(int tabIndex)
    {
        if (_isClosed)
        {
            return;
        }

        if (_showingGuide)
        {
            _showingGuide = false;
            _reopenedGuideFromHelp = false;
            WelcomeHost.Visibility = Visibility.Collapsed;
            ContentHost.Visibility = Visibility.Visible;
            ApplyTabButtonState(GuideTabButton, false);

            if (!_settingsStore.Current.HasCompletedFirstRun)
            {
                _settingsStore.Update(static s => s with { HasCompletedFirstRun = true });
            }
        }

        int activeIndex = tabIndex is >= 0 and <= 3 ? tabIndex : 0;
        _activeTabIndex = activeIndex;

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

    private void ShowGuide(bool reopenedFromHelp)
    {
        if (_isClosed)
        {
            return;
        }

        _showingGuide = true;
        _reopenedGuideFromHelp = reopenedFromHelp;
        _firstRunBanner.RefreshState(reopenedFromHelp);

        WelcomeHost.Visibility = Visibility.Visible;
        ContentHost.Visibility = Visibility.Collapsed;

        ApplyTabButtonState(GeneralTabButton, false);
        ApplyTabButtonState(AppearanceTabButton, false);
        ApplyTabButtonState(KnownWordsTabButton, false);
        ApplyTabButtonState(DebugTabButton, false);
        ApplyTabButtonState(GuideTabButton, true);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowChromeHelper.ApplyThemeTitleBar(this, _settingsStore.Current.Appearance);
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        Activated -= OnWindowActivated;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        _firstRunBanner.DismissRequested -= OnGuideDismissRequested;
        _knownWordsView.OpenSavedCardRequested -= OnKnownWordsOpenSavedCardRequested;
        _knownWordsView.OpenSavedChatRequested -= OnKnownWordsOpenSavedChatRequested;
        _generalView.Dispose();
        _appearanceView.Dispose();
        _knownWordsView.Dispose();
        _debugView.Dispose();
        WelcomeHost.Content = null;
        ContentHost.Children.Clear();
        base.OnClosed(e);
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (!_isClosed && !_showingGuide && _activeTabIndex == 0)
        {
            _generalView.OnActivated();
        }
    }

    private void OnSettingsChanged(AppSettings updated)
    {
        if (_isClosed)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted)
            {
                _ = Dispatcher.BeginInvoke(new Action(ApplySettingsUpdate));
            }

            return;
        }

        ApplySettingsUpdate();
    }

    private void ApplySettingsUpdate()
    {
        if (_isClosed)
        {
            return;
        }

        WindowChromeHelper.ApplyThemeTitleBar(this, _settingsStore.Current.Appearance);
        RefreshModeButton();
        if (_showingGuide)
        {
            _firstRunBanner.RefreshState(_reopenedGuideFromHelp);
        }
    }

    private void ApplyTabButtonState(Button button, bool isActive)
    {
        if (isActive)
        {
            button.SetResourceReference(BackgroundProperty, "SurfaceElevatedBrush");
            button.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
            button.FontWeight = FontWeights.SemiBold;
            return;
        }

        if (ReferenceEquals(button, GuideTabButton))
        {
            button.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        }
        else
        {
            button.Background = Brushes.Transparent;
        }

        button.SetResourceReference(ForegroundProperty, "TextSecondaryBrush");
        button.FontWeight = FontWeights.Normal;
    }

    private void RefreshModeButton()
    {
        UnfoldMode mode = _settingsStore.Current.ActiveMode;
        ModePalette palette = ModeVisuals.Get(mode);
        UnfoldMode nextMode = mode == UnfoldMode.Explain ? UnfoldMode.Dictionary : UnfoldMode.Explain;
        ModePalette nextPalette = ModeVisuals.Get(nextMode);

        ModeLogoImage.Source = ModeIconFactory.CreateSealIcon(mode);
        ModeLabelText.Text = palette.Label;
        string description = $"{palette.Label} mode. Click to switch to {nextPalette.Label}.";
        ModeToggleButton.ToolTip = description;
        AutomationProperties.SetName(ModeToggleButton, description);
    }

    private void ModeToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isClosed)
        {
            return;
        }

        _settingsStore.Update(static s => s with
        {
            ActiveMode = s.ActiveMode == UnfoldMode.Explain ? UnfoldMode.Dictionary : UnfoldMode.Explain,
        });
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

    private void GuideTabButton_Click(object sender, RoutedEventArgs e)
    {
        if (_showingGuide)
        {
            SelectTab(_activeTabIndex);
            return;
        }

        ShowGuide(reopenedFromHelp: true);
    }

    private void OnGuideDismissRequested()
    {
        SelectTab(_activeTabIndex);
    }

    private void OnKnownWordsOpenSavedCardRequested(UnfoldDefinition definition, string? sourceAppTitle, ScreenPoint anchor)
    {
        OpenSavedCardRequested?.Invoke(definition, sourceAppTitle, anchor);
    }

    private void OnKnownWordsOpenSavedChatRequested(SavedChatThread thread)
    {
        OpenSavedChatRequested?.Invoke(thread);
    }
}
