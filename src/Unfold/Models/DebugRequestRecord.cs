using System;

namespace Unfold.Models;

public sealed record TokenUsage(
    int InputTokens,
    int CacheReadTokens,
    int CacheWriteTokens,
    int OutputTokens,
    double? CostUsd,
    bool IsExact)
{
    public static TokenUsage ZeroExact { get; } = new(0, 0, 0, 0, null, true);

    public int TotalTokens => InputTokens + OutputTokens;
}

public sealed record SessionUsageTotals(
    int AiRequests,
    int CacheHits,
    int Errors,
    int Translations,
    long InputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long OutputTokens,
    double KnownCostUsd,
    int CostReportedRequests,
    bool HasEstimatedEntries)
{
    public long TotalTokens => InputTokens + OutputTokens;
}

public sealed record DebugRequestRecord(
    Guid Id,
    DateTimeOffset TimestampUtc,
    string Kind,
    string Term,
    string SourceApp,
    string CaptureSource,
    string Provider,
    string Model,
    string Effort,
    string SpeedTier,
    bool FromCache,
    bool Succeeded,
    string? ErrorMessage,
    long CaptureMs,
    long QueueWaitMs,
    long ProviderMs,
    long TotalMs,
    int InputTokens,
    int CacheReadTokens,
    int CacheWriteTokens,
    int OutputTokens,
    double? CostUsd,
    bool HasExactUsage,
    string SystemPrompt,
    string UserPrompt,
    string RawResponse)
{
    public int TotalTokens => InputTokens + OutputTokens;
}
