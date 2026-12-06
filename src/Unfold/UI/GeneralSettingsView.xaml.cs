using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Shapes;
using Unfold.Capture;
using Unfold.Models;
using Unfold.Providers;
using Unfold.Services;
using Unfold.Storage;

namespace Unfold.UI;

public partial class GeneralSettingsView : UserControl, IDisposable
{
    private const int MinHoverTriggerDelayMs = 80;
    private const int MaxHoverTriggerDelayMs = 800;
    private const int MinLockSpeedMs = 250;
    private const int MaxLockSpeedMs = 1200;

    private static readonly AiProviderKind[] Providers = [AiProviderKind.Auto, AiProviderKind.ClaudeCli, AiProviderKind.CodexCli];
    private static readonly SpeedTierKind[] SpeedTiers = [SpeedTierKind.Default, SpeedTierKind.Fast, SpeedTierKind.Priority];
    private static readonly HoverModifierKey[] HoverModifiers = [HoverModifierKey.Alt, HoverModifierKey.Ctrl, HoverModifierKey.Shift];
    private static readonly LockMode[] LockModes = [LockMode.HoverHold, LockMode.ClickOrKey, LockMode.Both];

    private readonly SettingsStore _settingsStore;
    private readonly UnfoldLookupService _lookupService;
    private readonly DragCompletedEventHandler _sliderDragCompletedHandler;

    private bool _isLoading;
    private bool _isUpdatingSettings;
    private bool _isDisposed;
    private bool _needsRefresh;

    private sealed record OcrLanguageOption(string Tag, string Label)
    {
        public override string ToString() => Label;
    }

    public GeneralSettingsView(SettingsStore settingsStore, UnfoldLookupService lookupService)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _lookupService = lookupService ?? throw new ArgumentNullException(nameof(lookupService));
        _sliderDragCompletedHandler = Slider_DragCompleted;

