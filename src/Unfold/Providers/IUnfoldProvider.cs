using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;

namespace Unfold.Providers;

public sealed record ProviderAvailability(
    AiProviderKind Kind,
    string DisplayName,
    bool IsAvailable,
    string StatusDetail
);

public sealed record ProviderExecutionResult(
    UnfoldDefinition Definition,
    string SystemPrompt,
    string UserPrompt,
    string RawResponse,
    string ModelUsed,
    string EffortUsed,
    string SpeedTierUsed,
    long ProviderMs,
    TokenUsage? Usage = null);

public interface IUnfoldProvider : IDisposable
{
    AiProviderKind Kind { get; }
    string DisplayName { get; }
    ProviderAvailability CheckAvailability();
    Task WarmUpAsync(AppSettings settings, CancellationToken cancellationToken);
    Task<ProviderExecutionResult> ExplainAsync(
        CaptureContext context,
        AppSettings settings,
        IReadOnlyCollection<string> knownTerms,
        Action<string>? onPartialSummary,
        CancellationToken cancellationToken);
}
