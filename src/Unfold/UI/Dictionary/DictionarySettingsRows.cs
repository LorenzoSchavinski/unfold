using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Unfold.Dictionary;

namespace Unfold.UI.Dictionary;

internal sealed record LanguageOption(string Code, string Label)
{
    public static LanguageOption[] FromCodes(IEnumerable<string> codes) => codes
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(code => new LanguageOption(code, WiktionaryCatalogClient.GetLanguageDisplayName(code)))
        .OrderBy(option => option.Label, StringComparer.CurrentCultureIgnoreCase)
        .ToArray();
}

internal sealed record StarterPackRow(DictionaryStarterPack Pack, bool IsInstalled);

internal sealed record WiktionaryPairRow(WiktionaryLanguagePair Pair, bool IsInstalled);

internal sealed record InstalledPackRow(
    string Id,
    string Title,
    string Badge,
    string Stats,
    string Attribution,
    bool Enabled,
    string UpgradeMessage,
    bool HasUpgradeStatus,
    bool IsUpgradeWarning,
    bool ShowRetryButton,
    bool ShowReselectButton)
{
    private const double BytesPerKilobyte = 1024.0;
    private const double BytesPerMegabyte = 1024.0 * 1024.0;
    private const int Thousand = 1000;

    public static InstalledPackRow From(DictionaryPackManifest manifest, PackUpgradeState? upgradeState = null)
    {
        bool hasUpgradeStatus = upgradeState is { Phase: not PackUpgradePhase.Idle };
        return new(
            manifest.Id,
            manifest.Title,
            FormatBadge(manifest),
            $"{FormatEntryCounts(manifest)} · {FormatBytes(manifest.InstalledBytes)}",
            manifest.Attribution,
            manifest.Enabled,
            hasUpgradeStatus ? upgradeState!.Message : string.Empty,
            hasUpgradeStatus,
            upgradeState?.Phase is PackUpgradePhase.Failed or PackUpgradePhase.NeedsManualReselect,
            upgradeState?.CanRetry == true,
            upgradeState?.CanReselect == true);
    }

    // Yomitan's index.json languages are optional, so custom packs may carry none.
    private static string FormatBadge(DictionaryPackManifest manifest) =>
        string.IsNullOrWhiteSpace(manifest.SourceLanguage) || string.IsNullOrWhiteSpace(manifest.TargetLanguage)
            ? manifest.Kind.ToString()
            : $"{manifest.SourceLanguage.ToUpperInvariant()} → {manifest.TargetLanguage.ToUpperInvariant()} · {manifest.Kind}";

    private static string FormatEntryCounts(DictionaryPackManifest manifest) => manifest.Kind switch
    {
        DictionaryPackKind.Terms => $"{FormatCount(manifest.TermCount)} terms",
        DictionaryPackKind.Kanji => $"{FormatCount(manifest.KanjiCount)} kanji",
        DictionaryPackKind.Mixed => $"{FormatCount(manifest.TermCount)} terms · {FormatCount(manifest.KanjiCount)} kanji",
        _ => throw new ArgumentOutOfRangeException(nameof(manifest), manifest.Kind, "Unknown dictionary pack kind."),
    };

    private static string FormatCount(int count) => count switch
    {
        >= 10 * Thousand => string.Create(CultureInfo.InvariantCulture, $"{count / Thousand}k"),
        >= Thousand => string.Create(CultureInfo.InvariantCulture, $"{count / (double)Thousand:0.#}k"),
        _ => count.ToString(CultureInfo.InvariantCulture),
    };

    private static string FormatBytes(long bytes) => bytes >= BytesPerMegabyte
        ? string.Create(CultureInfo.InvariantCulture, $"{bytes / BytesPerMegabyte:0.0} MB")
        : string.Create(CultureInfo.InvariantCulture, $"{bytes / BytesPerKilobyte:0} KB");
}
