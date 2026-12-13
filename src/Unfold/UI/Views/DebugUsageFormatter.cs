using System;
using System.Collections.Generic;
using System.Globalization;
using Unfold.Models;

namespace Unfold.UI.Views;

internal static class DebugUsageFormatter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string FormatRowTokenSummary(DebugRequestRecord entry)
    {
        if (IsTranslation(entry.Kind))
            return entry.FromCache ? "cached" : "free";

        if (entry.FromCache)
            return "0 tok (cached)";

        if (!entry.HasExactUsage)
            return AppendCost("tokens unknown", entry.CostUsd);

        if (!entry.Succeeded && entry.TotalTokens == 0)
            return "0 tok";

        string baseSummary = string.Create(
            Inv,
            $"{entry.InputTokens:N0} in \u00B7 {entry.OutputTokens:N0} out");

        return AppendCost(baseSummary, entry.CostUsd);
    }

    public static string FormatInspectorTokenSummary(DebugRequestRecord entry)
    {
        if (IsTranslation(entry.Kind) || entry.FromCache || !entry.HasExactUsage || (!entry.Succeeded && entry.TotalTokens == 0))
            return FormatRowTokenSummary(entry);

        if (entry.CacheReadTokens <= 0 && entry.CacheWriteTokens <= 0)
            return FormatRowTokenSummary(entry);

        string baseSummary = string.Create(
            Inv,
            $"{entry.InputTokens:N0} in ({entry.CacheReadTokens:N0} read, {entry.CacheWriteTokens:N0} write) \u00B7 {entry.OutputTokens:N0} out");

        return AppendCost(baseSummary, entry.CostUsd);
    }

    public static string FormatUsd(double usd)
    {
        double value = double.IsFinite(usd) && usd >= 0 ? usd : 0;
        if (value < 0.01)
            return string.Create(Inv, $"${value:0.0000}");
        if (value < 0.1)
            return string.Create(Inv, $"${value:0.000}");
        return string.Create(Inv, $"${value:0.00}");
    }

    public static string FormatLookupsMain(SessionUsageTotals t) =>
        string.Create(Inv, $"{t.AiRequests:N0} AI");

    public static string FormatLookupsSub(SessionUsageTotals t)
    {
        var parts = new List<string>(3)
        {
            string.Create(Inv, $"{t.CacheHits:N0} cached"),
        };

        if (t.Errors > 0)
            parts.Add(string.Create(Inv, $"{t.Errors:N0} err"));
        if (t.Translations > 0)
            parts.Add(string.Create(Inv, $"{t.Translations:N0} tr"));

        return string.Join(", ", parts);
    }

    public static string FormatInputMain(SessionUsageTotals t) =>
        t.UnknownUsageRequests > 0 && t.InputTokens == 0
            ? "unknown"
            : FormatCount(t.InputTokens);

    public static string FormatInputSub(SessionUsageTotals t)
    {
        if (t.CacheReadTokens > 0 || t.CacheWriteTokens > 0)
            return string.Create(Inv, $"{t.CacheReadTokens:N0} read \u00B7 {t.CacheWriteTokens:N0} write");

        return "no cache yet";
    }

    public static string FormatOutputMain(SessionUsageTotals t) =>
        t.UnknownUsageRequests > 0 && t.OutputTokens == 0
            ? "unknown"
            : FormatCount(t.OutputTokens);

    public static string FormatOutputSub(SessionUsageTotals t)
    {
        if (t.UnknownUsageRequests > 0)
        {
            return t.TotalTokens == 0
                ? string.Create(Inv, $"{t.UnknownUsageRequests:N0} unknown")
                : string.Create(Inv, $"{FormatCount(t.TotalTokens)} reported \u00B7 {t.UnknownUsageRequests:N0} unknown");
        }

        return string.Create(Inv, $"{FormatCount(t.TotalTokens)} total");
    }

    public static string FormatCostMain(SessionUsageTotals t) =>
        t.CostReportedRequests > 0 ? FormatUsd(t.KnownCostUsd) : "n/a";

    public static string FormatCostSub(SessionUsageTotals t)
    {
        if (t.CostReportedRequests == 0)
            return "claude reports cost";
        if (t.CostReportedRequests < t.AiRequests)
            return string.Create(Inv, $"{t.CostReportedRequests:N0}/{t.AiRequests:N0} reported");
        return "api equiv";
    }

    private static string FormatCount(long count) =>
        string.Create(Inv, $"{count:N0}");

    private static bool IsTranslation(string? kind) =>
        string.Equals(kind, "Translation", StringComparison.OrdinalIgnoreCase);

    private static string AppendCost(string summary, double? costUsd) =>
        costUsd is double c && double.IsFinite(c) && c >= 0
            ? $"{summary} \u00B7 {FormatUsd(c)}"
            : summary;
}
