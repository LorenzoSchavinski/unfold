using System;

namespace Unfold.Models;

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
    int EstimatedInputTokens,
    int EstimatedOutputTokens,
    string SystemPrompt,
    string UserPrompt,
    string RawResponse
);
