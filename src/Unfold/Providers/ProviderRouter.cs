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
    private int _disposed;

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
        ThrowIfDisposed();

        var results = new List<ProviderAvailability>(_providers.Count);
        foreach (IUnfoldProvider provider in _providers)
        {
            results.Add(provider.CheckAvailability());
        }

        return results;
    }

    public bool IsEngineWarm(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfDisposed();

        if (!TryResolveActiveProvider(settings, collectErrorDetails: false, out IUnfoldProvider? provider, out _))
        {
            return true;
        }

        return provider switch
        {
            LocalMiniAiProvider local => local.IsWarm,
            ClaudeCliProvider claude => claude.IsWarmFor(settings),
            CodexCliProvider => true,
            _ => true,
        };
    }

    public IUnfoldProvider ResolveActiveProvider(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfDisposed();

        if (!TryResolveActiveProvider(settings, collectErrorDetails: true, out IUnfoldProvider? provider, out string? errorMessage))
        {
            throw new InvalidOperationException(errorMessage);
        }

        return provider!;
    }

    public bool SupportsWebSearch(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfDisposed();

        TryResolveActiveProvider(settings, collectErrorDetails: false, out IUnfoldProvider? provider, out _);
        return provider is not null && provider.SupportsWebSearch;
    }

    public Task WarmUpActiveAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfDisposed();

        IUnfoldProvider provider = ResolveActiveProvider(settings);
        return provider.WarmUpAsync(settings, cancellationToken);
    }

    public Task<ProviderExecutionResult> ExplainAsync(
        CaptureContext context,
        AppSettings settings,
        Action<string>? onPartialSummary,
        CancellationToken cancellationToken,
        bool useWebSearch = false,
        Action<string>? onStatusChanged = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfDisposed();

        IUnfoldProvider provider = ResolveActiveProvider(settings);
        return provider.ExplainAsync(context, settings, onPartialSummary, cancellationToken, useWebSearch, onStatusChanged);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (IUnfoldProvider provider in _providers)
        {
            try
            {
                provider.Dispose();
            }
            catch
            {
                // Isolate provider disposal failures so remaining providers (e.g. local server) still unload.
            }
        }
    }

    private bool TryResolveActiveProvider(
        AppSettings settings,
        bool collectErrorDetails,
        out IUnfoldProvider? provider,
        out string? errorMessage)
    {
        if (settings.Provider == AiProviderKind.Auto)
        {
            List<string>? details = collectErrorDetails ? new List<string>(AutoPriority.Length) : null;
            foreach (AiProviderKind kind in AutoPriority)
            {
                if (!_providersByKind.TryGetValue(kind, out IUnfoldProvider? candidate))
                {
                    continue;
                }

                ProviderAvailability availability = candidate.CheckAvailability();
                if (availability.IsAvailable)
                {
                    provider = candidate;
                    errorMessage = null;
                    return true;
                }

                details?.Add($"{availability.DisplayName}: {availability.StatusDetail}");
            }

            provider = null;
            if (details is not null)
            {
                string summary = details.Count > 0 ? string.Join("; ", details) : "No providers registered.";
                errorMessage = $"No AI provider is available. {summary}";
            }
            else
            {
                errorMessage = null;
            }

            return false;
        }

        if (!_providersByKind.TryGetValue(settings.Provider, out IUnfoldProvider? selected))
        {
            provider = null;
            errorMessage = collectErrorDetails ? $"Provider '{settings.Provider}' is not registered." : null;
            return false;
        }

        ProviderAvailability selectedAvailability = selected.CheckAvailability();
        if (!selectedAvailability.IsAvailable)
        {
            provider = null;
            errorMessage = collectErrorDetails
                ? $"{selectedAvailability.DisplayName} is unavailable: {selectedAvailability.StatusDetail}"
                : null;
            return false;
        }

        provider = selected;
        errorMessage = null;
        return true;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
