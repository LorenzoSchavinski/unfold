using System;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using Microsoft.Win32;
using Unfold.Models;
using Unfold.Providers;
using Unfold.Storage;

namespace Unfold.UI.Views;

public sealed partial class LocalAiSettingsPanel : UserControl, IDisposable
{
    private const double BytesPerMegabyte = 1024.0 * 1024.0;

    private readonly SettingsStore _settingsStore;
    private readonly LocalAiRuntimeManager _runtimeManager;
    private readonly LocalAiServerClient _serverClient;

    private CancellationTokenSource? _downloadCts;
    private bool _isLoading;
    private bool _isDownloading;
    private bool _isDisposed;

    public LocalAiSettingsPanel(
        SettingsStore settingsStore,
        LocalAiRuntimeManager runtimeManager,
        LocalAiServerClient serverClient)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _runtimeManager = runtimeManager ?? throw new ArgumentNullException(nameof(runtimeManager));
        _serverClient = serverClient ?? throw new ArgumentNullException(nameof(serverClient));

        InitializeComponent();

        _settingsStore.SettingsChanged += OnSettingsChanged;
        _runtimeManager.StateChanged += OnExternalStateChanged;
        _serverClient.StateChanged += OnExternalStateChanged;

        RefreshUi();
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        _runtimeManager.StateChanged -= OnExternalStateChanged;
        _serverClient.StateChanged -= OnExternalStateChanged;

        CancellationTokenSource? cts = _downloadCts;
        _downloadCts = null;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void OnSettingsChanged(AppSettings _) => ScheduleRefreshUi();

    private void OnExternalStateChanged() => ScheduleRefreshUi();

    private void ScheduleRefreshUi()
    {
        if (_isDisposed)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            RefreshUi();
            return;
        }

