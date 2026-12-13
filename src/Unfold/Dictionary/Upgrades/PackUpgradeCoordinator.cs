using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Providers;

namespace Unfold.Dictionary;

internal sealed class PackUpgradeCoordinator
{
    private const string ManualReselectMessage =
        "Upgrade required. Reselect the original .zip archive in Dictionary Settings to update this pack.";

    private readonly DictionaryPackManager _manager;
    private readonly Func<string, string, CancellationToken, Task>? _downloadToFileOverride;
    private readonly object _stateLock = new();
    private readonly Dictionary<string, PackUpgradeState> _states = new(StringComparer.OrdinalIgnoreCase);
    private int _backgroundStarted;
    private Task _backgroundTask = Task.CompletedTask;

    public PackUpgradeCoordinator(
        DictionaryPackManager manager,
        Func<string, string, CancellationToken, Task>? downloadToFileOverride)
    {
        _manager = manager;
        _downloadToFileOverride = downloadToFileOverride;
    }

    public event Action? UpgradeStatesChanged;

    public void StartBackgroundUpgrades()
    {
        if (_manager.IsDisposed || Interlocked.CompareExchange(ref _backgroundStarted, 1, 0) != 0)
            return;

        _backgroundTask = Task.Run(() => RunBackgroundUpgradesAsync(_manager.DisposeToken));
    }

    public Task WaitForBackgroundUpgradesAsync() => _backgroundTask;

    public PackUpgradeState? GetUpgradeState(string packId)
    {
        lock (_stateLock) return _states.TryGetValue(packId, out PackUpgradeState? state) ? state : null;
    }

    public IReadOnlyDictionary<string, PackUpgradeState> GetUpgradeStates()
    {
        lock (_stateLock) return new Dictionary<string, PackUpgradeState>(_states, StringComparer.OrdinalIgnoreCase);
    }

    public void ClearState(string packId)
    {
        bool removed;
        lock (_stateLock) removed = _states.Remove(packId);
        if (removed) RaiseUpgradeStatesChanged();
    }

    public async Task<DictionaryPackManifest?> RetryUpgradeAsync(
        string packId,
        IProgress<DictionaryDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _manager.DisposeToken);
        if (!_manager.TryGetInstalledPack(packId, out string packDir, out DictionaryPackManifest manifest))
        {
            ClearState(packId);
            return null;
        }

        PackUpgradePlan plan = PackUpgradePlanner.Plan(packDir, manifest);
        if (plan.Action == PackUpgradeAction.None)
        {
            SetIdleState(packId);
            return manifest;
        }

        if (plan.Action == PackUpgradeAction.NeedsManualReselect)
        {
            SetState(new PackUpgradeState(packId, PackUpgradePhase.NeedsManualReselect, plan.Action, ManualReselectMessage, CanReselect: true));
            return null;
        }

