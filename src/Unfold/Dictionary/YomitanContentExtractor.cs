using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Unfold.Dictionary;

internal readonly record struct YomitanFormRedirect(string TargetLemma, string Reason);

internal static class YomitanContentExtractor
{
    public const int MaxGlossesPerEntry = 64;

    private const int MaxRedirectsPerEntry = 4;
    private const int MaxReasonsPerRedirect = 2;
    private const int MaxDepth = 32;
    private const int MaxInlineTagLength = 48;
    private const string RedirectedFromPrefix = "redirected from";
    private const string WrapperLineSuffix = "as follows:";
    private const string ReasonSeparator = " · ";

    private static readonly Regex WhitespacePattern = new(@"\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> SkippedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "img", "rt", "rp", "details", "summary",
        "table", "thead", "tbody", "tfoot", "tr", "td", "th",
        "audio", "svg", "hr"
    };

    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase) { "li", "div", "p", "br" };
    private static readonly HashSet<string> ListTags = new(StringComparer.OrdinalIgnoreCase) { "ol", "ul" };
    private static readonly HashSet<string> DirectGlossTags = new(StringComparer.OrdinalIgnoreCase) { "li", "div", "span" };
    private static readonly HashSet<string> DefinitionListRoles = new(StringComparer.OrdinalIgnoreCase) { "glosses", "glossary", "definitions", "senses" };
    private static readonly HashSet<string> TagContentRoles = new(StringComparer.OrdinalIgnoreCase) { "tags", "tag", "sense-tags" };

    // Language-agnostic structural roles that carry metadata, examples, or chrome rather than definitions.
    private static readonly HashSet<string> SkippedContentRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "etymology", "word-history", "history",
        "examples", "example", "quotations", "quotation", "quote", "quotes", "citations", "citation",
        "forms", "forms-table", "inflection", "inflections", "conjugation", "declension",
        "grammar", "grammar-content", "grammar-info", "alternative-forms", "derived-terms",
        "related-terms", "related-words", "synonyms", "antonyms", "hypernyms", "hyponyms",
        "coordinate-terms", "descendants", "translations",
        "preamble", "backlink", "attribution", "references", "reference", "notes", "note",
        "usage-notes", "extra-info", "tags", "tag", "sense-tags", "summary-entry",
        "pronunciation", "pronunciations", "ipa", "audio", "links", "external-links"
    };

    public static void ExtractGlossary(
        JsonElement glossaryArray,
        List<string> glosses,
        List<YomitanFormRedirect> redirects,
        List<string>? extractedTags = null)
    {
        if (glossaryArray.ValueKind != JsonValueKind.Array) return;

        var rawGlosses = new List<string>();
        List<(string Lemma, List<string> Reasons)>? redirectBuckets = null;

        foreach (JsonElement item in glossaryArray.EnumerateArray())
        {
            switch (item.ValueKind)
            {
                case JsonValueKind.String:
                    AddRawLines(item.GetString(), rawGlosses);
                    break;
                case JsonValueKind.Array:
                    CollectRedirect(item, ref redirectBuckets);
                    break;
                case JsonValueKind.Object:
                    ExtractGlossaryObject(item, rawGlosses, extractedTags);
                    break;
            }
        }

        FinalizeGlosses(rawGlosses, glosses);
        if (redirectBuckets is not null) FinalizeRedirects(redirectBuckets, redirects);
    }

    private static void ExtractGlossaryObject(JsonElement item, List<string> rawGlosses, List<string>? extractedTags)
    {
        switch (ReadText(item, "type"))
        {
            case "text":
                AddRawLines(ReadText(item, "text"), rawGlosses);
                break;
            case "structured-content":
                if (!item.TryGetProperty("content", out JsonElement content)) break;
                if (HasDefinitionStructure(content, 0))
                {
                    ExtractDefinitionNodes(content, rawGlosses, extractedTags, inList: false, depth: 0);
                }
                else
                {
                    var collector = new GlossLineCollector();
                    List<string>? unused = null;
                    WalkTextContent(content, collector, extractedTags, collectSubLists: false, ref unused, 0);
                    collector.FlushTo(rawGlosses);
                }
                break;
        }
    }

    private static bool HasDefinitionStructure(JsonElement node, int depth)
    {
        if (depth > MaxDepth) return false;
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement child in node.EnumerateArray())
                if (HasDefinitionStructure(child, depth + 1)) return true;
            return false;
        }

        if (node.ValueKind != JsonValueKind.Object || IsSkippedNode(node)) return false;

        return IsDefinitionListNode(node)
            || IsDirectGlossNode(node)
            || (node.TryGetProperty("content", out JsonElement content) && HasDefinitionStructure(content, depth + 1));
    }

    private static void ExtractDefinitionNodes(
        JsonElement node, List<string> rawGlosses, List<string>? extractedTags, bool inList, int depth)
    {
        if (depth > MaxDepth) return;
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement child in node.EnumerateArray())
                ExtractDefinitionNodes(child, rawGlosses, extractedTags, inList, depth + 1);
            return;
        }

        if (node.ValueKind != JsonValueKind.Object) return;
        if (IsTagRoleNode(node)) { CaptureInlineTags(node, extractedTags, depth + 1); return; }
        if (IsSkippedNode(node) || !node.TryGetProperty("content", out JsonElement content)) return;

        if (!inList && IsDefinitionListNode(node))
            ExtractDefinitionNodes(content, rawGlosses, extractedTags, inList: true, depth + 1);
        else if (IsDirectGlossNode(node) || (inList && Eq(ReadText(node, "tag"), "li")))
            ExtractListItem(content, rawGlosses, extractedTags, depth + 1);
        else
            ExtractDefinitionNodes(content, rawGlosses, extractedTags, inList, depth + 1);
    }

    private static void ExtractListItem(
        JsonElement content, List<string> rawGlosses, List<string>? extractedTags, int depth)
    {
        var collector = new GlossLineCollector();
        List<string>? childGlosses = null;
        WalkTextContent(content, collector, extractedTags, collectSubLists: true, ref childGlosses, depth);

        bool hasChildren = childGlosses is { Count: > 0 };
        var directLines = new List<string>();
        collector.FlushTo(directLines);

        for (int i = 0; i < directLines.Count; i++)
        {
            string line = CleanGlossLine(directLines[i]);
            if (line.Length == 0 || (hasChildren && EndsWith(line, WrapperLineSuffix))) continue;
            rawGlosses.Add(line);
        }

        if (hasChildren) rawGlosses.AddRange(childGlosses!);
    }

    private static void WalkTextContent(
        JsonElement node,
        GlossLineCollector collector,
        List<string>? extractedTags,
        bool collectSubLists,
        ref List<string>? childGlosses,
        int depth)
    {
        if (depth > MaxDepth) return;
        if (node.ValueKind == JsonValueKind.String) { collector.AppendText(node.GetString()); return; }
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement child in node.EnumerateArray())
                WalkTextContent(child, collector, extractedTags, collectSubLists, ref childGlosses, depth + 1);
            return;
        }

        if (node.ValueKind != JsonValueKind.Object) return;
        if (IsTagRoleNode(node)) { CaptureInlineTags(node, extractedTags, depth + 1); return; }
        if (IsSkippedNode(node)) return;

        string? tag = ReadText(node, "tag");
        if (collectSubLists && tag is not null && ListTags.Contains(tag))
        {
            if (IsSubGlossList(node) && node.TryGetProperty("content", out JsonElement subList))
                ExtractDefinitionNodes(subList, childGlosses ??= new List<string>(), extractedTags, true, depth + 1);
            return;
        }

        if (Eq(tag, "a"))
        {
            if (IsExternalLink(node)) return;
            if (node.TryGetProperty("content", out JsonElement linkInner))
                WalkTextContent(linkInner, collector, extractedTags, collectSubLists, ref childGlosses, depth + 1);
            return;
        }

        bool isBlock = tag is not null && BlockTags.Contains(tag);
        if (isBlock) collector.BreakLine();
        if (node.TryGetProperty("content", out JsonElement inner))
            WalkTextContent(inner, collector, extractedTags, collectSubLists, ref childGlosses, depth + 1);
        if (isBlock) collector.BreakLine();
    }

    private static void CaptureInlineTags(JsonElement node, List<string>? extractedTags, int depth)
    {
        if (extractedTags is null || depth > MaxDepth) return;
        if (node.ValueKind == JsonValueKind.String)
        {
            string cleaned = CleanGlossLine(node.GetString() ?? string.Empty);
            if (cleaned.Length > 0 && cleaned.Length <= MaxInlineTagLength && !ContainsIgnoreCase(extractedTags, cleaned))
                extractedTags.Add(cleaned);
            return;
        }

        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement child in node.EnumerateArray()) CaptureInlineTags(child, extractedTags, depth + 1);
            return;
        }

        if (node.ValueKind == JsonValueKind.Object && node.TryGetProperty("content", out JsonElement content))
            CaptureInlineTags(content, extractedTags, depth + 1);
    }

    private static void FinalizeGlosses(List<string> rawGlosses, List<string> glosses)
    {
        if (rawGlosses.Count == 0 || glosses.Count >= MaxGlossesPerEntry) return;

        var seen = new HashSet<string>(glosses, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < rawGlosses.Count && glosses.Count < MaxGlossesPerEntry; i++)
        {
            string cleaned = CleanGlossLine(rawGlosses[i]);
            if (cleaned.Length > 0 && seen.Add(cleaned)) glosses.Add(cleaned);
        }
    }

    private static void CollectRedirect(JsonElement item, ref List<(string Lemma, List<string> Reasons)>? buckets)
    {
        int len = item.GetArrayLength();
        if (len < 1 || item[0].ValueKind != JsonValueKind.String) return;

        string lemma = item[0].GetString()!.Trim();
        if (lemma.Length == 0) return;

        buckets ??= new List<(string, List<string>)>();
        int idx = buckets.FindIndex(b => Eq(b.Lemma, lemma));
        if (idx < 0)
        {
            if (buckets.Count >= MaxRedirectsPerEntry) return;
            idx = buckets.Count;
            buckets.Add((lemma, new List<string>()));
        }

        if (len < 2) return;

        List<string> reasons = buckets[idx].Reasons;
        JsonElement reasonEl = item[1];
        if (reasonEl.ValueKind == JsonValueKind.String)
            AddRedirectReason(reasonEl.GetString(), reasons);
        else if (reasonEl.ValueKind == JsonValueKind.Array)
            foreach (JsonElement entry in reasonEl.EnumerateArray())
                if (entry.ValueKind == JsonValueKind.String) AddRedirectReason(entry.GetString(), reasons);
    }

    private static void AddRedirectReason(string? raw, List<string> reasons)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        string cleaned = WhitespacePattern.Replace(raw, " ").Trim();
        if (cleaned.Length == 0 || StartsWith(cleaned, RedirectedFromPrefix) || ContainsIgnoreCase(reasons, cleaned)) return;
        reasons.Add(cleaned);
    }

    private static void FinalizeRedirects(List<(string Lemma, List<string> Reasons)> buckets, List<YomitanFormRedirect> redirects)
    {
        foreach ((string lemma, List<string> reasons) in buckets)
        {
            if (redirects.Count >= MaxRedirectsPerEntry) return;
            string reason = reasons.Count switch
            {
                0 => string.Empty,
                1 => reasons[0],
                _ => FormatRedirectReasons(reasons)
            };
            redirects.Add(new YomitanFormRedirect(lemma, reason));
        }
    }

    private static string FormatRedirectReasons(List<string> reasons)
    {
        reasons.Sort(static (l, r) => l.Length.CompareTo(r.Length));
        return string.Join(ReasonSeparator, reasons.GetRange(0, Math.Min(reasons.Count, MaxReasonsPerRedirect)));
    }

    private static void AddRawLines(string? text, List<string> rawGlosses)
    {
        if (string.IsNullOrEmpty(text)) return;
        foreach (string line in text.Split('\n'))
            if (!string.IsNullOrWhiteSpace(line)) rawGlosses.Add(line);
    }

    private static string CleanGlossLine(string line)
    {
        string normalized = WhitespacePattern.Replace(line, " ").Trim();
        return normalized.Length > 0 && ContainsLetterOrDigit(normalized) ? normalized : string.Empty;
    }

    private static bool ContainsIgnoreCase(List<string> items, string candidate)
    {
        for (int i = 0; i < items.Count; i++)
            if (Eq(items[i], candidate)) return true;
        return false;
    }

    private static bool ContainsLetterOrDigit(ReadOnlySpan<char> text)
    {
        foreach (Rune rune in text.EnumerateRunes())
            if (Rune.IsLetterOrDigit(rune)) return true;
        return false;
    }

    private static bool IsDefinitionListNode(JsonElement node) =>
        ReadText(node, "tag") is string tag && ListTags.Contains(tag)
        && ReadDataText(node, "content") is string role && DefinitionListRoles.Contains(role);

    private static bool IsSubGlossList(JsonElement node)
    {
        string? role = ReadDataText(node, "content");
        return string.IsNullOrWhiteSpace(role) || DefinitionListRoles.Contains(role);
    }

    private static bool IsDirectGlossNode(JsonElement node) =>
        ReadText(node, "tag") is string tag && DirectGlossTags.Contains(tag)
        && Eq(ReadDataText(node, "content"), "gloss");

    private static bool IsTagRoleNode(JsonElement node) =>
        ReadDataText(node, "content") is string role && TagContentRoles.Contains(role);

    private static bool IsExternalLink(JsonElement node)
    {
        string? href = ReadText(node, "href");
        if (string.IsNullOrWhiteSpace(href)) return false;

        string trimmed = href.TrimStart();
        return StartsWith(trimmed, "http://") || StartsWith(trimmed, "https://")
            || trimmed.StartsWith("//", StringComparison.Ordinal) || StartsWith(trimmed, "mailto:");
    }

    private static bool IsSkippedNode(JsonElement node)
    {
        if (ReadText(node, "tag") is string tag && SkippedTags.Contains(tag)) return true;
        if (!node.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object) return false;

        if (ReadText(data, "content") is string contentRole && IsSkippedRole(contentRole)) return true;
        if (ReadText(data, "role") is string ariaRole && IsSkippedRole(ariaRole)) return true;
        if (ReadText(data, "class") is string classList)
        {
            foreach (string token in classList.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                if (IsSkippedRole(token)) return true;
        }

        return false;
    }

    private static bool IsSkippedRole(string role) =>
        SkippedContentRoles.Contains(role)
        || StartsWith(role, "etymology-") || EndsWith(role, "-etymology")
        || StartsWith(role, "example-") || StartsWith(role, "quotation-")
        || StartsWith(role, "citation-") || StartsWith(role, "details-entry-");

    private static bool Eq(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    private static bool StartsWith(string value, string prefix) => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    private static bool EndsWith(string value, string suffix) => value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);

    private static string? ReadDataText(JsonElement node, string propertyName) =>
        node.TryGetProperty("data", out JsonElement data) ? ReadText(data, propertyName) : null;

    private static string? ReadText(JsonElement obj, string propertyName) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(propertyName, out JsonElement value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private sealed class GlossLineCollector
    {
        private readonly StringBuilder _line = new();
        private readonly List<string> _lines = new();

        public void BreakLine()
        {
            if (_line.Length == 0) return;
            _lines.Add(_line.ToString());
            _line.Clear();
        }

        public void AppendText(string? text)
        {
            if (string.IsNullOrEmpty(text)) return;
            ReadOnlySpan<char> rem = text.AsSpan();
            while (!rem.IsEmpty)
            {
                int nl = rem.IndexOf('\n');
                ReadOnlySpan<char> seg = nl >= 0 ? rem[..nl] : rem;
                if (!seg.IsEmpty) _line.Append(seg);
                if (nl < 0) break;
                BreakLine();
                rem = rem[(nl + 1)..];
            }
        }

        public void FlushTo(List<string> dest) { BreakLine(); dest.AddRange(_lines); }
    }
}
