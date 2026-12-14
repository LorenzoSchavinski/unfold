using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Providers;
using Unfold.Storage;

namespace Unfold.Dictionary;

public sealed class DictionaryPackManager : IDisposable
{
    private const string WorkDirectoryName = ".work";

    private readonly string _workDirectory;
    private readonly HttpClient _httpClient;
    private readonly PackUpgradeCoordinator _upgradeCoordinator;
    private readonly SemaphoreSlim _installGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _readersLock = new();
    private readonly Dictionary<string, CompiledPackReader> _readers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _busyPackIds = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<CompiledPackReader>? _enabledReaders;
    private string? _installingPackId;
    private volatile bool _disposed;

    public DictionaryPackManager(
        string? baseDirectory = null,
        Func<string, string, CancellationToken, Task>? downloadToFileOverride = null)
    {
        DictionariesDirectory = baseDirectory ?? Path.Combine(JsonFileStore.AppDataDirectory, "dictionaries");
        _workDirectory = Path.Combine(DictionariesDirectory, WorkDirectoryName);
        LocalAiArchiveHelper.TryDeleteDirectory(_workDirectory);
        Directory.CreateDirectory(_workDirectory);

        // Redirects are followed manually by LocalAiArchiveHelper so every hop stays HTTPS.
        _httpClient = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _upgradeCoordinator = new PackUpgradeCoordinator(this, downloadToFileOverride);
    }

    public event Action? PacksChanged;

    public event Action? UpgradeStatesChanged
    {
        add => _upgradeCoordinator.UpgradeStatesChanged += value;
        remove => _upgradeCoordinator.UpgradeStatesChanged -= value;
    }

    public string DictionariesDirectory { get; }

    internal string WorkDirectory => _workDirectory;
    internal HttpClient HttpClient => _httpClient;
    internal CancellationToken DisposeToken => _disposeCts.Token;
    internal bool IsDisposed => _disposed;

    public void StartBackgroundUpgrades() { ThrowIfDisposed(); _upgradeCoordinator.StartBackgroundUpgrades(); }
    public Task WaitForBackgroundUpgradesAsync() => _upgradeCoordinator.WaitForBackgroundUpgradesAsync();
    public PackUpgradeState? GetUpgradeState(string packId) { ThrowIfDisposed(); return _upgradeCoordinator.GetUpgradeState(packId); }
    public IReadOnlyDictionary<string, PackUpgradeState> GetUpgradeStates() { ThrowIfDisposed(); return _upgradeCoordinator.GetUpgradeStates(); }

    public Task<DictionaryPackManifest?> RetryUpgradeAsync(
        string packId,
        IProgress<DictionaryDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return _upgradeCoordinator.RetryUpgradeAsync(packId, progress, cancellationToken);
    }

    public Task<DictionaryPackManifest> UpgradeManualPackFromZipAsync(
        string packId,
        string zipPath,
        IProgress<DictionaryDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        return _upgradeCoordinator.UpgradeManualPackFromZipAsync(packId, zipPath, progress, cancellationToken);
    }

    public IReadOnlyList<DictionaryPackManifest> GetInstalledPacks()
    {
        ThrowIfDisposed();
        return PackFileHelpers.ScanInstalledPacks(DictionariesDirectory).Select(pack => pack.Manifest).ToArray();
    }

    public bool IsStarterPackInstalled(string starterPackId)
    {
        ThrowIfDisposed();
        return TryGetPackDirectory(starterPackId, out string packDirectory)
            && PackFileHelpers.LoadManifest(packDirectory) is { IsStarterPack: true };
    }

    public bool HasEnabledPacks() => GetInstalledPacks().Any(pack => pack.Enabled);

    public IReadOnlyList<CompiledPackReader> GetEnabledReaders()
    {
        ThrowIfDisposed();
        lock (_readersLock)
        {
            if (_enabledReaders is not null) return _enabledReaders;

            (string Directory, DictionaryPackManifest Manifest)[] enabled = PackFileHelpers
                .ScanInstalledPacks(DictionariesDirectory)
                .Where(pack => pack.Manifest.Enabled && !_busyPackIds.Contains(pack.Manifest.Id))
                .ToArray();
            var enabledIds = new HashSet<string>(enabled.Select(pack => pack.Manifest.Id), StringComparer.OrdinalIgnoreCase);
            foreach (string staleId in _readers.Keys.Where(id => !enabledIds.Contains(id)).ToArray())
                ReleaseReaderLocked(staleId);

            var readers = new CompiledPackReader[enabled.Length];
            for (int i = 0; i < enabled.Length; i++)
            {
                (string directory, DictionaryPackManifest manifest) = enabled[i];
                if (!_readers.TryGetValue(manifest.Id, out CompiledPackReader? reader))
                {
                    reader = new CompiledPackReader(directory, manifest);
                    _readers[manifest.Id] = reader;
                }

                readers[i] = reader;
            }

            _enabledReaders = readers;
            return readers;
        }
    }

