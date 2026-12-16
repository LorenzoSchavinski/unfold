using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Microsoft.Win32;
using Unfold.Dictionary;
using Unfold.Storage;

namespace Unfold.UI.Dictionary;

public partial class DictionarySettingsPanel : UserControl, IDisposable
{
    private const string InfoBrushKey = "TextSecondaryBrush";
    private const string ErrorBrushKey = "DangerBrush";
    private const string DefaultSourceCode = "en";
    private const string DefaultTargetCode = "pt";

    private readonly SettingsStore _settingsStore;
    private readonly DictionaryPackManager _packManager;

    // Apart from _operationCts so closing Settings stops the fetch independently of installs.
    private readonly CancellationTokenSource _catalogCts = new();

    private WiktionaryLanguagePair[] _wiktionaryPairs = WiktionaryCatalogClient.BuiltInPopularPairs.ToArray();

    // Keep offered packs visible until this settings window closes.
    private readonly HashSet<string> _offeredStarterIds = new(StringComparer.OrdinalIgnoreCase);

    // Cached so language picks do not rescan the dictionaries folder.
    private HashSet<string> _installedPackIds = [];

    // Non-null exactly while an install or import runs; doubles as the busy state.
    private CancellationTokenSource? _operationCts;
    private bool _isLoading;
    private bool _isDisposed;

    public DictionarySettingsPanel(SettingsStore settingsStore, DictionaryPackManager packManager)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _packManager = packManager ?? throw new ArgumentNullException(nameof(packManager));

        InitializeComponent();

        _packManager.PacksChanged += OnPacksChanged;
        _packManager.UpgradeStatesChanged += OnUpgradeStatesChanged;

        RefreshPacks();
        PopulateWiktionaryLanguages(DefaultSourceCode, DefaultTargetCode);

