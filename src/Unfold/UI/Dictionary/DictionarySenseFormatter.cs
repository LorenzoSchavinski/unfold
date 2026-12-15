using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Unfold.Dictionary;

namespace Unfold.UI.Dictionary;

public sealed record FormattedSense(string Gloss, IReadOnlyList<string> Warnings);

public sealed record FormattedSenseGroup(
    string? Expression,
    string? Reading,
    string? Heading,
    IReadOnlyList<FormattedSense> Senses);

public sealed record FormattedPackView(
    IReadOnlyList<FormattedSenseGroup> CompactGroups,
    IReadOnlyList<FormattedSenseGroup> AllGroups,
    int CompactSenseCount,
    int TotalSenseCount)
{
    public int RemainingSenseCount => Math.Max(0, TotalSenseCount - CompactSenseCount);
}

public static class DictionarySenseFormatter
{
    private const int MaxMajorGroupsInCompact = 4;
    private const int MaxFieldDescriptionLength = 32;
    private static readonly char[] TagSeparators = { ' ', '\t' };
    private static readonly char[] DescriptionCutChars = { '(', ';' };

    private static readonly (string Needle, string Label)[] PosDescriptionRules =
    {
        ("proper noun", "proper noun"), ("auxiliary", "auxiliary"), ("adverb", "adverb"), ("pronoun", "pronoun"),
        ("preposition", "preposition"), ("postposition", "preposition"), ("conjunction", "conjunction"),
        ("interjection", "interjection"), ("determiner", "determiner"), ("article", "determiner"),
        ("numeral", "numeral"), ("numeric", "numeral"), ("counter", "counter"), ("particle", "particle"),
        ("adjective", "adjective"), ("adjectival", "adjective"), ("prefix", "prefix"), ("suffix", "suffix"),
        ("expression", "expression"), ("phrase", "phrase"), ("proverb", "phrase"), ("verb", "verb"), ("noun", "noun")
    };

    private static readonly string[] WarningKeywords =
    {
        "archaic", "obsolete", "dated", "rare", "offensive", "vulgar", "derogatory",
        "slang", "colloquial", "informal", "formal", "honorific", "humble", "polite",
        "figurative", "idiomatic", "literary", "poetic", "regional", "dialect"
    };

    public static FormattedPackView FormatPackView(
        IReadOnlyList<DictionaryTermMatch> entries,
        DictionaryPackMatch? packMatch,
        string primaryExpression,
        string? primaryReading,
        int compactTarget = 4,
        int compactMax = 5)
    {
        if (entries.Count == 0)
            return new FormattedPackView(Array.Empty<FormattedSenseGroup>(), Array.Empty<FormattedSenseGroup>(), 0, 0);

        IReadOnlyDictionary<string, DictionaryTagInfo>? meta = packMatch?.TagMetadata;
        var groups = new List<GroupBuilder>();
        var groupIndex = new Dictionary<(string Expr, string Read, string Heading), GroupBuilder>();

        foreach (DictionaryTermMatch entry in entries)
        {
            string? heading = ResolveHeading(entry, meta);
            IReadOnlyList<string> warnings = ResolveWarnings(entry, meta);
            string expr = entry.Expression ?? string.Empty;
            string read = string.IsNullOrWhiteSpace(entry.Reading) ? string.Empty : entry.Reading.Trim();
            var key = (expr, read, (heading ?? string.Empty).ToLowerInvariant());

            GroupBuilder? group = null;
            foreach (string rawGloss in entry.Glosses)
            {
                string cleaned = CleanGloss(rawGloss);
                if (cleaned.Length == 0) continue;

                if (group is null && !groupIndex.TryGetValue(key, out group))
                {
                    group = new GroupBuilder(expr.Length > 0 ? expr : null, read.Length > 0 ? read : null, heading);
                    groupIndex[key] = group;
                    groups.Add(group);
                }

                group.AddSense(cleaned, warnings);
            }
        }

        var allGroups = groups.Select(g => g.Build()).ToArray();
        int totalSenses = allGroups.Sum(g => g.Senses.Count);
        int maxCount = Math.Max(1, compactMax);
        int targetCount = Math.Clamp(compactTarget, 1, maxCount);
        if (totalSenses <= maxCount) return new FormattedPackView(allGroups, allGroups, totalSenses, totalSenses);

        IReadOnlyList<FormattedSenseGroup> compactGroups = BuildCompactGroups(
            allGroups, primaryExpression, primaryReading, targetCount, maxCount, out int compactSenses);
        return new FormattedPackView(compactGroups, allGroups, compactSenses, totalSenses);
    }