        if (!Dispatcher.HasShutdownStarted)
        {
            Dispatcher.BeginInvoke(new Action(RefreshUi));
        }
    }

    private void RefreshUi()
    {
        if (_isDisposed)
        {
            return;
        }

        AppSettings settings = _settingsStore.Current;
        LocalAiStatusSnapshot status = _runtimeManager.GetStatus(settings, _serverClient.IsRunning);

        _isLoading = true;
        try
        {
            FastPresetRadio.IsChecked = settings.LocalAiPreset == LocalAiPresetKind.Fast;
            BalancedPresetRadio.IsChecked = settings.LocalAiPreset == LocalAiPresetKind.Balanced;
            QualityPresetRadio.IsChecked = settings.LocalAiPreset == LocalAiPresetKind.Quality;
            CustomPresetRadio.IsChecked = settings.LocalAiPreset == LocalAiPresetKind.Custom;

            PreferGpuCheckBox.IsChecked = settings.LocalAiPreferGpu;
            PreferGpuCheckBox.IsEnabled = !_isDownloading;
            PresetStripBorder.IsEnabled = !_isDownloading;

            IdleUnloadHintText.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"First unfold takes a few seconds to load into GPU/RAM; after that it stays fast and unloads after {settings.LocalAiIdleUnloadMinutes} min idle.");

            bool isCustom = settings.LocalAiPreset == LocalAiPresetKind.Custom;
            CustomModelRow.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
            BrowseModelButton.IsEnabled = !_isDownloading;

            string customPath = settings.LocalAiCustomModelPath;
            CustomModelPathBox.Text = customPath;
            CustomModelPathBox.ToolTip = string.IsNullOrEmpty(customPath) ? null : customPath;
            CustomModelPlaceholderText.Visibility = string.IsNullOrEmpty(customPath)
                ? Visibility.Visible
                : Visibility.Collapsed;

            PresetSubtitleText.Text = isCustom
                ? "Use any local .gguf model file on your PC"
                : ProviderModelCatalog.FindLocalAiPreset(settings.LocalAiPreset)?.Subtitle ?? string.Empty;

            ApplyStatusHeader(settings, status);
            ApplyActionControls(settings, status);
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void ApplyStatusHeader(AppSettings settings, LocalAiStatusSnapshot status)
    {
        bool isReady = status.RuntimeInstalled && status.ModelInstalled;
        bool isActive = status.IsServerRunning || isReady;

        StatusDot.SetResourceReference(Shape.FillProperty, isActive ? "AccentMintBrush" : "TextMutedBrush");
        StatusPanel.ToolTip = status.ActiveModelPath ?? status.SummaryText;

        if (status.IsServerRunning)
        {
            StatusText.Text = "Loaded in memory";
        }
        else if (isReady)
        {
            StatusText.Text = status.UsingVulkanGpu ? "Ready \u00B7 Vulkan GPU" : "Ready \u00B7 CPU";
        }
        else if (settings.LocalAiPreset == LocalAiPresetKind.Custom && !status.ModelInstalled)
        {
            StatusText.Text = "No model selected";
        }
        else if (!status.RuntimeInstalled && status.ModelInstalled)
        {
            StatusText.Text = "Engine not downloaded";
        }
        else
        {
            StatusText.Text = "Not downloaded";
        }
    }

    private void ApplyActionControls(AppSettings settings, LocalAiStatusSnapshot status)
    {
        DownloadProgressPanel.Visibility = _isDownloading ? Visibility.Visible : Visibility.Collapsed;
        ActionButtonsPanel.Visibility = _isDownloading ? Visibility.Collapsed : Visibility.Visible;

        if (_isDownloading)
        {
            return;
        }

        bool isCustom = settings.LocalAiPreset == LocalAiPresetKind.Custom;
        bool isReady = status.RuntimeInstalled && status.ModelInstalled;

        if (isReady)
        {
            DownloadButton.Content = "Downloaded \u2713";
            DownloadButton.IsEnabled = false;
            DownloadButton.ToolTip = null;
        }
        else if (isCustom)
        {
            DownloadButton.Content = status.RuntimeInstalled
                ? "Select a .gguf file"
                : "Download Engine (~37 MB)";
            DownloadButton.IsEnabled = !status.RuntimeInstalled && status.ModelInstalled;
            DownloadButton.ToolTip = status.ModelInstalled ? null : "Choose a local .gguf model file first.";
        }
        else
        {
            DownloadButton.Content = "Download & Set Up";
            DownloadButton.IsEnabled = true;
            DownloadButton.ToolTip = null;
        }

        UnloadButton.Visibility = status.IsServerRunning ? Visibility.Visible : Visibility.Collapsed;
        DeleteModelButton.Visibility = !isCustom && status.ModelInstalled
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void PresetRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _isDisposed || _isDownloading)
        {
            return;
        }

        LocalAiPresetKind selected;
        if (ReferenceEquals(sender, FastPresetRadio))
        {
            selected = LocalAiPresetKind.Fast;
        }
        else if (ReferenceEquals(sender, BalancedPresetRadio))
        {
            selected = LocalAiPresetKind.Balanced;
        }
        else if (ReferenceEquals(sender, QualityPresetRadio))
        {
            selected = LocalAiPresetKind.Quality;
        }
        else if (ReferenceEquals(sender, CustomPresetRadio))
        {
            selected = LocalAiPresetKind.Custom;
        }
        else
        {
            return;
        }

        ClearError();
        if (_settingsStore.Current.LocalAiPreset != selected)
        {
            _settingsStore.Update(s => s with { LocalAiPreset = selected });
        }
    }

    private void BrowseModelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || _isDownloading)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Select GGUF Model File",
            Filter = "GGUF model files (*.gguf)|*.gguf",
            CheckFileExists = true,
            Multiselect = false,
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FileName))
        {
            ClearError();
            string path = dialog.FileName;
            _settingsStore.Update(s => s with { LocalAiCustomModelPath = path });
        }
    }

    private void PreferGpuCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _isDisposed || _isDownloading)
        {
            return;
        }

        bool preferGpu = PreferGpuCheckBox.IsChecked == true;
        if (_settingsStore.Current.LocalAiPreferGpu != preferGpu)
        {
            _settingsStore.Update(s => s with { LocalAiPreferGpu = preferGpu });
        }
    }

    private async void DownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || _isDownloading)
        {
            return;
        }

        ClearError();
        var cts = new CancellationTokenSource();
        _downloadCts = cts;
        _isDownloading = true;

        CancelDownloadButton.IsEnabled = true;
        DownloadProgressBar.IsIndeterminate = true;
        DownloadProgressBar.Value = 0;
        DownloadProgressText.Text = "Preparing download...";
        RefreshUi();

        try
        {
            await _runtimeManager.EnsureDownloadedAsync(
                _settingsStore.Current,
                OnDownloadProgress,
                cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_isDisposed)
            {
                ShowError(ex.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(_downloadCts, cts))
            {
                _downloadCts = null;
            }

            cts.Dispose();
            _isDownloading = false;

            if (!_isDisposed)
            {
                RefreshUi();
            }
        }
    }

    private void CancelDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || !_isDownloading)
        {
            return;
        }

        CancelDownloadButton.IsEnabled = false;
        DownloadProgressText.Text = "Cancelling...";

        try
        {
            _downloadCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void UnloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        ClearError();
        _serverClient.UnloadNow();
        RefreshUi();
    }

    private void DeleteModelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || _isDownloading)
        {
            return;
        }

        ClearError();
        LocalAiPresetKind preset = _settingsStore.Current.LocalAiPreset;
        if (preset == LocalAiPresetKind.Custom)
        {
            return;
        }

        if (_serverClient.IsRunning)
        {
            _serverClient.UnloadNow();
        }

        if (!_runtimeManager.TryDeleteModel(preset))
        {
            ShowError("Could not delete the model file. It may still be in use.");
        }

        RefreshUi();
    }

    private void OnDownloadProgress(LocalAiDownloadProgress progress)
    {
        if (_isDisposed || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_isDisposed || !_isDownloading)
            {
                return;
            }

            if (progress.IsIndeterminate)
            {
                DownloadProgressBar.IsIndeterminate = true;
                DownloadProgressText.Text = progress.BytesDownloaded > 0
                    ? $"{progress.Stage} {FormatMegabytes(progress.BytesDownloaded)}"
                    : progress.Stage;
                return;
            }

            DownloadProgressBar.IsIndeterminate = false;
            DownloadProgressBar.Value = Math.Clamp(progress.Fraction * 100.0, 0.0, 100.0);
            DownloadProgressText.Text = progress.TotalBytes is > 0
                ? $"{progress.Stage} {FormatMegabytes(progress.BytesDownloaded)} / {FormatMegabytes(progress.TotalBytes.Value)}"
                : progress.Stage;
        }));
    }

    private void ShowError(string message)
    {
        ErrorText.Text = string.IsNullOrWhiteSpace(message) ? "Download failed." : message.Trim();
        ErrorText.Visibility = Visibility.Visible;
    }

    private void ClearError()
    {
        ErrorText.Text = string.Empty;
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private static string FormatMegabytes(long bytes)
    {
        double mb = bytes / BytesPerMegabyte;
        return string.Create(CultureInfo.InvariantCulture, $"{mb:N0} MB");
    }
}