        // Every failure is handled inside, so the discarded task cannot fault unobserved.
        _ = LoadWiktionaryCatalogAsync(_catalogCts.Token);
    }

    public void RefreshFromSettings()
    {
        if (_isDisposed)
        {
            return;
        }

        _isLoading = true;
        try
        {
            ShowRomanizationCheckBox.IsChecked = _settingsStore.Current.ShowDictionaryRomanization;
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
        _packManager.PacksChanged -= OnPacksChanged;
        _packManager.UpgradeStatesChanged -= OnUpgradeStatesChanged;

        _catalogCts.Cancel();
        _catalogCts.Dispose();

        CancellationTokenSource? cts = _operationCts;
        _operationCts = null;
        if (cts is null)
        {
            return;
        }

        cts.Cancel();
        cts.Dispose();
    }

    private void OnPacksChanged() => ScheduleOnUiThread(RefreshPacks);

    private void OnUpgradeStatesChanged() => ScheduleOnUiThread(RefreshInstalledPacks);

    // PacksChanged can be raised from background threads (pack installs finish off the UI thread).
    private void ScheduleOnUiThread(Action action)
    {
        if (_isDisposed || Dispatcher.HasShutdownStarted)
        {
            return;
        }

        Dispatcher.BeginInvoke(action);
    }

    private void RefreshPacks()
    {
        if (_isDisposed)
        {
            return;
        }

        IReadOnlyList<DictionaryPackManifest> installed = _packManager.GetInstalledPacks();

        _installedPackIds = installed.Select(manifest => manifest.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var pack in DictionaryPackCatalog.StarterPacks)
            if (!_installedPackIds.Contains(pack.Id)) _offeredStarterIds.Add(pack.Id);

        StarterPacksList.ItemsSource = DictionaryPackCatalog.StarterPacks
            .Where(pack => _offeredStarterIds.Contains(pack.Id))
            .Select(pack => new StarterPackRow(pack, _installedPackIds.Contains(pack.Id)))
            .ToArray();

        RenderInstalledPacks(installed);
        RefreshSelectedPair();
        ApplyOperationState();
    }

    private void RefreshInstalledPacks()
    {
        if (_isDisposed)
        {
            return;
        }

        RenderInstalledPacks(_packManager.GetInstalledPacks());
    }

    private void RenderInstalledPacks(IReadOnlyList<DictionaryPackManifest> installed)
    {
        InstalledPacksList.ItemsSource = installed
            .Select(pack => InstalledPackRow.From(pack, _packManager.GetUpgradeState(pack.Id)))
            .ToArray();
        InstalledSection.Visibility = installed.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task LoadWiktionaryCatalogAsync(CancellationToken cancellationToken)
    {
        WiktionaryLanguagePair[] pairs;
        try
        {
            pairs = (await WiktionaryCatalogClient.FetchAllMainPairsAsync(cancellationToken)).ToArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception)
        {
            // Offline: the built-in pairs stay usable, so only the hint changes.
            pairs = [];
        }

        if (_isDisposed)
        {
            return;
        }

        if (pairs.Length == 0)
        {
            WiktionaryCatalogHint.Text = "Showing popular pairs only. The full catalog is unavailable right now.";
            return;
        }

        _wiktionaryPairs = pairs;
        WiktionaryCatalogHint.Text = string.Create(CultureInfo.InvariantCulture, $"{pairs.Length:N0} language pairs available");
        PopulateWiktionaryLanguages(SelectedSourceCode ?? DefaultSourceCode, SelectedTargetCode ?? DefaultTargetCode);
    }

    private string? SelectedSourceCode => (SourceLanguageComboBox.SelectedItem as LanguageOption)?.Code;

    private string? SelectedTargetCode => (TargetLanguageComboBox.SelectedItem as LanguageOption)?.Code;

    private WiktionaryLanguagePair? SelectedPair => SelectedSourceCode is { } sourceCode && SelectedTargetCode is { } targetCode
        ? _wiktionaryPairs.FirstOrDefault(pair => IsSameCode(pair.SourceCode, sourceCode) && IsSameCode(pair.TargetCode, targetCode))
        : null;

    private void PopulateWiktionaryLanguages(string sourceCode, string targetCode)
    {
        LanguageOption[] sources = LanguageOption.FromCodes(_wiktionaryPairs.Select(pair => pair.SourceCode));
        SetLanguageOptions(SourceLanguageComboBox, sources, sourceCode);
        PopulateTargetLanguages(targetCode);
    }

    private void PopulateTargetLanguages(string targetCode)
    {
        string? sourceCode = SelectedSourceCode;
        LanguageOption[] targets = LanguageOption.FromCodes(_wiktionaryPairs
            .Where(pair => IsSameCode(pair.SourceCode, sourceCode))
            .Select(pair => pair.TargetCode));
        SetLanguageOptions(TargetLanguageComboBox, targets, targetCode);
        RefreshSelectedPair();
    }

    private void SetLanguageOptions(ComboBox comboBox, LanguageOption[] options, string preferredCode)
    {
        _isLoading = true;
        try
        {
            comboBox.ItemsSource = options;
            comboBox.SelectedItem = options.FirstOrDefault(option => IsSameCode(option.Code, preferredCode))
                ?? options.FirstOrDefault();
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void RefreshSelectedPair()
    {
        WiktionaryLanguagePair? pair = SelectedPair;
        WiktionaryPairView.Content = pair is null ? null
            : new WiktionaryPairRow(pair, _installedPackIds.Contains(WiktionaryCatalogClient.BuildPackId(pair.SourceCode, pair.TargetCode)));
    }

    private void SourceLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || _isDisposed)
        {
            return;
        }

        PopulateTargetLanguages(SelectedTargetCode ?? DefaultTargetCode);
    }

    private void TargetLanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoading || _isDisposed)
        {
            return;
        }

        RefreshSelectedPair();
    }

    private async void WiktionaryDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || _operationCts is not null || sender is not Button { Tag: WiktionaryLanguagePair pair })
        {
            return;
        }

        string packId = WiktionaryCatalogClient.BuildPackId(pair.SourceCode, pair.TargetCode);
        await RunOperationAsync(new PackOperation("Preparing download...", "Installed", async (progress, token) =>
            await _packManager.InstallRemotePackAsync(packId, pair.DownloadUrl, null, isStarterPack: false, progress, token)));
    }

    private void ApplyOperationState()
    {
        bool isBusy = _operationCts is not null;
        StarterPacksList.IsEnabled = !isBusy;
        WiktionaryCard.IsEnabled = !isBusy;
        AddDictionaryButton.IsEnabled = !isBusy;
        OperationPanel.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void InstallStarterButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || _operationCts is not null || sender is not Button { Tag: string packId })
        {
            return;
        }

        await RunOperationAsync(
            new PackOperation(
                "Preparing download...",
                "Installed",
                async (progress, token) => await _packManager.InstallStarterPackAsync(packId, progress, token)));
    }

    private async void AddDictionaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || _operationCts is not null)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Select Yomitan Dictionary",
            Filter = "Yomitan Dictionary (*.zip)|*.zip",
            CheckFileExists = true,
            Multiselect = false,
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) != true || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            return;
        }

        if (_isDisposed || _operationCts is not null)
        {
            return;
        }

        string zipPath = dialog.FileName;
        await RunOperationAsync(
            new PackOperation(
                "Reading dictionary...",
                "Imported",
                async (progress, token) => await _packManager.ImportCustomZipAsync(zipPath, progress, token)));
    }

    private async Task RunOperationAsync(PackOperation operation)
    {
        var cts = new CancellationTokenSource();
        _operationCts = cts;

        ClearStatus();
        CancelOperationButton.IsEnabled = true;
        OperationStageText.Text = operation.InitialStage;
        OperationPercentText.Text = string.Empty;
        OperationProgressBar.IsIndeterminate = true;
        OperationProgressBar.Value = 0;
        ApplyOperationState();

        try
        {
            // Progress<T> captures the UI synchronization context, so reports arrive on the UI thread.
            DictionaryPackManifest? manifest = await operation.Run(
                new Progress<DictionaryDownloadProgress>(OnOperationProgress),
                cts.Token);
            if (!_isDisposed && manifest is not null)
            {
                ShowInfo($"{operation.SuccessVerb} {manifest.Title}.");
            }
        }
        catch (OperationCanceledException)
        {
            if (!_isDisposed)
            {
                ShowInfo("Cancelled.");
            }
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
            if (ReferenceEquals(_operationCts, cts))
            {
                _operationCts = null;
            }

            cts.Dispose();
            if (!_isDisposed)
            {
                ApplyOperationState();
            }
        }
    }

    private void OnOperationProgress(DictionaryDownloadProgress progress)
    {
        if (_isDisposed || _operationCts is null)
        {
            return;
        }

        OperationStageText.Text = progress.Stage;
        OperationProgressBar.IsIndeterminate = progress.IsIndeterminate;
        if (progress.IsIndeterminate)
        {
            OperationPercentText.Text = string.Empty;
            return;
        }

        double percent = Math.Clamp(progress.Fraction * 100.0, 0.0, 100.0);
        OperationProgressBar.Value = percent;
        OperationPercentText.Text = string.Create(CultureInfo.InvariantCulture, $"{percent:0}%");
    }

    private void CancelOperationButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || _operationCts is null)
        {
            return;
        }

        CancelOperationButton.IsEnabled = false;
        OperationStageText.Text = "Cancelling...";
        _operationCts.Cancel();
    }

    private void ShowRomanizationCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_isLoading || _isDisposed)
        {
            return;
        }

        bool show = ShowRomanizationCheckBox.IsChecked == true;
        if (_settingsStore.Current.ShowDictionaryRomanization != show)
        {
            _settingsStore.Update(s => s with { ShowDictionaryRomanization = show });
        }
    }

    private void PackEnabledCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || sender is not CheckBox { Tag: string packId } checkBox)
        {
            return;
        }

        if (_packManager.SetPackEnabled(packId, checkBox.IsChecked == true))
        {
            ClearStatus();
            return;
        }

        ShowError("Could not change this dictionary. It may be busy with another operation.");
        RefreshPacks();
    }

    private async void RetryPackUpgrade_Click(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || _operationCts is not null || sender is not Button { Tag: string packId })
        {
            return;
        }

        await RunOperationAsync(
            new PackOperation(
                "Upgrading dictionary...",
                "Upgraded",
                (progress, token) => _packManager.RetryUpgradeAsync(packId, progress, token)));
    }

    private async void ReselectPackArchive_Click(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || _operationCts is not null || sender is not Button { Tag: string packId })
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Reselect Yomitan Dictionary Archive",
            Filter = "Yomitan dictionary archives (*.zip)|*.zip",
            CheckFileExists = true,
            Multiselect = false,
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) != true || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            return;
        }

        if (_isDisposed || _operationCts is not null)
        {
            return;
        }

        string zipPath = dialog.FileName;
        await RunOperationAsync(
            new PackOperation(
                "Upgrading dictionary...",
                "Upgraded",
                async (progress, token) => await _packManager.UpgradeManualPackFromZipAsync(packId, zipPath, progress, token)));
    }

    private void RemovePackButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDisposed || sender is not Button { Tag: string packId })
        {
            return;
        }

        if (_packManager.TryDeletePack(packId))
        {
            ShowInfo("Dictionary removed.");
            return;
        }

        ShowError("Could not remove this dictionary. It may be in use or busy with another operation.");
    }

    private void HubLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Hyperlink { Tag: string url })
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            ShowError($"Could not open {url}: {ex.Message}");
        }
    }

    private void ShowInfo(string message) => ShowStatus(message, InfoBrushKey);

    private void ShowError(string message) => ShowStatus(message, ErrorBrushKey);

    private void ShowStatus(string message, string brushKey)
    {
        StatusText.Text = message.Trim();
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        StatusText.Visibility = Visibility.Visible;
    }

    private void ClearStatus()
    {
        StatusText.Text = string.Empty;
        StatusText.Visibility = Visibility.Collapsed;
    }

    private static bool IsSameCode(string left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private sealed record PackOperation(
        string InitialStage,
        string SuccessVerb,
        Func<IProgress<DictionaryDownloadProgress>, CancellationToken, Task<DictionaryPackManifest?>> Run);
}