    private static IReadOnlyList<FormattedSenseGroup> BuildCompactGroups(
        IReadOnlyList<FormattedSenseGroup> allGroups,
        string primaryExpr,
        string? primaryRead,
        int compactTarget,
        int compactMax,
        out int compactSenseCount)
    {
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
                if (counts[idx] < allGroups[idx].Senses.Count) { counts[idx]++; total++; progressed = true; }
            }
        }

        if (total < budget)
            foreach (int idx in priority)
                while (total < budget && counts[idx] < allGroups[idx].Senses.Count) { counts[idx]++; total++; }

        var compact = new List<FormattedSenseGroup>(n);
        for (int i = 0; i < n; i++)
        {
            if (counts[i] <= 0) continue;
            FormattedSenseGroup src = allGroups[i];
            IReadOnlyList<FormattedSense> senses = counts[i] == src.Senses.Count ? src.Senses : src.Senses.Take(counts[i]).ToArray();
            compact.Add(new FormattedSenseGroup(src.Expression, src.Reading, src.Heading, senses));
        }

        compactSenseCount = total;
        return compact;
    }

    private static bool IsPrimaryGroup(FormattedSenseGroup group, string primaryExpr, string? primaryRead) =>
        string.Equals(group.Expression ?? string.Empty, primaryExpr, StringComparison.Ordinal)
        && (string.IsNullOrWhiteSpace(primaryRead)
            ? string.IsNullOrWhiteSpace(group.Reading)
            : string.IsNullOrWhiteSpace(group.Reading) || string.Equals(group.Reading, primaryRead, StringComparison.Ordinal));

    private static string? ResolveHeading(DictionaryTermMatch entry, IReadOnlyDictionary<string, DictionaryTagInfo>? meta)
    {
        IReadOnlyList<string> tags = entry.DefinitionTags.Count > 0 || entry.TermTags.Count > 0 ? entry.DefinitionTags : entry.Tags;
        string? fallback = null;
        foreach (string token in EnumerateTagTokens(tags))
        {
            if (IsHiddenTag(token, meta, out DictionaryTagInfo? info)) continue;
            string? resolved = TryResolvePos(token, info);
            if (resolved is null) continue;
            if (resolved is not ("auxiliary" or "expression" or "phrase")) return resolved;
            fallback ??= resolved;
        }

        return fallback;
    }

    private static IReadOnlyList<string> ResolveWarnings(DictionaryTermMatch entry, IReadOnlyDictionary<string, DictionaryTagInfo>? meta)
    {
        List<string>? warnings = null;
        HashSet<string>? seen = null;
        if (entry.DefinitionTags.Count > 0 || entry.TermTags.Count > 0)
        {
            CollectWarnings(entry.DefinitionTags, meta, ref warnings, ref seen);
            CollectWarnings(entry.TermTags, meta, ref warnings, ref seen);
        }
        else CollectWarnings(entry.Tags, meta, ref warnings, ref seen);

        return warnings ?? (IReadOnlyList<string>)Array.Empty<string>();
    }

    private static void CollectWarnings(
        IReadOnlyList<string> tags,
        IReadOnlyDictionary<string, DictionaryTagInfo>? meta,
        ref List<string>? warnings,
        ref HashSet<string>? seen)
    {
        foreach (string token in EnumerateTagTokens(tags))
        {
            if (IsHiddenTag(token, meta, out DictionaryTagInfo? info)) continue;
            if (TryResolveWarning(token, info) is not string warning) continue;
            seen ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!seen.Add(warning)) continue;
            warnings ??= new List<string>(2);
            warnings.Add(warning);
        }
    }

    private static IEnumerable<string> EnumerateTagTokens(IReadOnlyList<string> tags)
    {
        foreach (string raw in tags)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (!raw.Contains(' ') && !raw.Contains('\t')) { yield return raw.Trim(); continue; }
            foreach (string part in raw.Split(TagSeparators, StringSplitOptions.RemoveEmptyEntries)) yield return part;
        }
    }

    private static bool IsHiddenTag(string token, IReadOnlyDictionary<string, DictionaryTagInfo>? meta, out DictionaryTagInfo? info)
    {
        info = null;
        if (IsHiddenCode(token) || IsFrequencyOrNumericCode(token)) return true;
        return meta is not null && meta.TryGetValue(token, out info) && !string.IsNullOrWhiteSpace(info.Category)
            && info.Category.ToLowerInvariant() is "frequent" or "frequency" or "popular" or "search"
                or "orthography" or "kanji" or "kana" or "editorial" or "meta" or "pronunciation";
    }

    private static bool IsHiddenCode(string token) => token.ToLowerInvariant() switch
    {
        "vt" or "vi" or "v-unspec" or "transitive" or "intransitive" or
        "uk" or "ok" or "ik" or "sk" or "rk" or "ek" or "oik" or "io" or "ateji" or "gikun" or
        "non-lemma" or "form-of" or "alt-of" or "canonical" or "head" or "p" or
        "news1" or "news2" or "ichi1" or "ichi2" or "spec1" or "spec2" or "gai1" or "gai2" => true,
        _ => false
    };

    private static bool IsFrequencyOrNumericCode(string token)
    {
        if (token.Length == 0 || token.StartsWith("freq", StringComparison.OrdinalIgnoreCase)) return true;
        if (token.Length is >= 3 and <= 4 && token[0] is 'n' or 'N' && token[1] is 'f' or 'F' && token.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0)
            return true;
        ReadOnlySpan<char> span = token.AsSpan();
        if (span[0] == '#' && span.Length > 1) span = span[1..];
        return (span.Length > 0 && span.IndexOfAnyExceptInRange('0', '9') < 0) || span[0] is '★' or '☆' or '⭐';
    }

    private static string? TryResolvePos(string token, DictionaryTagInfo? info)
    {
        if (info is not null && IsPosCategory(info.Category) && (NormalizePosDescription(info.Description) ?? NormalizePosDescription(info.Name)) is string pos)
            return pos;

        string lower = token.ToLowerInvariant();
        if (MapPosCode(lower) is string mapped) return mapped;
        if (lower.StartsWith("v5", StringComparison.Ordinal) || lower.StartsWith("v2", StringComparison.Ordinal) || lower.StartsWith("v4", StringComparison.Ordinal))
            return "verb";
        return info is not null && string.IsNullOrWhiteSpace(info.Category) ? NormalizePosDescription(info.Description) : null;
    }

    private static string? MapPosCode(string lower) => lower switch
    {
        "n" or "noun" or "n-adv" or "n-t" or "substantive" => "noun",
        "n-pr" or "propn" or "proper-noun" or "proper noun" => "proper noun",
        "n-suf" => "noun suffix",
        "n-pref" or "pref" or "prefix" => "prefix",
        "suf" or "suffix" => "suffix",
        "v" or "verb" or "v1" or "v1-s" or "vk" or "vs" or "vs-s" or "vs-i" or "vs-c" or "vz" or "vr" or "vn" or "ichidan" or "godan" => "verb",
        "aux" or "aux-v" or "aux-adj" or "auxiliary" => "auxiliary",
        "adj" or "adjective" or "adj-i" or "adj-ix" or "adj-na" or "adj-no" or "adj-pn" or "adj-t" or "adj-f" or "adj-ku" or "adj-shiku" or "adj-kari" or "adj-nari" => "adjective",
        "adv" or "adv-to" or "adverb" => "adverb",
        "pn" or "pron" or "pronoun" => "pronoun",
        "prep" or "preposition" or "postp" or "postposition" => "preposition",
        "conj" or "conjunction" => "conjunction",
        "int" or "intj" or "interj" or "interjection" => "interjection",
        "exp" or "expr" or "expression" => "expression",
        "phr" or "phrase" or "proverb" => "phrase",
        "ctr" or "counter" => "counter",
        "prt" or "part" or "particle" => "particle",
        "det" or "determiner" or "art" or "article" => "determiner",
        "num" or "numeral" or "numeric" => "numeral",
        _ => null
    };

    private static bool IsPosCategory(string? category) =>
        category?.ToLowerInvariant() is "partofspeech" or "pos";

    private static string? NormalizePosDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return null;
        string lower = description.Trim().ToLowerInvariant();
        if (lower.Contains("noun") && lower.Contains("suffix")) return "noun suffix";
        if (lower.Contains("noun") && lower.Contains("prefix")) return "prefix";
        foreach ((string needle, string label) in PosDescriptionRules)
            if (lower.Contains(needle, StringComparison.Ordinal)) return label;
        return null;
    }

    private static string? TryResolveWarning(string token, DictionaryTagInfo? info)
    {
        if (MapWarningCode(token.ToLowerInvariant()) is string mapped) return mapped;
        if (info is null || IsPosCategory(info.Category)) return null;

        string cat = info.Category?.ToLowerInvariant() ?? string.Empty;
        if (cat is "dialect" or "regional") return CleanTagDescription(info.Description) is { Length: > 0 } d ? d : cat;
        if (cat == "field") return CleanTagDescription(info.Description) is { Length: > 0 } f ? f : null;
        if (string.IsNullOrWhiteSpace(info.Description)) return null;

        string lower = info.Description.ToLowerInvariant();
        foreach (string kw in WarningKeywords) if (lower.Contains(kw, StringComparison.Ordinal)) return kw;
        return null;
    }

    private static string? MapWarningCode(string lower) => lower switch
    {
        "arch" or "archaic" => "archaic",
        "obs" or "obsolete" => "obsolete",
        "dated" or "hist" or "historical" => "dated",
        "rare" => "rare",
        "off" or "offensive" => "offensive",
        "vulg" or "vulgar" or "x" or "rude" => "vulgar",
        "derog" or "derogatory" or "pej" or "pejorative" => "derogatory",
        "sl" or "slang" or "m-sl" or "net-sl" => "slang",
        "col" or "colloquial" or "colloq" => "colloquial",
        "fam" or "informal" or "familiar" => "informal",
        "form" or "formal" => "formal",
        "hon" or "honorific" => "honorific",
        "hum" or "humble" => "humble",
        "pol" or "polite" => "polite",
        "fig" or "figurative" => "figurative",
        "id" or "idiom" or "idiomatic" => "idiomatic",
        "lit" or "literary" => "literary",
        "poet" or "poetic" => "poetic",
        "reg" or "regional" => "regional",
        "dial" or "dialect" => "dialect",
        _ => null
    };

    private static string CleanTagDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) return string.Empty;
        string text = description.Trim();
        int cut = text.IndexOfAny(DescriptionCutChars);
        if (cut > 0) text = text[..cut].TrimEnd();
        text = text.TrimEnd('.', ',');
        return text.Length <= MaxFieldDescriptionLength ? text : string.Empty;
    }

    private static string CleanGloss(string rawGloss)
    {
        if (string.IsNullOrWhiteSpace(rawGloss)) return string.Empty;
        string trimmed = rawGloss.Trim();
        int d = 0;
        while (d < trimmed.Length && d < 3 && trimmed[d] is >= '0' and <= '9') d++;
        if (d > 0 && d + 1 < trimmed.Length && trimmed[d] is '.' or ')' && char.IsWhiteSpace(trimmed[d + 1]))
            return trimmed[(d + 1)..].TrimStart();
        return trimmed;
    }

    private static string NormalizeGlossKey(string gloss)
    {
        var sb = new StringBuilder(gloss.Length);
        bool inSpace = false;
        foreach (char c in gloss)
        {
            if (char.IsWhiteSpace(c)) { if (sb.Length > 0) inSpace = true; continue; }
            if (inSpace) { sb.Append(' '); inSpace = false; }
            sb.Append(char.ToLowerInvariant(c));
        }

        while (sb.Length > 0 && sb[^1] is '.' or ';' or ' ') sb.Length--;
        return sb.ToString();
    }

    private sealed class GroupBuilder(string? expression, string? reading, string? heading)
    {
        private readonly List<(string Gloss, List<string> Warnings)> _senses = new();
        private readonly Dictionary<string, int> _byKey = new(StringComparer.Ordinal);

        public void AddSense(string gloss, IReadOnlyList<string> warnings)
        {
            string key = NormalizeGlossKey(gloss);
            if (key.Length == 0) return;
            if (_byKey.TryGetValue(key, out int existingIdx))
            {
                List<string> target = _senses[existingIdx].Warnings;
                foreach (string w in warnings)
                    if (!target.Exists(e => string.Equals(e, w, StringComparison.OrdinalIgnoreCase))) target.Add(w);
                return;
            }

            _byKey[key] = _senses.Count;
            _senses.Add((gloss, warnings.Count > 0 ? new List<string>(warnings) : new List<string>(0)));
        }

        public FormattedSenseGroup Build() => new(
            expression,
            reading,
            heading,
            _senses.Select(s => new FormattedSense(s.Gloss, s.Warnings.Count == 0 ? Array.Empty<string>() : s.Warnings)).ToArray());
    }
}
