using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Unfold.Models;
using Unfold.Providers;
using Unfold.Storage;

namespace Unfold.Services;

internal static class LookupContextKeyHelper
{
    private const int ContextWindowRadius = 4;
    private const int FallbackTokenCount = 10;
    private const int CharWindowRadius = 24;

    public static string? BuildContextKey(string? term, string? sourceAppTitle, string? surroundingParagraph)
    {
        string normalizedTitle = NormalizeTitle(sourceAppTitle);
        string localSnippet = BuildLocalAnchorSnippet(term, surroundingParagraph);
        if (normalizedTitle.Length == 0 && localSnippet.Length == 0)
        {
            return null;
        }

        byte[] bytes = Encoding.UTF8.GetBytes($"{normalizedTitle}\n{localSnippet}");
        byte[] hash = SHA256.HashData(bytes);
        return "ctx:" + Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }

    public static string BuildInFlightKey(CaptureContext ctx, AppSettings cfg, bool isWebSearch = false)
    {
        string scope = !string.IsNullOrWhiteSpace(ctx.TopicHint)
            ? ctx.TopicHint
            : BuildContextKey(ctx.Term, ctx.SourceAppTitle, ctx.SurroundingParagraph) ?? ctx.SourceAppTitle ?? string.Empty;

        string key = DefinitionCacheStore.BuildKey(
            ctx.Term,
            scope,
            cfg.ShowQuickExample,
            cfg.ShowOfficialDocsLink,
            cfg.ShowAskDeeperButton,
            cfg.OutputLanguage);

        return isWebSearch ? "web|" + key : key;
    }

    public static void CacheResult(
        DefinitionCacheStore cache,
        UnfoldDefinition def,
        string? hint,
        string? contextKey,
        AppSettings cfg,
        string? lookupTerm = null,
        IReadOnlyList<string>? extraContextKeys = null)
    {
        // Caching is best-effort; transient disk locks must not fail a completed lookup.
        void Put(UnfoldDefinition d, string? ctxKey) =>
            TryCacheIo(() => cache.Put(
                d,
                cfg.ShowQuickExample,
                cfg.ShowOfficialDocsLink,
                cfg.ShowAskDeeperButton,
                cfg.OutputLanguage,
                ctxKey,
                lookupTerm,
                extraContextKeys));

        Put(def, contextKey);
        if (string.IsNullOrWhiteSpace(hint)) return;
        string nh = WordsJournalCodec.NormalizeTerm(hint);
        if (nh.Length > 0 && !string.Equals(nh, WordsJournalCodec.NormalizeTerm(def.Topic), StringComparison.Ordinal))
        {
            Put(def with { Topic = hint.Trim() }, contextKey);
        }
    }

    public static bool ShouldAutoUpgradeCached(UnfoldDefinition cached, AppSettings cfg, bool supportsWebSearch)
    {
        ArgumentNullException.ThrowIfNull(cached);
        return cached.NeedsWebSearch && !cached.UsedWebSearch && cfg.AllowWebSearch
            && supportsWebSearch && !IsTrivialNoiseTerm(cached.Term);
    }

    public static string? GetExternalContextKey(CaptureContext ctx) =>
        string.IsNullOrWhiteSpace(ctx.TopicHint)
            ? BuildContextKey(ctx.Term, ctx.SourceAppTitle, ctx.SurroundingParagraph)
            : null;

