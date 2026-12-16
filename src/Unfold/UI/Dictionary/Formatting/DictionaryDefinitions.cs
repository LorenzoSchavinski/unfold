using System;
using System.Collections.Generic;
using System.Linq;
using Unfold.Models;

namespace Unfold.UI.Dictionary;

internal static class DictionaryDefinitions
{
    internal const int CompactTarget = 4;
    internal const int CompactMaximum = 5;
    private const int MaxMajorGroupsInCompact = 4;
    private readonly record struct GroupInfo(string? Expression, string? Reading, string? Heading, int Count);

    internal static FormattedPackView Format(IReadOnlyList<FormattedSenseGroup> groups,
        string expression, string? reading, int target, int maximum)
    {
        int total = groups.Sum(g => g.Senses.Count);
        var counts = CompactCounts(groups, g => new(g.Expression, g.Reading, g.Heading, g.Senses.Count),
            total, expression, reading, target, maximum);
        if (counts is null) return new(groups, groups, total, total);
        var compact = new List<FormattedSenseGroup>();
        for (int i = 0; i < groups.Count; i++)
        {
            if (counts[i] == 0) continue;
            var group = groups[i];
            compact.Add(counts[i] == group.Senses.Count ? group : group with { Senses = group.Senses.Take(counts[i]).ToArray() });
        }
        return new(compact, groups, counts.Sum(), total);
    }

    internal static FormattedPackView FromSnapshot(DictionarySnapshotPayload snapshot, bool compactOnly)
    {
        var groups = snapshot.Groups?.Where(group => group.Senses is { Count: > 0 }).ToArray() ?? [];
        // Previews cannot expand. Select the same senses before allocating their formatted copies.
        int[]? counts = compactOnly
            ? CompactCounts(groups, g => new(g.Expression, g.Reading, g.Heading, g.Senses.Count),
                groups.Sum(g => g.Senses.Count), snapshot.Expression, snapshot.Reading, CompactTarget, CompactMaximum)
            : null;
        var formatted = new List<FormattedSenseGroup>();
        for (int i = 0; i < groups.Length; i++)
        {
            var group = groups[i];
            int count = counts?[i] ?? group.Senses.Count;
            if (count == 0) continue;
            var senses = group.Senses.Take(count).Select(s => new FormattedSense(s.Gloss, s.Warnings ?? [])).ToArray();
            formatted.Add(new(group.Expression, group.Reading, group.Heading, senses));
        }
        return Format(formatted, snapshot.Expression, snapshot.Reading, CompactTarget, CompactMaximum);
    }

    private static int[]? CompactCounts<T>(IEnumerable<T> groups, Func<T, GroupInfo> describe, int senseCount,
        string primaryExpr, string? primaryRead, int compactTarget, int compactMax)
    {
        compactMax = Math.Max(1, compactMax);
        if (senseCount <= compactMax) return null;
        GroupInfo[] allGroups = groups.Select(describe).ToArray();
        int n = allGroups.Length;
        var priority = new List<int>(n);
        for (int i = 0; i < n; i++) if (IsPrimaryGroup(allGroups[i], primaryExpr, primaryRead)) priority.Add(i);
        for (int i = 0; i < n; i++) if (!IsPrimaryGroup(allGroups[i], primaryExpr, primaryRead)) priority.Add(i);

        var counts = new int[n];
        var picked = new List<int>(MaxMajorGroupsInCompact);
        var seenHeadings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int total = 0;
        int majorCap = Math.Min(MaxMajorGroupsInCompact, compactMax);

        foreach (int idx in priority)
        {
            if (picked.Count >= majorCap) break;
            if (!seenHeadings.Add(allGroups[idx].Heading ?? $"__u_{idx}")) continue;
            counts[idx] = 1;
            picked.Add(idx);
            total++;
        }

        int budget = Math.Clamp(Math.Max(compactTarget, total), 1, compactMax);
        for (bool progressed = true; total < budget && progressed;)
        {
            progressed = false;
            foreach (int idx in picked)
            {
                if (total >= budget) break;
                if (counts[idx] < allGroups[idx].Count) { counts[idx]++; total++; progressed = true; }
            }
        }

        if (total < budget)
            foreach (int idx in priority)
                while (total < budget && counts[idx] < allGroups[idx].Count) { counts[idx]++; total++; }

        return counts;
    }

    private static bool IsPrimaryGroup(GroupInfo group, string primaryExpr, string? primaryRead) =>
        string.Equals(group.Expression ?? string.Empty, primaryExpr, StringComparison.Ordinal)
        && (string.IsNullOrWhiteSpace(primaryRead)
            ? string.IsNullOrWhiteSpace(group.Reading)
            : string.IsNullOrWhiteSpace(group.Reading) || string.Equals(group.Reading, primaryRead, StringComparison.Ordinal));
}