        return await TryUpgradePackAsync(packId, progress, linkedCts.Token).ConfigureAwait(false);
    }

    public async Task<DictionaryPackManifest> UpgradeManualPackFromZipAsync(
        string packId,
        string zipPath,
        IProgress<DictionaryDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        if (!string.Equals(Path.GetExtension(zipPath), ".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Dictionary upgrade requires a .zip file.", nameof(zipPath));
        if (!File.Exists(zipPath))
            throw new FileNotFoundException("Dictionary zip file was not found.", zipPath);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _manager.DisposeToken);
        return await _manager.RunSerializedAsync(async ct =>
        {
            if (!_manager.TryGetInstalledPack(packId, out _, out DictionaryPackManifest manifest))
                throw new DirectoryNotFoundException($"Installed dictionary pack '{packId}' was not found.");

            SetState(new PackUpgradeState(packId, PackUpgradePhase.Upgrading, PackUpgradeAction.ReimportLocalZip, "Reimporting dictionary..."));

            string stagingDir = CreateStagingDirectory(packId);
            _manager.BeginPackInstall(packId);
            try
            {
                Directory.CreateDirectory(stagingDir);
                var options = new YomitanImportOptions(
                    SourceKind: PackSourceKinds.Manual,
                    SourceFilePath: zipPath,
                    DisplayOrder: manifest.DisplayOrder,
                    Enabled: manifest.Enabled);

                IProgress<DictionaryDownloadProgress> combined = CreateProgressBridge(
                    packId, PackUpgradeAction.ReimportLocalZip, "Reimporting dictionary...", progress);

                await Task.Run(
                    () => new YomitanZipImporter().ImportZip(zipPath, stagingDir, packId, isStarterPack: false, combined, ct, options),
                    ct).ConfigureAwait(false);

                ct.ThrowIfCancellationRequested();
                DictionaryPackManifest verified = PackUpgradePlanner.VerifyStagedPack(stagingDir, packId);
                _manager.CommitStagedPack(packId, stagingDir);
                SetIdleState(packId);
                return verified;
            }
            catch (OperationCanceledException)
            {
                if (!_manager.IsDisposed)
                {
                    SetState(new PackUpgradeState(
                        packId, PackUpgradePhase.NeedsManualReselect, PackUpgradeAction.NeedsManualReselect,
                        ManualReselectMessage, CanReselect: true));
                }

                throw;
            }
            catch (Exception ex)
            {
                SetState(new PackUpgradeState(
                    packId, PackUpgradePhase.Failed, PackUpgradeAction.ReimportLocalZip,
                    FormatFailureMessage(ex), CanRetry: false, CanReselect: true));
                throw;
            }
            finally
            {
                _manager.EndPackInstall();
                LocalAiArchiveHelper.TryDeleteDirectory(stagingDir);
            }
        }, linkedCts.Token).ConfigureAwait(false);
    }

    private async Task RunBackgroundUpgradesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var executableIds = new List<string>();
            foreach ((string dir, DictionaryPackManifest manifest) in _manager.SnapshotInstalledPacks())
            {
                if (cancellationToken.IsCancellationRequested) return;

                PackUpgradePlan plan = PackUpgradePlanner.Plan(dir, manifest);
                if (plan.Action == PackUpgradeAction.None) continue;

                if (plan.Action == PackUpgradeAction.NeedsManualReselect)
                {
                    SetState(new PackUpgradeState(
                        manifest.Id, PackUpgradePhase.NeedsManualReselect, plan.Action, ManualReselectMessage, CanReselect: true));
                    continue;
                }

                executableIds.Add(manifest.Id);
            }

            foreach (string packId in executableIds)
            {
                if (cancellationToken.IsCancellationRequested) return;
                await TryUpgradePackAsync(packId, progress: null, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
    }

    private async Task<DictionaryPackManifest?> TryUpgradePackAsync(
        string packId,
        IProgress<DictionaryDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        return await _manager.RunSerializedAsync(async ct =>
        {
            if (!_manager.TryGetInstalledPack(packId, out string packDir, out DictionaryPackManifest manifest))
            {
                ClearState(packId);
                return null;
            }

            PackUpgradePlan plan = PackUpgradePlanner.Plan(packDir, manifest);
            if (plan.Action == PackUpgradeAction.None)
            {
                SetIdleState(packId);
                return manifest;
            }

            if (plan.Action == PackUpgradeAction.NeedsManualReselect)
            {
                SetState(new PackUpgradeState(packId, PackUpgradePhase.NeedsManualReselect, plan.Action, ManualReselectMessage, CanReselect: true));
                return null;
            }

            if (!_manager.TryBeginPackInstall(packId))
                return null;

            SetState(new PackUpgradeState(packId, PackUpgradePhase.Upgrading, plan.Action, GetActionMessage(plan.Action)));

            string stagingDir = CreateStagingDirectory(packId);
            try
            {
                Directory.CreateDirectory(stagingDir);
                switch (plan.Action)
                {
                    case PackUpgradeAction.RebuildIndexLocally:
                        await Task.Run(() => PackUpgradePlanner.RebuildIndexLocally(packDir, stagingDir, manifest, ct), ct).ConfigureAwait(false);
                        break;
                    case PackUpgradeAction.ReimportManaged:
                        await ReimportManagedAsync(plan, stagingDir, progress, ct).ConfigureAwait(false);
                        break;
                    case PackUpgradeAction.ReimportLocalZip:
                        await ReimportLocalZipAsync(plan, stagingDir, progress, ct).ConfigureAwait(false);
                        break;
                }

                ct.ThrowIfCancellationRequested();
                DictionaryPackManifest verified = PackUpgradePlanner.VerifyStagedPack(stagingDir, packId);
                _manager.CommitStagedPack(packId, stagingDir);
                SetIdleState(packId);
                return verified;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (!_manager.IsDisposed)
                {
                    SetState(new PackUpgradeState(
                        packId, PackUpgradePhase.Failed, plan.Action, "Upgrade canceled.",
                        CanRetry: true, CanReselect: plan.Action == PackUpgradeAction.ReimportLocalZip));
                }

                throw;
            }
            catch (Exception ex)
            {
                SetState(new PackUpgradeState(
                    packId, PackUpgradePhase.Failed, plan.Action, FormatFailureMessage(ex),
                    CanRetry: true, CanReselect: plan.Action == PackUpgradeAction.ReimportLocalZip));
                return null;
            }
            finally
            {
                _manager.EndPackInstall();
                LocalAiArchiveHelper.TryDeleteDirectory(stagingDir);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task ReimportManagedAsync(
        PackUpgradePlan plan,
        string stagingDir,
        IProgress<DictionaryDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        DictionaryPackManifest manifest = plan.Manifest;
        string? downloadUrl = plan.ManagedDownloadUrl;
        if (string.IsNullOrWhiteSpace(downloadUrl))
            downloadUrl = await ResolveWiktionaryDownloadUrlAsync(manifest.Id, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(downloadUrl))
            throw new InvalidOperationException($"Could not resolve download URL for '{manifest.Title}'.");

        string zipPath = Path.Combine(_manager.WorkDirectory, $"{manifest.Id}-upgrade-{Guid.NewGuid():N}.zip.part");
        IProgress<DictionaryDownloadProgress> combined = CreateProgressBridge(
            manifest.Id, PackUpgradeAction.ReimportManaged, "Updating dictionary...", progress);

        try
        {
            if (_downloadToFileOverride is not null)
            {
                await _downloadToFileOverride(downloadUrl, zipPath, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await LocalAiArchiveHelper.DownloadFileAsync(
                    _manager.HttpClient,
                    downloadUrl,
                    zipPath,
                    $"Updating {manifest.Title}...",
                    null,
                    plan.ManagedSha256,
                    PackFileHelpers.ToDownloadCallback(manifest.Id, combined),
                    cancellationToken).ConfigureAwait(false);
            }

            bool isStarter = manifest.IsStarterPack || DictionaryPackCatalog.FindStarterPack(manifest.Id) is not null;
            string sourceKind = string.IsNullOrWhiteSpace(manifest.SourceKind)
                ? PackUpgradePlanner.ResolveSourceKind(manifest.Id, isStarter)
                : manifest.SourceKind;
            var options = new YomitanImportOptions(
                SourceKind: sourceKind,
                SourceUrl: downloadUrl,
                SourceSha256: plan.ManagedSha256,
                DisplayOrder: manifest.DisplayOrder,
                Enabled: manifest.Enabled);

            await Task.Run(
                () => new YomitanZipImporter().ImportZip(zipPath, stagingDir, manifest.Id, isStarter, combined, cancellationToken, options),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            LocalAiArchiveHelper.TryDeleteFile(zipPath);
        }
    }

    private async Task ReimportLocalZipAsync(
        PackUpgradePlan plan,
        string stagingDir,
        IProgress<DictionaryDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        DictionaryPackManifest manifest = plan.Manifest;
        string zipPath = plan.LocalZipPath
            ?? throw new FileNotFoundException("Original dictionary .zip archive is no longer available.");
        if (!File.Exists(zipPath))
            throw new FileNotFoundException("Original dictionary .zip archive was not found.", zipPath);

        var options = new YomitanImportOptions(
            SourceKind: PackSourceKinds.Manual,
            SourceFilePath: zipPath,
            DisplayOrder: manifest.DisplayOrder,
            Enabled: manifest.Enabled);
        IProgress<DictionaryDownloadProgress> combined = CreateProgressBridge(
            manifest.Id, PackUpgradeAction.ReimportLocalZip, "Reimporting dictionary...", progress);

        await Task.Run(
            () => new YomitanZipImporter().ImportZip(zipPath, stagingDir, manifest.Id, isStarterPack: false, combined, cancellationToken, options),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> ResolveWiktionaryDownloadUrlAsync(string packId, CancellationToken cancellationToken)
    {
        IReadOnlyList<WiktionaryLanguagePair> pairs = await WiktionaryCatalogClient
            .FetchAllMainPairsAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (WiktionaryLanguagePair pair in pairs)
        {
            if (string.Equals(WiktionaryCatalogClient.BuildPackId(pair.SourceCode, pair.TargetCode), packId, StringComparison.OrdinalIgnoreCase))
                return pair.DownloadUrl;
        }

        return null;
    }

    private IProgress<DictionaryDownloadProgress> CreateProgressBridge(
        string packId,
        PackUpgradeAction action,
        string fallbackMessage,
        IProgress<DictionaryDownloadProgress>? outerProgress) =>
        new InlineProgress(update =>
        {
            outerProgress?.Report(update);
            double? fraction = update.IsIndeterminate ? null : Math.Clamp(update.Fraction, 0d, 1d);
            string message = string.IsNullOrWhiteSpace(update.Stage) ? fallbackMessage : update.Stage;
            SetState(new PackUpgradeState(packId, PackUpgradePhase.Upgrading, action, message, fraction));
        });

    private sealed class InlineProgress(Action<DictionaryDownloadProgress> onReport) : IProgress<DictionaryDownloadProgress>
    {
        public void Report(DictionaryDownloadProgress value) => onReport(value);
    }

    private string CreateStagingDirectory(string packId) =>
        Path.Combine(_manager.WorkDirectory, $"upgrade-{packId}-{Guid.NewGuid():N}");

    private void SetIdleState(string packId) =>
        SetState(new PackUpgradeState(packId, PackUpgradePhase.Idle, PackUpgradeAction.None, string.Empty));

    private void SetState(PackUpgradeState state)
    {
        lock (_stateLock) _states[state.PackId] = state;
        RaiseUpgradeStatesChanged();
    }

    private void RaiseUpgradeStatesChanged()
    {
        if (!_manager.IsDisposed) UpgradeStatesChanged?.Invoke();
    }

    private static string GetActionMessage(PackUpgradeAction action) => action switch
    {
        PackUpgradeAction.RebuildIndexLocally => "Rebuilding dictionary index...",
        PackUpgradeAction.ReimportManaged => "Updating dictionary...",
        PackUpgradeAction.ReimportLocalZip => "Reimporting dictionary...",
        _ => "Checking dictionary...",
    };

    private static string FormatFailureMessage(Exception ex) => ex switch
    {
        HttpRequestException => "Upgrade failed: offline or download error.",
        TimeoutException => "Upgrade failed: download timed out.",
        FileNotFoundException => "Upgrade failed: source archive not found.",
        _ => $"Upgrade failed: {ex.Message}",
    };
}