    public static bool TryGetCachedCore(
        DefinitionCacheStore cache,
        DebugLogStore debug,
        CaptureContext ctx,
        AppSettings cfg,
        out UnfoldDefinition? definition)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!string.IsNullOrWhiteSpace(ctx.TopicHint))
        {
            definition = cache.TryGet(
                ctx.Term, ctx.TopicHint, cfg.ShowQuickExample, cfg.ShowOfficialDocsLink, cfg.ShowAskDeeperButton, cfg.OutputLanguage);
        }
        else
        {
            string? key = BuildContextKey(ctx.Term, ctx.SourceAppTitle, ctx.SurroundingParagraph);
            definition = key is not null && cache.TryGetByContext(
                ctx.Term, key, cfg.ShowQuickExample, cfg.ShowOfficialDocsLink, cfg.ShowAskDeeperButton, cfg.OutputLanguage,
                out UnfoldDefinition? hit) ? hit : null;
        }

        if (definition is null) return false;
        LookupDebugRecorder.RecordCacheHit(debug, ctx, cfg, definition, (long)System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        return true;
    }

    public static List<string>? RemoveSupersededContextKeys(
        DefinitionCacheStore cache,
        AppSettings cfg,
        UnfoldDefinition replacement,
        string? topicHint,
        UnfoldDefinition? superseded)
    {
        if (superseded is null) return null;

        static bool Eq(string a, string b) =>
            string.Equals(WordsJournalCodec.NormalizeTerm(a), WordsJournalCodec.NormalizeTerm(b), StringComparison.Ordinal);

        List<string>? inheritedContextKeys = null;
        void RemoveAndCollect(string term, string topic) =>
            TryCacheIo(() =>
            {
                IReadOnlyList<string>? removedKeys = cache.Remove(
                    term, topic, cfg.ShowQuickExample, cfg.ShowOfficialDocsLink, cfg.ShowAskDeeperButton, cfg.OutputLanguage);
                if (removedKeys is { Count: > 0 })
                {
                    (inheritedContextKeys ??= new List<string>(removedKeys.Count)).AddRange(removedKeys);
                }
            });

        bool diffTerm = !Eq(superseded.Term, replacement.Term);
        if (diffTerm || !Eq(superseded.Topic, replacement.Topic))
            RemoveAndCollect(superseded.Term, superseded.Topic);
        if (diffTerm && !string.IsNullOrWhiteSpace(topicHint))
            RemoveAndCollect(superseded.Term, topicHint);

        return inheritedContextKeys;
    }

    public static void SavePreferredDefinition(
        DefinitionCacheStore cache,
        AppSettings cfg,
        UnfoldDefinition preferred,
        string? topicHint,
        UnfoldDefinition? superseded)
    {
        var toSave = preferred with { FromCache = false, NeedsWebSearch = false };
        List<string>? inheritedContextKeys = RemoveSupersededContextKeys(cache, cfg, toSave, topicHint, superseded);
        CacheResult(cache, toSave, topicHint, null, cfg, extraContextKeys: inheritedContextKeys);
    }

    public static void TryCacheIo(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static bool IsTrivialNoiseTerm(string? term)
    {
        if (string.IsNullOrWhiteSpace(term)) return true;
        string s = term.Trim();
        if (s.Length < 2) return true;
        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsLetter(s[i])) return false;
        }

        return true;
    }

    public static void RecordWebSearch(
        DebugLogStore debug,
        CaptureContext ctx,
        AppSettings cfg,
        ProviderExecutionResult? exec,
        string providerName,
        string modelName,
        string? errorMessage,
        long queueWaitMs,
        long providerMs,
        long totalMs,
        bool providerStarted = true)
    {
        bool ok = exec is not null;
        TokenUsage usage = exec?.Usage ?? (providerStarted ? TokenUsage.Unknown : TokenUsage.ZeroExact);

        if (!debug.IsEnabled)
        {
            debug.RecordUsageOnly("WebSearch", usage, fromCache: false, succeeded: ok);
            return;
        }

        debug.Record(new DebugRequestRecord(
            Guid.NewGuid(), DateTimeOffset.UtcNow, "WebSearch", ctx.Term, ctx.SourceAppTitle, ctx.CaptureSource,
            exec?.Definition.ProviderUsed ?? providerName, exec?.ModelUsed ?? modelName,
            exec?.EffortUsed ?? cfg.EffortLevel, exec?.SpeedTierUsed ?? cfg.SpeedTier.ToString(),
            false, ok, errorMessage, 0, queueWaitMs, exec?.ProviderMs ?? providerMs, totalMs,
            usage.InputTokens, usage.CacheReadTokens, usage.CacheWriteTokens, usage.OutputTokens,
            usage.CostUsd, usage.IsExact,
            exec?.SystemPrompt ?? "", exec?.UserPrompt ?? "", exec?.RawResponse ?? ""));
    }

    private static string NormalizeTitle(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;

        int start = 0;
        while (start < value.Length && (char.IsWhiteSpace(value[start]) || value[start] is '*' or '•' or '●'))
        {
            start++;
        }

        if (start >= value.Length) return string.Empty;

        var sb = new StringBuilder(value.Length - start);
        bool pendingSpace = false;
        for (int i = start; i < value.Length; i++)
        {
            char ch = value[i];
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }

            sb.Append(ch);
        }

        return sb.ToString().ToLowerInvariant();
    }

    // Anchor on a tight local token window around the hovered term so OCR crop edge drift does not change the hash.
    private static string BuildLocalAnchorSnippet(string? term, string? surroundingParagraph)
    {
        List<string> paraTokens = ExtractTokens(surroundingParagraph);
        if (paraTokens.Count == 0) return string.Empty;

        List<string> termTokens = ExtractTokens(term);
        int matchIndex = -1;
        int matchLength = 0;

        if (termTokens.Count > 0)
        {
            matchIndex = FindSequenceIndex(paraTokens, termTokens);
            if (matchIndex >= 0)
            {
                matchLength = termTokens.Count;
            }
            else if (termTokens.Count > 1)
            {
                matchIndex = paraTokens.IndexOf(termTokens[0]);
                if (matchIndex >= 0) matchLength = 1;
            }
        }

        if (matchIndex >= 0)
        {
            int start = Math.Max(0, matchIndex - ContextWindowRadius);
            int end = Math.Min(paraTokens.Count, matchIndex + matchLength + ContextWindowRadius);
            return JoinTokenRange(paraTokens, start, end);
        }

        if (termTokens.Count > 0)
        {
            string compactTerm = string.Concat(termTokens);
            string compactPara = string.Concat(paraTokens);
            int charIndex = compactPara.IndexOf(compactTerm, StringComparison.OrdinalIgnoreCase);
            if (charIndex >= 0)
            {
                int start = Math.Max(0, charIndex - CharWindowRadius);
                int end = Math.Min(compactPara.Length, charIndex + compactTerm.Length + CharWindowRadius);
                return compactPara.Substring(start, end - start);
            }
        }

        return JoinTokenRange(paraTokens, 0, Math.Min(paraTokens.Count, FallbackTokenCount));
    }

    private static List<string> ExtractTokens(string? text)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return tokens;

        int start = -1;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (char.IsLetter(ch) || char.IsNumber(ch))
            {
                if (start < 0) start = i;
            }
            else if (start >= 0)
            {
                tokens.Add(text.Substring(start, i - start).ToLowerInvariant());
                start = -1;
            }
        }

        if (start >= 0)
        {
            tokens.Add(text.Substring(start).ToLowerInvariant());
        }

        return tokens;
    }

    private static int FindSequenceIndex(List<string> haystack, List<string> needle)
    {
        int limit = haystack.Count - needle.Count;
        for (int i = 0; i <= limit; i++)
        {
            bool matched = true;
            for (int j = 0; j < needle.Count; j++)
            {
                if (!string.Equals(haystack[i + j], needle[j], StringComparison.Ordinal))
                {
                    matched = false;
                    break;
                }
            }

            if (matched) return i;
        }

        return -1;
    }

    private static string JoinTokenRange(List<string> tokens, int start, int end)
    {
        if (start >= end) return string.Empty;
        var sb = new StringBuilder();
        for (int i = start; i < end; i++)
        {
            if (i > start) sb.Append(' ');
            sb.Append(tokens[i]);
        }

        return sb.ToString();
    }
}
