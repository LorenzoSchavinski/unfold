using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Unfold.Capture;
using Unfold.Dictionary;
using Unfold.Models;
using Unfold.Overlays;
using Unfold.Providers;
using Unfold.Services;
using Unfold.Storage;
using Unfold.UI.Dictionary;
using Unfold.UI.Views;
using static Unfold.UI.GeneralSettingsHelper;

namespace Unfold.UI;

public partial class GeneralSettingsView : UserControl, IDisposable
{
    private const int MinHoverTriggerDelayMs = 80;
    private const int MaxHoverTriggerDelayMs = 800;
    private const int MinLockSpeedMs = 250;
    private const int MaxLockSpeedMs = 1200;

    private readonly SettingsStore _settingsStore;
    private readonly UnfoldLookupService _lookupService;
    private readonly LocalAiSettingsPanel _localAiPanel;
    private readonly DictionarySettingsPanel _dictionaryPanel;
    private readonly ShortcutsSettingsPanel _shortcutsPanel;
    private readonly DragCompletedEventHandler _sliderDragCompletedHandler;
    private readonly CancellationTokenSource _modelRefreshCts = new();

    private bool _isLoading;
    private bool _isUpdatingSettings;
    private bool _isDisposed;
    private bool _needsRefresh;
    private HashSet<string>? _installedOcrTags;

    public GeneralSettingsView(
        SettingsStore settingsStore,
        UnfoldLookupService lookupService,
        LocalAiRuntimeManager localAiRuntimeManager,
        LocalAiServerClient localAiServerClient,
        DictionaryPackManager dictionaryPackManager)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _lookupService = lookupService ?? throw new ArgumentNullException(nameof(lookupService));
        ArgumentNullException.ThrowIfNull(localAiRuntimeManager);
        ArgumentNullException.ThrowIfNull(localAiServerClient);
        _sliderDragCompletedHandler = Slider_DragCompleted;

