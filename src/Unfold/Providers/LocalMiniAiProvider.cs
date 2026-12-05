using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;

namespace Unfold.Providers;

public sealed class LocalMiniAiProvider : IUnfoldProvider
{
    public AiProviderKind Kind => AiProviderKind.LocalMiniAi;
    public string DisplayName => "Built in mini AI";

    public ProviderAvailability CheckAvailability()
    {
        return new ProviderAvailability(Kind, DisplayName, false, "Coming in a future update");
    }

    public Task WarmUpAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public Task<ProviderExecutionResult> ExplainAsync(
        CaptureContext context,
        AppSettings settings,
        IReadOnlyCollection<string> knownTerms,
        Action<string>? onPartialSummary,
        CancellationToken cancellationToken)
    {
        throw new NotSupportedException(
            "Built in mini AI is planned for a future update. Select Claude or Codex in Settings.");
    }

    public void Dispose()
    {
    }
}
