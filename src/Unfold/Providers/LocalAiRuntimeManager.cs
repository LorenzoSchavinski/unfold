using System;
using System.IO;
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

        _httpClient = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _httpClient.Dispose();
        _downloadGate.Dispose();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    private void ReleaseDownloadGate()
    {
        try { _downloadGate.Release(); }
        catch (ObjectDisposedException) { }
    }

    private async Task DownloadAndInstallRuntimeAsync(
        bool useVulkan,
        Action<LocalAiDownloadProgress>? onProgress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(BaseDirectory);

        string url = useVulkan ? ProviderModelCatalog.LocalAiVulkanRuntimeUrl : ProviderModelCatalog.LocalAiCpuRuntimeUrl;
        string expectedSha256 = useVulkan ? ProviderModelCatalog.LocalAiVulkanRuntimeSha256 : ProviderModelCatalog.LocalAiCpuRuntimeSha256;
        string variant = useVulkan ? VulkanVariant : CpuVariant;
        string id = Guid.NewGuid().ToString("N");
        string tempZipPath = Path.Combine(BaseDirectory, $"runtime-{variant}-{id}.zip.part");
        string stagingDir = Path.Combine(BaseDirectory, $"runtime-staging-{id}");

        try
        {
            await LocalAiArchiveHelper
                .DownloadFileAsync(_httpClient, url, tempZipPath, "Downloading local AI engine...", null, expectedSha256, onProgress, cancellationToken)
                .ConfigureAwait(false);

            onProgress?.Invoke(new LocalAiDownloadProgress("Extracting local AI engine...", 0, null, 0.0, true));

            LocalAiArchiveHelper.ExtractZipSafely(tempZipPath, stagingDir, cancellationToken);

            string sourceDir = LocalAiArchiveHelper.FlattenSingleRootDirectory(stagingDir);
            if (!File.Exists(Path.Combine(sourceDir, ServerExecutableName)))
            {
                throw new InvalidDataException($"Downloaded archive did not contain {ServerExecutableName}.");
            }

            string infoJson = JsonSerializer.Serialize(new RuntimeInfo(ProviderModelCatalog.LocalAiRuntimeTag, variant), JsonOptions);
            await File.WriteAllTextAsync(Path.Combine(sourceDir, RuntimeInfoFileName), infoJson, cancellationToken)
                .ConfigureAwait(false);

            LocalAiArchiveHelper.SwapDirectory(sourceDir, RuntimeDirectory, BaseDirectory);
        }
        finally
        {
            LocalAiArchiveHelper.TryDeleteFile(tempZipPath);
            LocalAiArchiveHelper.TryDeleteDirectory(stagingDir);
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
        string expectedSha256 = ProviderModelCatalog.FindLocalAiPresetSha256(preset.Kind)
            ?? throw new InvalidOperationException($"Missing pinned SHA256 hash for local AI preset: {preset.Kind}.");

        try
        {
            await LocalAiArchiveHelper
                .DownloadFileAsync(_httpClient, preset.DownloadUrl, partPath, stage, preset.ApproximateBytes, expectedSha256, onProgress, cancellationToken)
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
            LocalAiArchiveHelper.TryDeleteFile(partPath);
            throw;
        }
    }

    private static bool IsValidModelFile(string? path) =>
        path is { Length: > 0 } && File.Exists(path) && new FileInfo(path).Length > MinimumModelSizeBytes;

    private sealed record RuntimeInfo(string Tag, string Variant);
}
