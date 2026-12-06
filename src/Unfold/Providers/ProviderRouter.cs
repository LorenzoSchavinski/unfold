using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;
using Unfold.Storage;

namespace Unfold.Providers;

public sealed class ProviderRouter : IDisposable
{
    private static readonly AiProviderKind[] AutoPriority =
    [
        AiProviderKind.ClaudeCli,
        AiProviderKind.CodexCli,
        AiProviderKind.LocalMiniAi,
    ];

    private readonly IReadOnlyList<IUnfoldProvider> _providers;
    private readonly Dictionary<AiProviderKind, IUnfoldProvider> _providersByKind;
    private bool _disposed;

    public ProviderRouter(IReadOnlyList<IUnfoldProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);

        var copy = new List<IUnfoldProvider>(providers.Count);
        var byKind = new Dictionary<AiProviderKind, IUnfoldProvider>(providers.Count);

        foreach (IUnfoldProvider provider in providers)
        {
            ArgumentNullException.ThrowIfNull(provider);
            copy.Add(provider);
            byKind[provider.Kind] = provider;
        }

        _providers = copy;
        _providersByKind = byKind;
        LocalMiniAiProvider = byKind.TryGetValue(AiProviderKind.LocalMiniAi, out IUnfoldProvider? localProvider)
            ? localProvider as LocalMiniAiProvider
            : null;
    }

    public LocalMiniAiProvider? LocalMiniAiProvider { get; }

    public static ProviderRouter CreateDefault(
        SettingsStore settingsStore,
        LocalAiRuntimeManager runtimeManager,
        LocalAiServerClient serverClient)
    {
        ArgumentNullException.ThrowIfNull(settingsStore);
        ArgumentNullException.ThrowIfNull(runtimeManager);
        ArgumentNullException.ThrowIfNull(serverClient);

        return new ProviderRouter(
        [
            new ClaudeCliProvider(),
            new CodexCliProvider(),
            new LocalMiniAiProvider(settingsStore, runtimeManager, serverClient),
        ]);
    }

    public IReadOnlyList<ProviderAvailability> GetAvailabilities()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var results = new List<ProviderAvailability>(_providers.Count);
        foreach (IUnfoldProvider provider in _providers)
        {
            results.Add(provider.CheckAvailability());
        }

        return results;
    }

    public IUnfoldProvider ResolveActiveProvider(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (settings.Provider == AiProviderKind.Auto)
        {
            var details = new List<string>(AutoPriority.Length);
            foreach (AiProviderKind kind in AutoPriority)
            {
                if (!_providersByKind.TryGetValue(kind, out IUnfoldProvider? candidate))
                {
                    continue;
                }

                ProviderAvailability availability = candidate.CheckAvailability();
                if (availability.IsAvailable)
                {
                    return candidate;
                }

                details.Add($"{availability.DisplayName}: {availability.StatusDetail}");
            }

            string summary = details.Count > 0 ? string.Join("; ", details) : "No providers registered.";
            throw new InvalidOperationException($"No AI provider is available. {summary}");
        }

        if (!_providersByKind.TryGetValue(settings.Provider, out IUnfoldProvider? selected))
        {
            throw new InvalidOperationException($"Provider '{settings.Provider}' is not registered.");
        }

        ProviderAvailability selectedAvailability = selected.CheckAvailability();
        if (!selectedAvailability.IsAvailable)
        {
            throw new InvalidOperationException(
                $"{selectedAvailability.DisplayName} is unavailable: {selectedAvailability.StatusDetail}");
        }

        return selected;
    }

    public Task WarmUpActiveAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);

        IUnfoldProvider provider = ResolveActiveProvider(settings);
        return provider.WarmUpAsync(settings, cancellationToken);
    }

    public Task<ProviderExecutionResult> ExplainAsync(
        CaptureContext context,
        AppSettings settings,
        IReadOnlyCollection<string> knownTerms,
        Action<string>? onPartialSummary,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);

        IUnfoldProvider provider = ResolveActiveProvider(settings);
        return provider.ExplainAsync(context, settings, knownTerms, onPartialSummary, cancellationToken);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (IUnfoldProvider provider in _providers)
        {
            provider.Dispose();
        }
    }
}
