using System;
using System.Collections.Generic;
using System.Linq;
using Unfold.Models;

namespace Unfold.UI.Dictionary;

internal static class DictionaryDefinitions
{
    private const int MaxMajorGroupsInCompact = 4;
    private readonly record struct GroupInfo(string? Expression, string? Reading, string? Heading, int Count);

    internal static FormattedPackView Format(IReadOnlyList<FormattedSenseGroup> groups,
        string expression, string? reading, int target, int maximum)
    {
        int total = groups.Sum(g => g.Senses.Count);
        if (total <= Math.Max(1, maximum)) return new(groups, groups, total, total);
        var counts = Select(groups.Select(g => new GroupInfo(g.Expression, g.Reading, g.Heading, g.Senses.Count)).ToArray(),
            expression, reading, target, maximum);
        var compact = new List<FormattedSenseGroup>();
        for (int i = 0; i < groups.Count; i++)
        {
            if (counts[i] == 0) continue;
            var group = groups[i];
            compact.Add(counts[i] == group.Senses.Count ? group : group with { Senses = group.Senses.Take(counts[i]).ToArray() });
        }
        return new(compact, groups, counts.Sum(), total);
    }

    internal static IReadOnlyList<FormattedSenseGroup> FromSnapshot(DictionarySnapshotPayload snapshot, int? limit = null)
    {
        var groups = snapshot.Groups?.Where(g => g.Senses is { Count: > 0 }).ToArray() ?? [];
        var counts = limit is int max
            ? Select(groups.Select(g => new GroupInfo(g.Expression, g.Reading, g.Heading, g.Senses.Count)).ToArray(),
                snapshot.Expression, snapshot.Reading, max, max)
            : null;
        var result = new List<FormattedSenseGroup>();
        for (int i = 0; i < groups.Length; i++)
        {
            var group = groups[i];
            int count = counts?[i] ?? group.Senses.Count;
            if (count == 0) continue;
            var senses = group.Senses.Take(count).Select(s => new FormattedSense(s.Gloss, s.Warnings ?? [])).ToArray();
            result.Add(new(group.Expression, group.Reading, group.Heading, senses));
        }
        return result;
    }

    private static int[] Select(IReadOnlyList<GroupInfo> allGroups, string primaryExpr, string? primaryRead,
        int compactTarget, int compactMax)
    {
        compactMax = Math.Max(1, compactMax);
        int n = allGroups.Count;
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
