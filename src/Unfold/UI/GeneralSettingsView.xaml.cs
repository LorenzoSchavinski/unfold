using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Shapes;
using Unfold.Models;
using Unfold.Providers;
using Unfold.Services;
using Unfold.Storage;

namespace Unfold.UI;

public partial class GeneralSettingsView : UserControl, IDisposable
{
    private const int MinLockSpeedMs = 250;
    private const int MaxLockSpeedMs = 1200;

    private readonly SettingsStore _settingsStore;
    private readonly UnfoldLookupService _lookupService;
    private readonly DragCompletedEventHandler _sliderDragCompletedHandler;

    private bool _isLoading;
    private bool _isUpdatingSettings;
    private bool _isDisposed;

    public GeneralSettingsView(SettingsStore settingsStore, UnfoldLookupService lookupService)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _lookupService = lookupService ?? throw new ArgumentNullException(nameof(lookupService));
        _sliderDragCompletedHandler = HoverLockSpeedSlider_DragCompleted;

        _isLoading = true;
        try
        {
            InitializeComponent();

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
        if (!_isDisposed)
        {
            RefreshProviderAvailability();
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        HoverLockSpeedSlider.RemoveHandler(Thumb.DragCompletedEvent, _sliderDragCompletedHandler);
    }

    private void OnSettingsChanged(AppSettings _)
    {
        if (_isDisposed)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted)
            {
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_isDisposed)
                    {
                        ApplySettingsToUi(_settingsStore.Current);
                    }
                }));
            }

            return;
        }

        AppSettings current = _settingsStore.Current;
        if (_isUpdatingSettings)
        {
            UpdateShortcutsHint(current);
            return;
        }

        ApplySettingsToUi(current);
    }

    private void ApplySettingsToUi(AppSettings settings)
    {
        _isLoading = true;
        try
        {
            LearningModeCheckBox.IsChecked = settings.LearningModeEnabled;
            ProviderComboBox.SelectedIndex = ProviderToIndex(settings.Provider);

            if (!string.Equals(ClaudeModelTextBox.Text, settings.ClaudeModel, StringComparison.Ordinal))
            {
                ClaudeModelTextBox.Text = settings.ClaudeModel;
            }

            if (!string.Equals(CodexModelTextBox.Text, settings.CodexModel, StringComparison.Ordinal))
            {
                CodexModelTextBox.Text = settings.CodexModel;
            }

            HoverModifierComboBox.SelectedIndex = HoverModifierToIndex(settings.HoverModifier);
            LockModeComboBox.SelectedIndex = LockModeToIndex(settings.PopupLockMode);

            int clampedLockDelay = ClampLockDelayMs(settings.HoverLockDelayMs);
            HoverLockSpeedSlider.Value = clampedLockDelay;
            HoverLockSpeedValueText.Text = $"{clampedLockDelay} ms";

            PreloadNestedTermsCheckBox.IsChecked = settings.PreloadNestedTerms;
            ShowQuickExampleCheckBox.IsChecked = settings.ShowQuickExample;
            ShowAskDeeperButtonCheckBox.IsChecked = settings.ShowAskDeeperButton;
            ShowOfficialDocsLinkCheckBox.IsChecked = settings.ShowOfficialDocsLink;

            UpdateShortcutsHint(settings);
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void UpdateShortcutsHint(AppSettings settings)
    {
        string selectionShortcut = string.IsNullOrWhiteSpace(settings.SelectionShortcutDisplay)
            ? "Ctrl+Shift+U"
            : settings.SelectionShortcutDisplay.Trim();

        string toggleShortcut = string.IsNullOrWhiteSpace(settings.LearningToggleShortcutDisplay)
            ? "Ctrl+Shift+L"
            : settings.LearningToggleShortcutDisplay.Trim();

        ShortcutsHintText.Text =
            $"Hold {FormatHoverModifier(settings.HoverModifier)} + hover \u00B7 {selectionShortcut} (selection) \u00B7 {toggleShortcut} (toggle learning mode)";
    }

    private void RefreshProviderAvailability()
    {
        IReadOnlyList<ProviderAvailability> availabilities = _lookupService.GetProviderAvailabilities();

        ProviderAvailability? claude = availabilities.FirstOrDefault(
            static item => item.Kind == AiProviderKind.ClaudeCli);
        ProviderAvailability? codex = availabilities.FirstOrDefault(
            static item => item.Kind == AiProviderKind.CodexCli);

        ApplyAvailabilityIndicator(ClaudeStatusPanel, ClaudeStatusDot, ClaudeStatusText, claude, "Claude");
        ApplyAvailabilityIndicator(CodexStatusPanel, CodexStatusDot, CodexStatusText, codex, "Codex");
    }

    private static void ApplyAvailabilityIndicator(
        FrameworkElement container,
        Ellipse dot,
        TextBlock label,
        ProviderAvailability? availability,
        string fallbackName)
    {
        if (availability is null)
        {
            dot.SetResourceReference(Shape.FillProperty, "TextMutedBrush");
            label.Text = $"{fallbackName}: Unavailable";
            container.ToolTip = null;
            return;
        }

        dot.SetResourceReference(
            Shape.FillProperty,
            availability.IsAvailable ? "AccentMintBrush" : "TextMutedBrush");
        label.Text = availability.IsAvailable
            ? $"{availability.DisplayName}: Detected"
            : $"{availability.DisplayName}: Not detected";
        container.ToolTip = availability.StatusDetail;
    }

    private void UpdateSettings(Func<AppSettings, AppSettings> updater)
    {
        if (_isLoading || _isDisposed)
        {
            return;
        }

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

    private void CommitHoverLockSpeed()
    {
        if (_isLoading || _isDisposed)
        {
            return;
        }

        int delayMs = ClampLockDelayMs(HoverLockSpeedSlider.Value);
        if (delayMs == _settingsStore.Current.HoverLockDelayMs)
        {
            return;
        }

        UpdateSettings(current => current with { HoverLockDelayMs = delayMs });
    }

    private void LearningModeCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        bool enabled = LearningModeCheckBox.IsChecked == true;
        UpdateSettings(current => current with { LearningModeEnabled = enabled });
    }

    private void ProviderComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || ProviderComboBox.SelectedIndex < 0)
        {
            return;
        }

        AiProviderKind provider = IndexToProvider(ProviderComboBox.SelectedIndex);
        UpdateSettings(current => current with { Provider = provider });
    }

    private void ClaudeModelTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        string model = ClaudeModelTextBox.Text.Trim();
        UpdateSettings(current => current with { ClaudeModel = model });
    }

    private void CodexModelTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        string model = CodexModelTextBox.Text.Trim();
        UpdateSettings(current => current with { CodexModel = model });
    }

    private void HoverModifierComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || HoverModifierComboBox.SelectedIndex < 0)
        {
            return;
        }

        HoverModifierKey modifier = IndexToHoverModifier(HoverModifierComboBox.SelectedIndex);
        UpdateSettings(current => current with { HoverModifier = modifier });
    }

    private void LockModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || LockModeComboBox.SelectedIndex < 0)
        {
            return;
        }

        LockMode lockMode = IndexToLockMode(LockModeComboBox.SelectedIndex);
        UpdateSettings(current => current with { PopupLockMode = lockMode });
    }

    private void HoverLockSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        int delayMs = ClampLockDelayMs(e.NewValue);
        if (HoverLockSpeedValueText is not null)
        {
            HoverLockSpeedValueText.Text = $"{delayMs} ms";
        }
    }

    private void HoverLockSpeedSlider_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        CommitHoverLockSpeed();
    }

    private void HoverLockSpeedSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        CommitHoverLockSpeed();
    }

    private void HoverLockSpeedSlider_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        CommitHoverLockSpeed();
    }

    private void PreloadNestedTermsCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        bool enabled = PreloadNestedTermsCheckBox.IsChecked == true;
        UpdateSettings(current => current with { PreloadNestedTerms = enabled });
    }

    private void ShowQuickExampleCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        bool enabled = ShowQuickExampleCheckBox.IsChecked == true;
        UpdateSettings(current => current with { ShowQuickExample = enabled });
    }

    private void ShowAskDeeperButtonCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        bool enabled = ShowAskDeeperButtonCheckBox.IsChecked == true;
        UpdateSettings(current => current with { ShowAskDeeperButton = enabled });
    }

    private void ShowOfficialDocsLinkCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        bool enabled = ShowOfficialDocsLinkCheckBox.IsChecked == true;
        UpdateSettings(current => current with { ShowOfficialDocsLink = enabled });
    }

    private static int ClampLockDelayMs(double value) =>
        Math.Clamp((int)Math.Round(value), MinLockSpeedMs, MaxLockSpeedMs);

    private static int ProviderToIndex(AiProviderKind provider) => provider switch
    {
        AiProviderKind.Auto => 0,
        AiProviderKind.ClaudeCli => 1,
        AiProviderKind.CodexCli => 2,
        _ => 0,
    };

    private static AiProviderKind IndexToProvider(int index) => index switch
    {
        1 => AiProviderKind.ClaudeCli,
        2 => AiProviderKind.CodexCli,
        _ => AiProviderKind.Auto,
    };

    private static int HoverModifierToIndex(HoverModifierKey modifier) => modifier switch
    {
        HoverModifierKey.Alt => 0,
        HoverModifierKey.Ctrl => 1,
        HoverModifierKey.Shift => 2,
        _ => 0,
    };

    private static HoverModifierKey IndexToHoverModifier(int index) => index switch
    {
        1 => HoverModifierKey.Ctrl,
        2 => HoverModifierKey.Shift,
        _ => HoverModifierKey.Alt,
    };

    private static int LockModeToIndex(LockMode lockMode) => lockMode switch
    {
        LockMode.HoverHold => 0,
        LockMode.ClickOrKey => 1,
        LockMode.Both => 2,
        _ => 2,
    };

    private static LockMode IndexToLockMode(int index) => index switch
    {
        0 => LockMode.HoverHold,
        1 => LockMode.ClickOrKey,
        _ => LockMode.Both,
    };

    private static string FormatHoverModifier(HoverModifierKey modifier) => modifier switch
    {
        HoverModifierKey.Alt => "Alt",
        HoverModifierKey.Ctrl => "Ctrl",
        HoverModifierKey.Shift => "Shift",
        _ => "Alt",
    };
}
