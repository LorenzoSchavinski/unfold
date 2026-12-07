using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;
using Unfold.Storage;

namespace Unfold.Providers;

public sealed class LocalMiniAiProvider : IUnfoldProvider
{
    private readonly SettingsStore _settingsStore;
    private readonly LocalAiRuntimeManager _runtimeManager;
    private readonly LocalAiServerClient _serverClient;
    private int _disposed;

    public LocalMiniAiProvider(
        SettingsStore settingsStore,
        LocalAiRuntimeManager runtimeManager,
        LocalAiServerClient serverClient)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _runtimeManager = runtimeManager ?? throw new ArgumentNullException(nameof(runtimeManager));
        _serverClient = serverClient ?? throw new ArgumentNullException(nameof(serverClient));
    }

    public AiProviderKind Kind => AiProviderKind.LocalMiniAi;
    public string DisplayName => "Local Mini AI";
    public bool SupportsWebSearch => false;
    internal bool IsWarm => _serverClient.IsRunning;

    public ProviderAvailability CheckAvailability()
    {
        AppSettings settings = _settingsStore.Current;
        bool isReady = _runtimeManager.IsRuntimeInstalled(out _) && _runtimeManager.IsModelInstalled(settings);
        LocalAiStatusSnapshot status = _runtimeManager.GetStatus(settings, _serverClient.IsRunning);
        return new ProviderAvailability(Kind, DisplayName, isReady, status.SummaryText);
    }

    public Task WarmUpAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfDisposed();

        if (!_runtimeManager.IsRuntimeInstalled(out _) || !_runtimeManager.IsModelInstalled(settings))
        {
            return Task.CompletedTask;
        }

        return _serverClient.WarmUpAsync(settings, cancellationToken);
    }

    public async Task<ProviderExecutionResult> ExplainAsync(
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

        string systemPrompt = UnfoldPromptBuilder.BuildSystemPrompt();
        string userPrompt = UnfoldPromptBuilder.BuildUserPrompt(context, settings);
        StringBuilder? streamBuffer = onPartialSummary is null ? null : new StringBuilder();
        int lastEmittedLength = 0;

        Action<string>? deltaCallback = onPartialSummary is null
            ? null
            : delta =>
            {
                if (string.IsNullOrEmpty(delta))
                {
                    return;
                }

                streamBuffer!.Append(delta);
                string? partial = UnfoldResponseParser.TryExtractPartialSummary(streamBuffer.ToString());
                if (partial is not null && partial.Length > lastEmittedLength)
                {
                    lastEmittedLength = partial.Length;
                    onPartialSummary(partial);
                }
            };

        var sw = Stopwatch.StartNew();
        (string rawResponse, TokenUsage? usage) = await _serverClient.StreamChatCompletionAsync(
            systemPrompt,
            [new DeepChatTurn(true, userPrompt)],
            settings,
            jsonObjectMode: true,
            temperature: 0.2,
            maxTokens: 320,
            deltaCallback,
            cancellationToken,
            topP: 0.9,
            repeatPenalty: 1.05,
            presencePenalty: 0.0).ConfigureAwait(false);
        sw.Stop();

        UnfoldDefinition definition = UnfoldResponseParser.Parse(rawResponse, context.Term, DisplayName);
        return new ProviderExecutionResult(
            Definition: definition,
            SystemPrompt: systemPrompt,
            UserPrompt: userPrompt,
            RawResponse: rawResponse,
            ModelUsed: ResolveModelName(settings),
            EffortUsed: "local",
            SpeedTierUsed: "local",
            ProviderMs: sw.ElapsedMilliseconds,
            Usage: usage);
    }

    public async Task<(string ReplyText, TokenUsage? Usage, string ModelName)> StreamChatAsync(
        string systemPrompt,
        IReadOnlyList<DeepChatTurn> turns,
        AppSettings settings,
        Action<string>? onDelta,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(systemPrompt);
        ArgumentNullException.ThrowIfNull(turns);
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfDisposed();

        (string content, TokenUsage? usage) = await _serverClient.StreamChatCompletionAsync(
            systemPrompt,
            turns,
            settings,
            jsonObjectMode: false,
            temperature: 0.55,
            maxTokens: 768,
            onDelta,
            cancellationToken,
            topP: 0.9,
            repeatPenalty: 1.12,
            presencePenalty: 0.2).ConfigureAwait(false);

        return (content, usage, ResolveModelName(settings));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _serverClient.UnloadNow();
    }

    private string ResolveModelName(AppSettings settings)
    {
        if (settings.LocalAiPreset != LocalAiPresetKind.Custom)
        {
            LocalAiModelPreset? preset = ProviderModelCatalog.FindLocalAiPreset(settings.LocalAiPreset);
            if (preset is not null)
            {
                return preset.Id;
            }
        }

        string? modelPath = _runtimeManager.ResolveModelPath(settings);
        if (!string.IsNullOrWhiteSpace(modelPath))
        {
            return Path.GetFileName(modelPath);
        }

        if (!string.IsNullOrWhiteSpace(settings.LocalAiCustomModelPath))
        {
            string fileName = Path.GetFileName(settings.LocalAiCustomModelPath.Trim());
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                return fileName;
            }
        }

        return "local-mini-ai";
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }
}
