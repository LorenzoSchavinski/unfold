namespace Unfold.Models;

public enum LocalAiPresetKind
{
    Fast,
    Balanced,
    Quality,
    Custom
}

public sealed record LocalAiModelPreset(
    LocalAiPresetKind Kind,
    string Id,
    string DisplayName,
    string Subtitle,
    string FileName,
    string DownloadUrl,
    long ApproximateBytes);

public sealed record LocalAiDownloadProgress(
    string Stage,
    long BytesDownloaded,
    long? TotalBytes,
    double Fraction,
    bool IsIndeterminate);

public sealed record LocalAiStatusSnapshot(
    bool RuntimeInstalled,
    bool UsingVulkanGpu,
    bool ModelInstalled,
    bool IsServerRunning,
    string? ActiveModelPath,
    string SummaryText);
