using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Text;
using System.Threading;
using Unfold.Models;
using Unfold.Storage;

namespace Unfold.Dictionary;

public enum PackUpgradeAction
{
    None,
    RebuildIndexLocally,
    ReimportManaged,
    ReimportLocalZip,
    NeedsManualReselect,
}

public enum PackUpgradePhase
{
    Idle,
    Checking,
    Upgrading,
    Failed,
    NeedsManualReselect,
}

public sealed record PackUpgradeState(
    string PackId,
    PackUpgradePhase Phase,
    PackUpgradeAction Action,
    string Message,
    double? Progress = null,
    bool CanRetry = false,
    bool CanReselect = false);

public sealed record PackUpgradePlan(
    DictionaryPackManifest Manifest,
    PackUpgradeAction Action,
    string? ManagedDownloadUrl,
    string? ManagedSha256,
    string? LocalZipPath);

internal static class PackSourceKinds
{
    public const string Starter = "starter";
    public const string Wiktionary = "wiktionary";
    public const string Manual = "manual";
}

internal static class PackFileHelpers
{
    private const string CustomPackIdPrefix = "custom-";
    private const int MaxPackIdLength = 96;
    private const int MaxSlugLength = 32;
    private const int ShortGuidLength = 8;
    private static readonly int[] DeleteRetryDelaysMs = { 50, 150, 400 };

    public static bool IsValidPackId(string? packId) =>
        !string.IsNullOrEmpty(packId)
        && packId.Length <= MaxPackIdLength
        && packId.All(static c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');

    public static DictionaryPackManifest? LoadManifest(string packDirectory) =>
        JsonFileStore.LoadOrDefault<DictionaryPackManifest?>(
            Path.Combine(packDirectory, CompiledPackFormat.ManifestFileName),
            static () => null);

    public static bool TryDeleteDirectoryWithRetry(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return true;
            }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= DeleteRetryDelaysMs.Length) return false;
                Thread.Sleep(DeleteRetryDelaysMs[attempt]);
            }
        }
    }

    public static string CreateCustomPackId(string zipPath)
    {
        string name = Path.GetFileNameWithoutExtension(zipPath).ToLowerInvariant();
        var slug = new StringBuilder(MaxSlugLength);
        foreach (char c in name)
        {
            if (slug.Length == MaxSlugLength) break;
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') slug.Append(c);
            else if (slug.Length > 0 && slug[^1] != '-') slug.Append('-');
        }

        string trimmedSlug = slug.ToString().TrimEnd('-');
        string shortGuid = Guid.NewGuid().ToString("N")[..ShortGuidLength];
        return trimmedSlug.Length == 0
            ? $"{CustomPackIdPrefix}{shortGuid}"
            : $"{CustomPackIdPrefix}{trimmedSlug}-{shortGuid}";
    }

    public static Action<LocalAiDownloadProgress>? ToDownloadCallback(
        string packId,
        IProgress<DictionaryDownloadProgress>? progress) =>
        progress is null
            ? null
            : update => progress.Report(new DictionaryDownloadProgress(
                packId, update.Stage, update.BytesDownloaded, update.TotalBytes ?? 0, update.Fraction, update.IsIndeterminate));

    // Import buffers land on the large object heap; compacting it returns that memory to Windows.
    public static void CompactLargeObjectHeap()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    public static (string Directory, DictionaryPackManifest Manifest)[] ScanInstalledPacks(string dictionariesDirectory)
    {
        var packs = new List<(string Directory, DictionaryPackManifest Manifest)>();
        foreach (string directory in Directory.EnumerateDirectories(dictionariesDirectory))
        {
            DictionaryPackManifest? manifest = LoadManifest(directory);
            if (manifest is not null
                && IsValidPackId(manifest.Id)
                && string.Equals(manifest.Id, Path.GetFileName(directory), StringComparison.OrdinalIgnoreCase))
            {
                packs.Add((directory, manifest));
            }
        }

        return packs
            .OrderBy(pack => pack.Manifest.DisplayOrder)
            .ThenByDescending(pack => pack.Manifest.Enabled)
            .ThenByDescending(pack => pack.Manifest.IsStarterPack)
            .ThenBy(pack => pack.Manifest.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public static int GetNextDisplayOrder(string dictionariesDirectory)
    {
        int maxOrder = -1;
        foreach ((_, DictionaryPackManifest manifest) in ScanInstalledPacks(dictionariesDirectory))
        {
            if (manifest.DisplayOrder < int.MaxValue && manifest.DisplayOrder > maxOrder)
                maxOrder = manifest.DisplayOrder;
        }

        return maxOrder + 1;
    }
}
