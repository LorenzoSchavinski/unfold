using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;

namespace Unfold.Providers;

public sealed class LocalAiRuntimeManager : IDisposable
{
    private const string ServerExecutableName = "llama-server.exe";
    private const string RuntimeInfoFileName = "runtime-info.json";
    private const string VulkanVariant = "vulkan";
    private const string CpuVariant = "cpu";
    private const long MinimumModelSizeBytes = 1_000_000L;
    private const int DownloadBufferSize = 81_920;
    private const int ProgressThrottleMs = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _downloadGate = new(1, 1);
    private int _disposed;

    public LocalAiRuntimeManager()
    {
        BaseDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Unfold",
            "local-ai");
        RuntimeDirectory = Path.Combine(BaseDirectory, "runtime");
        ModelsDirectory = Path.Combine(BaseDirectory, "models");
        ServerExecutablePath = Path.Combine(RuntimeDirectory, ServerExecutableName);

        _httpClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Unfold");
    }

    public string BaseDirectory { get; }
    public string RuntimeDirectory { get; }
    public string ModelsDirectory { get; }
    public string ServerExecutablePath { get; }

    public event Action? StateChanged;

    public bool IsRuntimeInstalled(out bool usingVulkanGpu)
    {
        usingVulkanGpu = false;
        if (!File.Exists(ServerExecutablePath))
        {
            return false;
        }

        string infoPath = Path.Combine(RuntimeDirectory, RuntimeInfoFileName);
        if (!File.Exists(infoPath))
        {
            return true;
        }

        try
        {
            RuntimeInfo? info = JsonSerializer.Deserialize<RuntimeInfo>(File.ReadAllText(infoPath), JsonOptions);
            usingVulkanGpu = string.Equals(info?.Variant, VulkanVariant, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            usingVulkanGpu = false;
        }

        return true;
    }

    public string? ResolveModelPath(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.LocalAiPreset == LocalAiPresetKind.Custom)
        {
            string customPath = settings.LocalAiCustomModelPath?.Trim() ?? string.Empty;
            if (customPath.Length == 0 || !customPath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            try
            {
                string fullPath = Path.GetFullPath(customPath);
                return File.Exists(fullPath) ? fullPath : null;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }

        LocalAiModelPreset? preset = ProviderModelCatalog.FindLocalAiPreset(settings.LocalAiPreset);
        return preset is null ? null : Path.Combine(ModelsDirectory, preset.FileName);
    }

    public bool IsModelInstalled(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return IsValidModelFile(ResolveModelPath(settings));
    }

    public LocalAiStatusSnapshot GetStatus(AppSettings settings, bool isServerRunning)
    {
        ArgumentNullException.ThrowIfNull(settings);

        bool runtimeInstalled = IsRuntimeInstalled(out bool usingVulkanGpu);
        string? resolvedPath = ResolveModelPath(settings);
        bool modelInstalled = IsValidModelFile(resolvedPath);
        string? activeModelPath = modelInstalled ? resolvedPath : null;

        string summaryText = (runtimeInstalled, modelInstalled) switch
        {
            (true, true) => usingVulkanGpu && settings.LocalAiPreferGpu ? "Ready (Vulkan GPU)" : "Ready (CPU)",
            (true, false) => settings.LocalAiPreset == LocalAiPresetKind.Custom
                ? "Select a .gguf model file"
                : "Model not downloaded yet",
            (false, true) => "Local AI engine not downloaded yet",
            (false, false) => settings.LocalAiPreset == LocalAiPresetKind.Custom
                ? "Select a .gguf model file"
                : "Engine & model not downloaded yet"
        };

        return new LocalAiStatusSnapshot(
            runtimeInstalled,
            usingVulkanGpu,
            modelInstalled,
            isServerRunning,
            activeModelPath,
            summaryText);
    }

    public async Task EnsureDownloadedAsync(
        AppSettings settings,
        Action<LocalAiDownloadProgress>? onProgress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfDisposed();

        if (settings.LocalAiPreset == LocalAiPresetKind.Custom && !IsModelInstalled(settings))
        {
            throw new InvalidOperationException("Choose a valid local .gguf model file first.");
        }

        bool changed = false;
        await _downloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            if (!IsRuntimeInstalled(out bool usingVulkanGpu) || (settings.LocalAiPreferGpu && !usingVulkanGpu))
            {
                await DownloadAndInstallRuntimeAsync(settings.LocalAiPreferGpu, onProgress, cancellationToken)
                    .ConfigureAwait(false);
                changed = true;
            }

            if (settings.LocalAiPreset != LocalAiPresetKind.Custom && !IsModelInstalled(settings))
            {
                LocalAiModelPreset preset = ProviderModelCatalog.FindLocalAiPreset(settings.LocalAiPreset)
                    ?? throw new InvalidOperationException($"Unknown local AI preset: {settings.LocalAiPreset}.");

                await DownloadModelAsync(preset, onProgress, cancellationToken).ConfigureAwait(false);
                changed = true;
            }
        }
        finally
        {
            ReleaseDownloadGate();
        }

        if (changed)
        {
            StateChanged?.Invoke();
        }
    }

    public async Task EnsureCpuRuntimeAsync(
        Action<LocalAiDownloadProgress>? onProgress,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();

        await _downloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            await DownloadAndInstallRuntimeAsync(useVulkan: false, onProgress, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            ReleaseDownloadGate();
        }

        StateChanged?.Invoke();
    }

    public bool TryDeleteModel(LocalAiPresetKind presetKind)
    {
        if (presetKind == LocalAiPresetKind.Custom)
        {
            return false;
        }

        LocalAiModelPreset? preset = ProviderModelCatalog.FindLocalAiPreset(presetKind);
        if (preset is null)
        {
            return false;
        }

        string path = Path.Combine(ModelsDirectory, preset.FileName);
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        StateChanged?.Invoke();
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _httpClient.Dispose();
        _downloadGate.Dispose();
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    private void ReleaseDownloadGate()
    {
        try
        {
            _downloadGate.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task DownloadAndInstallRuntimeAsync(
        bool useVulkan,
        Action<LocalAiDownloadProgress>? onProgress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(BaseDirectory);

        string url = useVulkan ? ProviderModelCatalog.LocalAiVulkanRuntimeUrl : ProviderModelCatalog.LocalAiCpuRuntimeUrl;
        string variant = useVulkan ? VulkanVariant : CpuVariant;
        string id = Guid.NewGuid().ToString("N");
        string tempZipPath = Path.Combine(BaseDirectory, $"runtime-{variant}-{id}.zip.part");
        string stagingDir = Path.Combine(BaseDirectory, $"runtime-staging-{id}");

        try
        {
            await DownloadFileAsync(url, tempZipPath, "Downloading local AI engine...", null, onProgress, cancellationToken)
                .ConfigureAwait(false);

            onProgress?.Invoke(new LocalAiDownloadProgress("Extracting local AI engine...", 0, null, 0.0, true));

            ExtractZipSafely(tempZipPath, stagingDir, cancellationToken);

            string sourceDir = FlattenSingleRootDirectory(stagingDir);
            if (!File.Exists(Path.Combine(sourceDir, ServerExecutableName)))
            {
                throw new InvalidDataException($"Downloaded archive did not contain {ServerExecutableName}.");
            }

            string infoJson = JsonSerializer.Serialize(new RuntimeInfo(ProviderModelCatalog.LocalAiRuntimeTag, variant), JsonOptions);
            await File.WriteAllTextAsync(Path.Combine(sourceDir, RuntimeInfoFileName), infoJson, cancellationToken)
                .ConfigureAwait(false);

            SwapRuntimeDirectory(sourceDir);
        }
        finally
        {
            TryDeleteFile(tempZipPath);
            TryDeleteDirectory(stagingDir);
        }
    }

    private async Task DownloadModelAsync(
        LocalAiModelPreset preset,
        Action<LocalAiDownloadProgress>? onProgress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(ModelsDirectory);

        string modelPath = Path.Combine(ModelsDirectory, preset.FileName);
        string partPath = modelPath + ".part";
        string stage = $"Downloading {preset.DisplayName}...";

        try
        {
            await DownloadFileAsync(preset.DownloadUrl, partPath, stage, preset.ApproximateBytes, onProgress, cancellationToken)
                .ConfigureAwait(false);

            long downloadedBytes = new FileInfo(partPath).Length;
            if (downloadedBytes <= MinimumModelSizeBytes)
            {
                throw new InvalidDataException($"Downloaded model file is unexpectedly small ({downloadedBytes} bytes).");
            }

            File.Move(partPath, modelPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(partPath);
            throw;
        }
    }

    private async Task DownloadFileAsync(
        string url,
        string destinationPath,
        string stage,
        long? fallbackTotalBytes,
        Action<LocalAiDownloadProgress>? onProgress,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _httpClient
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        long? totalBytes = response.Content.Headers.ContentLength ?? fallbackTotalBytes;
        if (totalBytes is <= 0)
        {
            totalBytes = null;
        }

        if (onProgress is not null)
        {
            ReportProgress(onProgress, stage, 0, totalBytes);
        }

        await using Stream responseStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using FileStream fileStream = new(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            DownloadBufferSize,
            useAsync: true);

        byte[] buffer = new byte[DownloadBufferSize];
        long bytesDownloaded = 0;
        long lastReportTick = Environment.TickCount64;

        while (true)
        {
            int bytesRead = await responseStream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (bytesRead == 0)
            {
                break;
            }

            await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
            bytesDownloaded += bytesRead;

            if (onProgress is not null)
            {
                long now = Environment.TickCount64;
                if (now - lastReportTick >= ProgressThrottleMs)
                {
                    lastReportTick = now;
                    ReportProgress(onProgress, stage, bytesDownloaded, totalBytes);
                }
            }
        }

        await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);

        if (onProgress is not null)
        {
            ReportProgress(onProgress, stage, bytesDownloaded, totalBytes ?? bytesDownloaded);
        }
    }

    private static void ReportProgress(
        Action<LocalAiDownloadProgress> onProgress,
        string stage,
        long bytesDownloaded,
        long? totalBytes)
    {
        if (totalBytes is > 0)
        {
            double fraction = Math.Clamp((double)bytesDownloaded / totalBytes.Value, 0.0, 1.0);
            onProgress(new LocalAiDownloadProgress(stage, bytesDownloaded, totalBytes, fraction, false));
            return;
        }

        onProgress(new LocalAiDownloadProgress(stage, bytesDownloaded, null, 0.0, true));
    }

    private static void ExtractZipSafely(string zipPath, string stagingDir, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(stagingDir);
        string stagingFull = Path.GetFullPath(stagingDir);
        string stagingRootWithSep = stagingFull.EndsWith(Path.DirectorySeparatorChar)
            || stagingFull.EndsWith(Path.AltDirectorySeparatorChar)
            ? stagingFull
            : stagingFull + Path.DirectorySeparatorChar;

        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(entry.Name)
                || entry.FullName.EndsWith('/')
                || entry.FullName.EndsWith('\\'))
            {
                continue;
            }

            string destinationPath = Path.GetFullPath(Path.Combine(stagingDir, entry.FullName));
            if (!destinationPath.StartsWith(stagingRootWithSep, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Archive entry '{entry.FullName}' escapes extraction directory.");
            }

            string? parentDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            entry.ExtractToFile(destinationPath, overwrite: true);
        }
    }

    private static string FlattenSingleRootDirectory(string stagingDir)
    {
        string current = stagingDir;
        while (Directory.GetFiles(current).Length == 0)
        {
            string[] subDirs = Directory.GetDirectories(current);
            if (subDirs.Length != 1)
            {
                break;
            }

            current = subDirs[0];
        }

        return current;
    }

    private void SwapRuntimeDirectory(string sourceDir)
    {
        string? backupDir = null;
        if (Directory.Exists(RuntimeDirectory))
        {
            backupDir = Path.Combine(BaseDirectory, $"runtime-old-{Guid.NewGuid():N}");
            Directory.Move(RuntimeDirectory, backupDir);
        }

        try
        {
            Directory.Move(sourceDir, RuntimeDirectory);
        }
        catch
        {
            if (backupDir is not null && Directory.Exists(backupDir) && !Directory.Exists(RuntimeDirectory))
            {
                try
                {
                    Directory.Move(backupDir, RuntimeDirectory);
                }
                catch (IOException)
                {
                }
            }

            throw;
        }

        if (backupDir is not null)
        {
            TryDeleteDirectory(backupDir);
        }
    }

    private static bool IsValidModelFile(string? path)
    {
        return path is { Length: > 0 }
            && File.Exists(path)
            && new FileInfo(path).Length > MinimumModelSizeBytes;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record RuntimeInfo(string Tag, string Variant);
}