        _isLoading = true;
        try
        {
            InitializeComponent();
            _localAiPanel = new LocalAiSettingsPanel(_settingsStore, localAiRuntimeManager, localAiServerClient);
            LocalAiPanelHost.Content = _localAiPanel;
            _dictionaryPanel = new DictionarySettingsPanel(_settingsStore, dictionaryPackManager);
            DictionaryPanelHost.Content = _dictionaryPanel;
            _shortcutsPanel = new ShortcutsSettingsPanel(_settingsStore);
            ShortcutsPanelHost.Content = _shortcutsPanel;
            CliModelCache cachedModels = CliModelCatalog.LoadCached();
            ClaudeModelComboBox.ItemsSource = cachedModels.ClaudeModels;
            CodexModelComboBox.ItemsSource = cachedModels.CodexModels;
            EffortComboBox.ItemsSource = ProviderModelCatalog.EffortLevels;
            OutputLanguageComboBox.ItemsSource = ProviderModelCatalog.OutputLanguages;
            TranslateLanguageComboBox.ItemsSource = ProviderModelCatalog.TranslateLanguages;
            PopulateReadingLanguages();

            HoverTriggerDelaySlider.AddHandler(Thumb.DragCompletedEvent, _sliderDragCompletedHandler);
            HoverLockSpeedSlider.AddHandler(Thumb.DragCompletedEvent, _sliderDragCompletedHandler);
            _settingsStore.SettingsChanged += OnSettingsChanged;

            ApplySettingsToUi(_settingsStore.Current);
            RefreshProviderAvailability();
            _ = RefreshCliModelsAsync();
        }
        finally
        {
            _isLoading = false;
        }
    }

    public void OnActivated()
    {
        if (_isDisposed) return;
        PopulateReadingLanguages();
        if (_needsRefresh)
        {
            _needsRefresh = false;
            ApplySettingsToUi(_settingsStore.Current);
        }
        RefreshProviderAvailability();
    }

    public void Dispose()
    {
        if (_isDisposed) return;

        if (!_isLoading && !_needsRefresh)
        {
            CommitModelText(ClaudeModelComboBox);
            CommitModelText(CodexModelComboBox);
        }

        _isDisposed = true;
        _modelRefreshCts.Cancel();
        _modelRefreshCts.Dispose();
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        HoverTriggerDelaySlider.RemoveHandler(Thumb.DragCompletedEvent, _sliderDragCompletedHandler);
        HoverLockSpeedSlider.RemoveHandler(Thumb.DragCompletedEvent, _sliderDragCompletedHandler);
        LocalAiPanelHost.Content = null;
        _localAiPanel.Dispose();
        DictionaryPanelHost.Content = null;
        _dictionaryPanel.Dispose();
        ShortcutsPanelHost.Content = null;
        _shortcutsPanel.Dispose();
    }

    private void PopulateReadingLanguages()
    {
        IReadOnlyList<(string Tag, string DisplayName)> installed = WinRtOcrCapture.GetInstalledLanguages();
        var currentTags = new HashSet<string>(installed.Select(static l => l.Tag), StringComparer.OrdinalIgnoreCase);
        bool changed = _installedOcrTags is not null && !_installedOcrTags.SetEquals(currentTags);

        if (_installedOcrTags is not null && !changed) return;

        if (changed) WinRtOcrCapture.ClearEngineCache();
        _installedOcrTags = currentTags;

        var options = new List<OcrLanguageOption>(installed.Count + 2) { new("Auto", "Auto (Windows default)") };
        foreach ((string tag, string displayName) in installed)
        {
            options.Add(new OcrLanguageOption(tag, string.IsNullOrWhiteSpace(displayName) ? tag : $"{displayName} ({tag})"));
        }
        options.Add(new(OpenWindowsLanguageSettingsTag, "+ Add another language (Windows Settings)..."));

        bool wasLoading = _isLoading;
        _isLoading = true;
        try
        {
            ReadingLanguageComboBox.ItemsSource = options;
            SelectReadingLanguage(ReadingLanguageComboBox, _settingsStore.Current.ReadingLanguage);
        }
        finally
        {
            _isLoading = wasLoading;
        }

        OcrLanguagesHintText.Text = BuildOcrLanguagesHint(installed);
    }

    private void OnSettingsChanged(AppSettings s)
    {
        if (_isDisposed) return;
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(() => OnSettingsChanged(s));
            return;
        }
        if (!IsVisible) { _needsRefresh = true; return; }

        AppSettings current = _settingsStore.Current;
        if (_isUpdatingSettings)
        {
            UpdateShortcutsHint(current);
            return;
        }

        ApplySettingsToUi(current);
    }

    private void ApplySettingsToUi(AppSettings s)
    {
        _isLoading = true;
        try
        {
            ProviderComboBox.SelectedIndex = IndexOf(GeneralSettingsHelper.Providers, s.Provider);
            UpdateLocalAiPanelVisibility(s.Provider);
            SetEditableComboText(ClaudeModelComboBox, s.ClaudeModel);
            SetEditableComboText(CodexModelComboBox, s.CodexModel);
            SelectStringItem(EffortComboBox, s.EffortLevel);
            SpeedModeComboBox.SelectedIndex = IndexOf(SpeedTiers, s.SpeedTier);
            AllowWebSearchCheckBox.IsChecked = s.AllowWebSearch;

            SelectReadingLanguage(ReadingLanguageComboBox, s.ReadingLanguage);
            SelectStringItem(OutputLanguageComboBox, s.OutputLanguage);
            SelectStringItem(TranslateLanguageComboBox, s.TranslateLanguage);
            ShowTranslateToggleCheckBox.IsChecked = s.ShowTranslateToggle;

            HoverModifierComboBox.SelectedIndex = IndexOf(HoverModifiers, s.HoverModifier);
            int triggerDelay = ClampMs(s.HoverTriggerDelayMs, MinHoverTriggerDelayMs, MaxHoverTriggerDelayMs);
            HoverTriggerDelaySlider.Value = triggerDelay;
            HoverTriggerDelayValueText.Text = $"{triggerDelay} ms";

            AutoPinCheckBox.IsChecked = s.AutoPinEnabled;
            int lockDelay = ClampMs(s.HoverLockDelayMs, MinLockSpeedMs, MaxLockSpeedMs);
            HoverLockSpeedSlider.Value = lockDelay;
            HoverLockSpeedValueText.Text = $"{lockDelay} ms";

            PreloadNestedTermsCheckBox.IsChecked = s.PreloadNestedTerms;
            ShowQuickExampleCheckBox.IsChecked = s.ShowQuickExample;
            ShowAskDeeperButtonCheckBox.IsChecked = s.ShowAskDeeperButton;
            ShowOfficialDocsLinkCheckBox.IsChecked = s.ShowOfficialDocsLink;
            StartWithWindowsCheckBox.IsChecked = StartupRegistrationService.IsEnabled();
            UpdateShortcutsHint(s);
            _dictionaryPanel.RefreshFromSettings();
            _shortcutsPanel.RefreshFromSettings();
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void UpdateShortcutsHint(AppSettings s)
    {
        string sel = string.IsNullOrWhiteSpace(s.SelectionShortcutDisplay) ? AppSettings.DefaultSelectionShortcutDisplay : s.SelectionShortcutDisplay.Trim();
        ShortcutsHintText.Text = $"Hold {s.HoverModifier} + hover \u00B7 {sel} + drag a box";
    }

    private void RefreshProviderAvailability()
    {
        IReadOnlyList<ProviderAvailability> list = _lookupService.GetProviderAvailabilities();
        ApplyAvailabilityIndicator(ClaudeStatusPanel, ClaudeStatusDot, ClaudeStatusText, list.FirstOrDefault(static i => i.Kind == AiProviderKind.ClaudeCli), "Claude");
        ApplyAvailabilityIndicator(CodexStatusPanel, CodexStatusDot, CodexStatusText, list.FirstOrDefault(static i => i.Kind == AiProviderKind.CodexCli), "Codex");
    }

    private void UpdateSettings(Func<AppSettings, AppSettings> updater)
    {
        if (_isLoading || _isDisposed) return;

        _isUpdatingSettings = true;
        try
        {
            _settingsStore.Update(current => updater(current).Sanitize());
        }
        finally
        {
            _isUpdatingSettings = false;
        }
    }

    private void EnumComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || sender is not ComboBox cb || cb.SelectedIndex < 0) return;

        int i = cb.SelectedIndex;
        if (ReferenceEquals(cb, ProviderComboBox) && i < GeneralSettingsHelper.Providers.Length)
        {
            AiProviderKind provider = GeneralSettingsHelper.Providers[i];
            UpdateLocalAiPanelVisibility(provider);
            UpdateSettings(s => s with { Provider = provider });
        }
        else if (ReferenceEquals(cb, SpeedModeComboBox) && i < SpeedTiers.Length)
            UpdateSettings(s => s with { SpeedTier = SpeedTiers[i] });
        else if (ReferenceEquals(cb, HoverModifierComboBox) && i < HoverModifiers.Length)
            UpdateSettings(s => s with { HoverModifier = HoverModifiers[i] });
    }

    private async Task RefreshCliModelsAsync()
    {
        try
        {
            CliModelCache updated = await Task.Run(() => CliModelCatalog.RefreshAsync(_modelRefreshCts.Token), _modelRefreshCts.Token);
            if (_isDisposed || Dispatcher.HasShutdownStarted) return;

            await Dispatcher.InvokeAsync(() =>
            {
                if (_isDisposed) return;
                bool wasLoading = _isLoading;
                _isLoading = true;
                try
                {
                    UpdateModelComboItems(ClaudeModelComboBox, updated.ClaudeModels, _settingsStore.Current.ClaudeModel);
                    UpdateModelComboItems(CodexModelComboBox, updated.CodexModels, _settingsStore.Current.CodexModel);
                }
                finally { _isLoading = wasLoading; }
            });
        }
        catch (OperationCanceledException) { }
    }

    private void UpdateLocalAiPanelVisibility(AiProviderKind provider) =>
        ApplyProviderRowVisibility(provider, LocalAiPanelHost, AiEngineDivider, ClaudeModelRow, CodexModelRow, EffortRow, SpeedModeRow, WebSearchOptionPanel);

    private void StringComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || sender is not ComboBox cb || cb.SelectedItem is not string val) return;

        if (ReferenceEquals(cb, EffortComboBox))
            UpdateSettings(s => s with { EffortLevel = val });
        else if (ReferenceEquals(cb, OutputLanguageComboBox))
            UpdateSettings(s => s with { OutputLanguage = val });
        else if (ReferenceEquals(cb, TranslateLanguageComboBox))
            UpdateSettings(s => s with { TranslateLanguage = val });
    }

    private void ReadingLanguageComboBox_DropDownOpened(object? sender, EventArgs e)
    {
        if (!_isDisposed) PopulateReadingLanguages();
    }

    private void ReadingLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || ReadingLanguageComboBox.SelectedItem is not OcrLanguageOption opt) return;

        if (string.Equals(opt.Tag, OpenWindowsLanguageSettingsTag, StringComparison.Ordinal))
        {
            bool wasLoading = _isLoading;
            _isLoading = true;
            try
            {
                SelectReadingLanguage(ReadingLanguageComboBox, _settingsStore.Current.ReadingLanguage);
            }
            finally
            {
                _isLoading = wasLoading;
            }

            OpenWindowsLanguageSettings();
            return;
        }

        UpdateSettings(s => s with { ReadingLanguage = opt.Tag });
    }

    private void ModelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isLoading && !_isDisposed && sender is ComboBox cb && e.AddedItems.Count > 0 && e.AddedItems[0] is string selected)
            SaveModel(cb, selected);
    }

    private void ModelComboBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is ComboBox cb) CommitModelText(cb);
    }

    private void ModelComboBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is ComboBox cb && !cb.IsDropDownOpen)
        {
            CommitModelText(cb);
            e.Handled = true;
        }
    }

    private void CommitModelText(ComboBox cb)
    {
        if (_isLoading || _isDisposed) return;

        string candidate = cb.Text.Trim();
        if (string.IsNullOrEmpty(candidate))
        {
            bool isClaude = ReferenceEquals(cb, ClaudeModelComboBox);
            SetEditableComboText(cb, isClaude ? _settingsStore.Current.ClaudeModel : _settingsStore.Current.CodexModel);
            return;
        }

        SaveModel(cb, candidate);
    }

    private void SaveModel(ComboBox cb, string model)
    {
        string trimmed = model.Trim();
        if (string.IsNullOrEmpty(trimmed)) return;

        bool isClaude = ReferenceEquals(cb, ClaudeModelComboBox);
        string current = isClaude ? _settingsStore.Current.ClaudeModel : _settingsStore.Current.CodexModel;
        if (!string.Equals(current, trimmed, StringComparison.Ordinal))
            UpdateSettings(s => isClaude ? s with { ClaudeModel = trimmed } : s with { CodexModel = trimmed });
    }

    private void HoverTriggerDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (HoverTriggerDelayValueText is not null)
            HoverTriggerDelayValueText.Text = $"{ClampMs(e.NewValue, MinHoverTriggerDelayMs, MaxHoverTriggerDelayMs)} ms";
    }

    private void HoverLockSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (HoverLockSpeedValueText is not null)
            HoverLockSpeedValueText.Text = $"{ClampMs(e.NewValue, MinLockSpeedMs, MaxLockSpeedMs)} ms";
    }

    private void Slider_DragCompleted(object sender, DragCompletedEventArgs e) => CommitSlider(sender);
    private void Slider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => CommitSlider(sender);
    private void Slider_PreviewKeyUp(object sender, KeyEventArgs e) => CommitSlider(sender);

    private void CommitSlider(object sender)
    {
        if (_isLoading || _isDisposed) return;

        if (ReferenceEquals(sender, HoverTriggerDelaySlider))
        {
            int ms = ClampMs(HoverTriggerDelaySlider.Value, MinHoverTriggerDelayMs, MaxHoverTriggerDelayMs);
            if (ms != _settingsStore.Current.HoverTriggerDelayMs) UpdateSettings(s => s with { HoverTriggerDelayMs = ms });
        }
        else if (ReferenceEquals(sender, HoverLockSpeedSlider))
        {
            int ms = ClampMs(HoverLockSpeedSlider.Value, MinLockSpeedMs, MaxLockSpeedMs);
            if (ms != _settingsStore.Current.HoverLockDelayMs) UpdateSettings(s => s with { HoverLockDelayMs = ms });
        }
    }

    private void ToggleCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb) return;

        bool on = cb.IsChecked == true;
        if (ReferenceEquals(cb, AllowWebSearchCheckBox)) UpdateSettings(s => s with { AllowWebSearch = on });
        else if (ReferenceEquals(cb, ShowTranslateToggleCheckBox)) UpdateSettings(s => s with { ShowTranslateToggle = on });
        else if (ReferenceEquals(cb, PreloadNestedTermsCheckBox)) UpdateSettings(s => s with { PreloadNestedTerms = on });
        else if (ReferenceEquals(cb, AutoPinCheckBox)) UpdateSettings(s => s with { AutoPinEnabled = on });
        else if (ReferenceEquals(cb, ShowQuickExampleCheckBox)) UpdateSettings(s => s with { ShowQuickExample = on });
        else if (ReferenceEquals(cb, ShowAskDeeperButtonCheckBox)) UpdateSettings(s => s with { ShowAskDeeperButton = on });
        else if (ReferenceEquals(cb, ShowOfficialDocsLinkCheckBox)) UpdateSettings(s => s with { ShowOfficialDocsLink = on });
    }

    private void StartWithWindowsCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _isDisposed) return;

        bool wantEnabled = StartWithWindowsCheckBox.IsChecked == true;
        if (StartupRegistrationService.TrySetEnabled(wantEnabled, out string? errorMessage))
        {
            StartupStatusText.Text = string.Empty;
            StartupStatusText.Visibility = Visibility.Collapsed;
            UpdateSettings(s => s with { StartWithWindows = wantEnabled });
            return;
        }

        _isLoading = true;
        try { StartWithWindowsCheckBox.IsChecked = !wantEnabled; }
        finally { _isLoading = false; }

        StartupStatusText.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
        StartupStatusText.Text = errorMessage ?? string.Empty;
        StartupStatusText.Visibility = Visibility.Visible;
    }
}