        _isLoading = true;
        try
        {
            InitializeComponent();
            ClaudeModelComboBox.ItemsSource = ProviderModelCatalog.ClaudeModels;
            CodexModelComboBox.ItemsSource = ProviderModelCatalog.CodexModels;
            EffortComboBox.ItemsSource = ProviderModelCatalog.EffortLevels;
            OutputLanguageComboBox.ItemsSource = ProviderModelCatalog.OutputLanguages;
            TranslateLanguageComboBox.ItemsSource = ProviderModelCatalog.TranslateLanguages;
            PopulateReadingLanguages();

            HoverTriggerDelaySlider.AddHandler(Thumb.DragCompletedEvent, _sliderDragCompletedHandler);
            HoverLockSpeedSlider.AddHandler(Thumb.DragCompletedEvent, _sliderDragCompletedHandler);
            _settingsStore.SettingsChanged += OnSettingsChanged;

            ApplySettingsToUi(_settingsStore.Current);
            RefreshProviderAvailability();
        }
        finally
        {
            _isLoading = false;
        }
    }

    public void OnActivated()
    {
        if (_isDisposed) return;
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
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        HoverTriggerDelaySlider.RemoveHandler(Thumb.DragCompletedEvent, _sliderDragCompletedHandler);
        HoverLockSpeedSlider.RemoveHandler(Thumb.DragCompletedEvent, _sliderDragCompletedHandler);
    }

    private void PopulateReadingLanguages()
    {
        IReadOnlyList<(string Tag, string DisplayName)> installed = WinRtOcrCapture.GetInstalledLanguages();
        var options = new List<OcrLanguageOption>(installed.Count + 1) { new("Auto", "Auto (Windows default)") };
        foreach ((string tag, string displayName) in installed)
        {
            options.Add(new OcrLanguageOption(tag, string.IsNullOrWhiteSpace(displayName) ? tag : $"{displayName} ({tag})"));
        }

        ReadingLanguageComboBox.ItemsSource = options;
        if (installed.Count == 0)
        {
            OcrLanguagesHintText.Text = "No Windows OCR languages detected. Add a language in Windows Settings -> Language.";
            return;
        }

        string tags = string.Join(", ", installed.Select(static l => l.Tag));
        bool hasPt = installed.Any(static l => l.Tag.StartsWith("pt", StringComparison.OrdinalIgnoreCase));
        OcrLanguagesHintText.Text = hasPt
            ? $"Windows OCR installed: {tags}."
            : $"Windows OCR installed: {tags}. Add Portuguese in Windows Settings -> Language for Portuguese screen reading.";
    }

    private void OnSettingsChanged(AppSettings s)
    {
        if (_isDisposed) return;
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(new Action(() => OnSettingsChanged(s)));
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
            LearningModeCheckBox.IsChecked = s.LearningModeEnabled;
            ProviderComboBox.SelectedIndex = IndexOf(Providers, s.Provider);
            SetEditableComboText(ClaudeModelComboBox, s.ClaudeModel);
            SetEditableComboText(CodexModelComboBox, s.CodexModel);
            SelectStringItem(EffortComboBox, s.EffortLevel);
            SpeedModeComboBox.SelectedIndex = IndexOf(SpeedTiers, s.SpeedTier);

            SelectReadingLanguage(s.ReadingLanguage);
            SelectStringItem(OutputLanguageComboBox, s.OutputLanguage);
            SelectStringItem(TranslateLanguageComboBox, s.TranslateLanguage);
            ShowTranslateToggleCheckBox.IsChecked = s.ShowTranslateToggle;

            HoverModifierComboBox.SelectedIndex = IndexOf(HoverModifiers, s.HoverModifier);
            int triggerDelay = ClampMs(s.HoverTriggerDelayMs, MinHoverTriggerDelayMs, MaxHoverTriggerDelayMs);
            HoverTriggerDelaySlider.Value = triggerDelay;
            HoverTriggerDelayValueText.Text = $"{triggerDelay} ms";

            LockModeComboBox.SelectedIndex = IndexOf(LockModes, s.PopupLockMode, fallback: 2);
            int lockDelay = ClampMs(s.HoverLockDelayMs, MinLockSpeedMs, MaxLockSpeedMs);
            HoverLockSpeedSlider.Value = lockDelay;
            HoverLockSpeedValueText.Text = $"{lockDelay} ms";

            PreloadNestedTermsCheckBox.IsChecked = s.PreloadNestedTerms;
            DebugModeCheckBox.IsChecked = s.DebugModeEnabled;
            ShowQuickExampleCheckBox.IsChecked = s.ShowQuickExample;
            ShowAskDeeperButtonCheckBox.IsChecked = s.ShowAskDeeperButton;
            ShowOfficialDocsLinkCheckBox.IsChecked = s.ShowOfficialDocsLink;
            StartWithWindowsCheckBox.IsChecked = StartupRegistrationService.IsEnabled();
            UpdateShortcutsHint(s);
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void UpdateShortcutsHint(AppSettings s)
    {
        string sel = string.IsNullOrWhiteSpace(s.SelectionShortcutDisplay) ? "Ctrl+Shift+U" : s.SelectionShortcutDisplay.Trim();
        string tog = string.IsNullOrWhiteSpace(s.LearningToggleShortcutDisplay) ? "Ctrl+Shift+L" : s.LearningToggleShortcutDisplay.Trim();
        ShortcutsHintText.Text = $"Hold {s.HoverModifier} + hover \u00B7 {sel} (selection) \u00B7 {tog} (toggle on/off)";
    }

    private void RefreshProviderAvailability()
    {
        IReadOnlyList<ProviderAvailability> list = _lookupService.GetProviderAvailabilities();
        ApplyAvailabilityIndicator(ClaudeStatusPanel, ClaudeStatusDot, ClaudeStatusText, list.FirstOrDefault(static i => i.Kind == AiProviderKind.ClaudeCli), "Claude");
        ApplyAvailabilityIndicator(CodexStatusPanel, CodexStatusDot, CodexStatusText, list.FirstOrDefault(static i => i.Kind == AiProviderKind.CodexCli), "Codex");
    }

    private static void ApplyAvailabilityIndicator(FrameworkElement box, Ellipse dot, TextBlock label, ProviderAvailability? info, string fallback)
    {
        if (info is null)
        {
            dot.SetResourceReference(Shape.FillProperty, "TextMutedBrush");
            label.Text = $"{fallback}: Unavailable";
            box.ToolTip = null;
            return;
        }

        dot.SetResourceReference(Shape.FillProperty, info.IsAvailable ? "AccentMintBrush" : "TextMutedBrush");
        label.Text = info.IsAvailable ? $"{info.DisplayName}: Detected" : $"{info.DisplayName}: Not detected";
        box.ToolTip = info.StatusDetail;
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
        if (ReferenceEquals(cb, ProviderComboBox) && i < Providers.Length)
            UpdateSettings(s => s with { Provider = Providers[i] });
        else if (ReferenceEquals(cb, SpeedModeComboBox) && i < SpeedTiers.Length)
            UpdateSettings(s => s with { SpeedTier = SpeedTiers[i] });
        else if (ReferenceEquals(cb, HoverModifierComboBox) && i < HoverModifiers.Length)
            UpdateSettings(s => s with { HoverModifier = HoverModifiers[i] });
        else if (ReferenceEquals(cb, LockModeComboBox) && i < LockModes.Length)
            UpdateSettings(s => s with { PopupLockMode = LockModes[i] });
    }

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

    private void ReadingLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isLoading && ReadingLanguageComboBox.SelectedItem is OcrLanguageOption opt)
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

        if (ReferenceEquals(cb, ClaudeModelComboBox))
        {
            if (!string.Equals(_settingsStore.Current.ClaudeModel, trimmed, StringComparison.Ordinal))
                UpdateSettings(s => s with { ClaudeModel = trimmed });
        }
        else if (!string.Equals(_settingsStore.Current.CodexModel, trimmed, StringComparison.Ordinal))
        {
            UpdateSettings(s => s with { CodexModel = trimmed });
        }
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
        if (ReferenceEquals(cb, LearningModeCheckBox)) UpdateSettings(s => s with { LearningModeEnabled = on });
        else if (ReferenceEquals(cb, ShowTranslateToggleCheckBox)) UpdateSettings(s => s with { ShowTranslateToggle = on });
        else if (ReferenceEquals(cb, PreloadNestedTermsCheckBox)) UpdateSettings(s => s with { PreloadNestedTerms = on });
        else if (ReferenceEquals(cb, DebugModeCheckBox)) UpdateSettings(s => s with { DebugModeEnabled = on });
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
        try
        {
            StartWithWindowsCheckBox.IsChecked = !wantEnabled;
        }
        finally
        {
            _isLoading = false;
        }

        StartupStatusText.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
        StartupStatusText.Text = errorMessage ?? string.Empty;
        StartupStatusText.Visibility = Visibility.Visible;
    }

    private static void SetEditableComboText(ComboBox cb, string value)
    {
        string? match = cb.Items.OfType<string>().FirstOrDefault(item => string.Equals(item, value, StringComparison.Ordinal));
        if (match is not null)
        {
            if (!Equals(cb.SelectedItem, match)) cb.SelectedItem = match;
            if (!string.Equals(cb.Text, match, StringComparison.Ordinal)) cb.Text = match;
            return;
        }

        if (cb.SelectedIndex != -1) cb.SelectedIndex = -1;
        if (!string.Equals(cb.Text, value, StringComparison.Ordinal)) cb.Text = value;
    }

    private static void SelectStringItem(ComboBox cb, string value)
    {
        foreach (object? item in cb.Items)
        {
            if (item is string text && string.Equals(text, value, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedItem = text;
                return;
            }
        }

        if (cb.Items.Count > 0) cb.SelectedIndex = 0;
    }

    private void SelectReadingLanguage(string languageTag)
    {
        foreach (object? item in ReadingLanguageComboBox.Items)
        {
            if (item is OcrLanguageOption opt && string.Equals(opt.Tag, languageTag, StringComparison.OrdinalIgnoreCase))
            {
                ReadingLanguageComboBox.SelectedItem = opt;
                return;
            }
        }

        if (ReadingLanguageComboBox.Items.Count > 0) ReadingLanguageComboBox.SelectedIndex = 0;
    }

    private static int ClampMs(double value, int min, int max) => Math.Clamp((int)Math.Round(value), min, max);

    private static int IndexOf<T>(T[] items, T value, int fallback = 0) where T : struct, Enum
    {
        int index = Array.IndexOf(items, value);
        return index >= 0 ? index : fallback;
    }
}
