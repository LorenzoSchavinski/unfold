using System;
using System.Windows;
using System.Windows.Controls;
using Unfold.Capture;
using Unfold.Models;
using Unfold.Storage;

namespace Unfold.Overlays;

public partial class ShortcutsSettingsPanel : UserControl, IDisposable
{
    // Canonical HotkeyParser display strings, so they compare directly against parsed settings.
    private static readonly string[] RegionCapturePresets = ["Alt+S", "Alt+Q", "Alt+X", "Alt+D", "Ctrl+Shift+S", "Ctrl+Shift+U"];
    private static readonly string[] ModeSwitcherPresets = ["Alt+M", "Alt+W", "Alt+E", "Alt+R", "Ctrl+Shift+M"];

    private readonly SettingsStore _settingsStore;
    private bool _isLoading;
    private bool _isDisposed;

    public ShortcutsSettingsPanel(SettingsStore settingsStore)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));

        InitializeComponent();

        _settingsStore.SettingsChanged += OnSettingsChanged;
        RefreshFromSettings();
    }

    public void RefreshFromSettings()
    {
        if (_isDisposed)
        {
            return;
        }

        AppSettings settings = _settingsStore.Current;
        _isLoading = true;
        try
        {
            ShowShortcut(RegionCaptureComboBox, RegionCapturePresets, CurrentRegionCapture(settings));
            ShowShortcut(ModeSwitcherComboBox, ModeSwitcherPresets, CurrentModeSwitcher(settings));
        }
        finally
        {
            _isLoading = false;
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
    }

    // SettingsStore raises on whichever thread called Update.
    private void OnSettingsChanged(AppSettings _)
    {
        if (_isDisposed || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        Dispatcher.BeginInvoke(new Action(RefreshFromSettings));
    }

    private void RegionCaptureComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || _isDisposed || RegionCaptureComboBox.SelectedItem is not string shortcut)
        {
            return;
        }

        if (shortcut == CurrentModeSwitcher(_settingsStore.Current))
        {
            RejectConflict($"{shortcut} is already the mode switcher shortcut.");
            return;
        }

        ConflictText.Visibility = Visibility.Collapsed;
        _settingsStore.Update(s => s with { SelectionShortcutDisplay = shortcut });
    }

    private void ModeSwitcherComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || _isDisposed || ModeSwitcherComboBox.SelectedItem is not string shortcut)
        {
            return;
        }

        if (shortcut == CurrentRegionCapture(_settingsStore.Current))
        {
            RejectConflict($"{shortcut} is already the region capture shortcut.");
            return;
        }

        ConflictText.Visibility = Visibility.Collapsed;
        _settingsStore.Update(s => s with { ModeSwitcherShortcut = shortcut });
    }

    private void RejectConflict(string message)
    {
        ConflictText.Text = message;
        ConflictText.Visibility = Visibility.Visible;
        RefreshFromSettings();
    }

    // A valid saved shortcut outside the presets is appended so opening Settings never drops it.
    private static void ShowShortcut(ComboBox comboBox, string[] presets, string current)
    {
        string[] options = Array.IndexOf(presets, current) >= 0 ? presets : [.. presets, current];
        if (comboBox.ItemsSource is not string[] shown || !shown.AsSpan().SequenceEqual(options))
        {
            comboBox.ItemsSource = options;
        }

        comboBox.SelectedItem = current;
    }

    private static string CurrentRegionCapture(AppSettings settings) =>
        ToCanonical(settings.SelectionShortcutDisplay, AppSettings.DefaultSelectionShortcutDisplay);

    private static string CurrentModeSwitcher(AppSettings settings) =>
        ToCanonical(settings.ModeSwitcherShortcut, AppSettings.DefaultModeSwitcherShortcut);

    // Mirrors GlobalInputMonitor: an unparseable saved shortcut is registered as the default.
    private static string ToCanonical(string shortcut, string defaultShortcut) =>
        HotkeyParser.TryParse(shortcut, out HotkeyBinding binding) ? binding.CanonicalDisplay : defaultShortcut;
}