    public Task<DictionaryPackManifest> InstallStarterPackAsync(
        string starterPackId,
        IProgress<DictionaryDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        DictionaryStarterPack pack = DictionaryPackCatalog.FindStarterPack(starterPackId)
            ?? throw new ArgumentException($"Unknown starter pack '{starterPackId}'.", nameof(starterPackId));
        return InstallRemotePackAsync(pack.Id, pack.DownloadUrl, pack.Sha256, isStarterPack: true, progress, cancellationToken);
    }

    // A null or blank expectedSha256 skips hash verification; only rolling upstream packs with no pinned hash pass one.
    public async Task<DictionaryPackManifest> InstallRemotePackAsync(
        string packId,
        string downloadUrl,
        string? expectedSha256,
        bool isStarterPack,
        IProgress<DictionaryDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (!PackFileHelpers.IsValidPackId(packId))
            throw new ArgumentException($"Invalid dictionary pack id '{packId}'.", nameof(packId));
        if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException($"Dictionary download URL must use HTTPS: '{downloadUrl}'.", nameof(downloadUrl));

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        return await RunSerializedAsync(async token =>
        {
            string zipPath = Path.Combine(_workDirectory, $"{packId}-{Guid.NewGuid():N}.zip.part");
            try
            {
                await LocalAiArchiveHelper.DownloadFileAsync(
                    _httpClient,
                    downloadUrl,
                    zipPath,
                    $"Downloading {packId}...",
                    null,
                    expectedSha256,
                    PackFileHelpers.ToDownloadCallback(packId, progress),
                    token).ConfigureAwait(false);

                DictionaryPackManifest? existing = TryGetPackDirectory(packId, out string existingDir)
                    ? PackFileHelpers.LoadManifest(existingDir)
                    : null;
                var options = new YomitanImportOptions(
                    SourceKind: PackUpgradePlanner.ResolveSourceKind(packId, isStarterPack),
                    SourceUrl: downloadUrl,
                    SourceSha256: string.IsNullOrWhiteSpace(expectedSha256) ? null : expectedSha256,
                    DisplayOrder: existing?.DisplayOrder ?? PackFileHelpers.GetNextDisplayOrder(DictionariesDirectory),
                    Enabled: existing?.Enabled ?? true);

                DictionaryPackManifest manifest = await CompileAndInstallAsync(
                    zipPath, packId, isStarterPack, options, progress, token).ConfigureAwait(false);
                _upgradeCoordinator.ClearState(packId);
                return manifest;
            }
            finally
            {
                LocalAiArchiveHelper.TryDeleteFile(zipPath);
            }
        }, linkedCts.Token).ConfigureAwait(false);
    }

    public async Task<DictionaryPackManifest> ImportCustomZipAsync(
        string zipPath,
        IProgress<DictionaryDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        if (!string.Equals(Path.GetExtension(zipPath), ".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Dictionary import requires a .zip file.", nameof(zipPath));
        if (!File.Exists(zipPath))
            throw new FileNotFoundException("Dictionary zip file was not found.", zipPath);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        return await RunSerializedAsync(token =>
        {
            var options = new YomitanImportOptions(
                SourceKind: PackSourceKinds.Manual,
                SourceFilePath: zipPath,
                DisplayOrder: PackFileHelpers.GetNextDisplayOrder(DictionariesDirectory),
                Enabled: true);
            return CompileAndInstallAsync(
                zipPath, PackFileHelpers.CreateCustomPackId(zipPath), isStarterPack: false, options, progress, token);
        }, linkedCts.Token).ConfigureAwait(false);
    }

    public bool SetPackEnabled(string packId, bool enabled)
    {
        ThrowIfDisposed();
        if (!TryGetPackDirectory(packId, out string packDirectory)) return false;

        lock (_readersLock)
        {
            if (_disposed || IsBusyLocked(packId)) return false;

            DictionaryPackManifest? manifest = PackFileHelpers.LoadManifest(packDirectory);
            if (manifest is null) return false;
            if (manifest.Enabled == enabled) return true;

            JsonFileStore.SaveAtomic(
                Path.Combine(packDirectory, CompiledPackFormat.ManifestFileName),
                manifest with { Enabled = enabled });

            if (enabled) _enabledReaders = null;
            else ReleaseReaderLocked(packId);
        }

        RaisePacksChanged();
        return true;
    }

    public bool TryDeletePack(string packId)
    {
        ThrowIfDisposed();
        if (!TryGetPackDirectory(packId, out string packDirectory) || !Directory.Exists(packDirectory)) return false;

        lock (_readersLock)
        {
            if (_disposed || IsBusyLocked(packId)) return false;
            ReleaseReaderLocked(packId);
            _busyPackIds.Add(packId);
        }

        bool deleted;
        try { deleted = PackFileHelpers.TryDeleteDirectoryWithRetry(packDirectory); }
        finally
        {
            lock (_readersLock)
            {
                _busyPackIds.Remove(packId);
                _enabledReaders = null;
            }
        }

        _upgradeCoordinator.ClearState(packId);
        RaisePacksChanged();
        return deleted;
    }

    public void UnloadAllReaders()
    {
        ThrowIfDisposed();
        lock (_readersLock) ReleaseAllReadersLocked();
        _ = Task.Run(PackFileHelpers.CompactLargeObjectHeap);
    }

    public void Dispose()
    {
        lock (_readersLock)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseAllReadersLocked();
        }

        _disposeCts.Cancel();
        _disposeCts.Dispose();
        _httpClient.Dispose();
        _installGate.Dispose();
    }

    internal async Task<T> RunSerializedAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        await _installGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            return await action(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseInstallGate();
        }
    }

    internal IReadOnlyList<(string Directory, DictionaryPackManifest Manifest)> SnapshotInstalledPacks() =>
        PackFileHelpers.ScanInstalledPacks(DictionariesDirectory);

    internal bool TryGetInstalledPack(string packId, out string directory, out DictionaryPackManifest manifest)
    {
        if (TryGetPackDirectory(packId, out directory)
            && PackFileHelpers.LoadManifest(directory) is { } loaded
            && string.Equals(loaded.Id, packId, StringComparison.OrdinalIgnoreCase))
        {
            manifest = loaded;
            return true;
        }

        directory = string.Empty;
        manifest = null!;
        return false;
    }

    internal bool TryBeginPackInstall(string packId)
    {
        lock (_readersLock)
        {
            ThrowIfDisposed();
            if (_busyPackIds.Contains(packId)) return false;
            _installingPackId = packId;
            return true;
        }
    }

    internal void BeginPackInstall(string packId)
    {
        if (!TryBeginPackInstall(packId))
            throw new InvalidOperationException($"Dictionary pack '{packId}' is being deleted.");
    }

    internal void EndPackInstall()
    {
        lock (_readersLock) _installingPackId = null;
    }

    internal void CommitStagedPack(string packId, string stagingDirectory)
    {
        lock (_readersLock)
        {
            ThrowIfDisposed();
            ReleaseReaderLocked(packId);
            LocalAiArchiveHelper.SwapDirectory(stagingDirectory, Path.Combine(DictionariesDirectory, packId), _workDirectory);
        }

        PackFileHelpers.CompactLargeObjectHeap();
        RaisePacksChanged();
    }

    private async Task<DictionaryPackManifest> CompileAndInstallAsync(
        string zipPath,
        string packId,
        bool isStarterPack,
        YomitanImportOptions options,
        IProgress<DictionaryDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        string stagingDirectory = Path.Combine(_workDirectory, $"staging-{Guid.NewGuid():N}");
        BeginPackInstall(packId);
        try
        {
            Directory.CreateDirectory(stagingDirectory);
            DictionaryPackManifest manifest = await Task.Run(
                () => new YomitanZipImporter().ImportZip(zipPath, stagingDirectory, packId, isStarterPack, progress, cancellationToken, options),
                cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            CommitStagedPack(packId, stagingDirectory);
            return manifest;
        }
        finally
        {
            EndPackInstall();
            LocalAiArchiveHelper.TryDeleteDirectory(stagingDirectory);
        }
    }

    private bool IsBusyLocked(string packId) =>
        _busyPackIds.Contains(packId)
        || string.Equals(_installingPackId, packId, StringComparison.OrdinalIgnoreCase);

    private void RaisePacksChanged()
    {
        if (!_disposed) PacksChanged?.Invoke();
    }

    private void ReleaseReaderLocked(string packId)
    {
        _enabledReaders = null;
        if (!_readers.Remove(packId, out CompiledPackReader? reader)) return;
        reader.Unload();
        reader.Dispose();
    }

    private void ReleaseAllReadersLocked()
    {
        foreach (CompiledPackReader reader in _readers.Values)
        {
            reader.Unload();
            reader.Dispose();
        }

        _readers.Clear();
        _enabledReaders = null;
    }

    private bool TryGetPackDirectory(string packId, out string packDirectory)
    {
        if (!PackFileHelpers.IsValidPackId(packId))
        {
            packDirectory = string.Empty;
            return false;
        }

        packDirectory = Path.Combine(DictionariesDirectory, packId);
        return true;
    }

    private void ReleaseInstallGate()
    {
        try { _installGate.Release(); }
        catch (ObjectDisposedException) { }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
