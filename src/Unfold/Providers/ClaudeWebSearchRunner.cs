using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;

namespace Unfold.Providers;

internal static class ClaudeWebSearchRunner
{
    private static readonly TimeSpan WebSearchTimeout = TimeSpan.FromSeconds(60);

    internal static async Task<ProviderExecutionResult> RunAsync(
        CaptureContext context,
        AppSettings settings,
        Action<string>? onPartialSummary,
        Action<string>? onStatusChanged,
        Func<string> ensureFastModeSettingsFile,
        string providerDisplayName,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var sw = Stopwatch.StartNew();
        string executablePath = ClaudeCliProvider.ResolveExecutable()
            ?? throw new InvalidOperationException(@"Claude CLI not found on PATH or in %USERPROFILE%\.local\bin.");
        string model = ClaudeCliProtocol.NormalizeModel(settings.ClaudeModel);
        string effort = ClaudeCliProtocol.NormalizeEffort(settings.EffortLevel);
        SpeedTierKind speedTier = settings.SpeedTier;

        string systemPrompt = UnfoldPromptBuilder.BuildWebSearchSystemPrompt();
        string userPrompt = UnfoldPromptBuilder.BuildUserPrompt(context, settings);
        ProcessStartInfo startInfo = ClaudeCliProtocol.BuildOneShotWebSearchStartInfo(
            executablePath,
            model,
            effort,
            speedTier,
            ensureFastModeSettingsFile);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(WebSearchTimeout);

        var stderrLines = new Queue<string>(ClaudeCliProvider.MaxStderrLines);
        var stderrLock = new object();
        Process? process = null;
        CancellationTokenRegistration cancelReg = default;

        try
        {
            process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                process.Dispose();
                process = null;
                throw new InvalidOperationException("Failed to start Claude CLI web search process.");
            }

            ChildProcessJob.TryAssign(process);
            Task stderrTask = ClaudeCliProvider.DrainStderrAsync(process, stderrLines, stderrLock);
            cancelReg = timeoutCts.Token.Register(
                static state => ClaudeCliProvider.KillProcessSafely((Process)state!),
                process);

            await process.StandardInput.WriteAsync(userPrompt.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
            process.StandardInput.Close();

            (string finalText, TokenUsage? usage) = await ReadResultAsync(
                process,
                stderrTask,
                stderrLines,
                stderrLock,
                onPartialSummary,
                onStatusChanged,
                timeoutCts.Token).ConfigureAwait(false);

            sw.Stop();
            UnfoldDefinition definition = UnfoldResponseParser.Parse(finalText, context.Term, providerDisplayName) with
            {
                NeedsWebSearch = false,
                UsedWebSearch = true,
            };

            return new ProviderExecutionResult(
                Definition: definition,
                SystemPrompt: systemPrompt,
                UserPrompt: userPrompt,
                RawResponse: finalText,
                ModelUsed: string.IsNullOrEmpty(model) ? "default" : model,
                EffortUsed: effort,
                SpeedTierUsed: speedTier.ToString(),
                ProviderMs: sw.ElapsedMilliseconds,
                Usage: usage);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Claude CLI web search timed out after {(int)WebSearchTimeout.TotalSeconds} seconds.");
        }
        finally
        {
            // Dispose the registration before disposing the Process so an in-flight kill callback cannot race.
            cancelReg.Dispose();
            if (process is not null)
            {
                ClaudeCliProvider.KillAndDisposeProcess(process);
            }
        }
    }

    private static async Task<(string RawResponse, TokenUsage? Usage)> ReadResultAsync(
        Process process,
        Task stderrTask,
        Queue<string> stderrLines,
        object stderrLock,
        Action<string>? onPartialSummary,
        Action<string>? onStatusChanged,
        CancellationToken cancellationToken)
    {
        StringBuilder? streamBuffer = onPartialSummary is null ? null : new StringBuilder();
        int lastEmittedLength = 0;

        while (true)
        {
            string? line = await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                string stderr = await ReadRecentStderrAsync(stderrTask, stderrLines, stderrLock).ConfigureAwait(false);
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(stderr)
                        ? "Claude CLI web search process exited before returning a result."
                        : $"Claude CLI web search process exited before returning a result: {stderr}");
            }

            if (string.IsNullOrWhiteSpace(line)) continue;

            if (ClaudeCliProtocol.TryProcessStreamLine(
                    line,
                    streamBuffer,
                    out bool deltaAppended,
                    out bool toolUseStarted,
                    out string? resultText,
                    out bool isError,
                    out TokenUsage? usage))
            {
                if (isError)
                {
                    if (string.IsNullOrWhiteSpace(resultText))
                    {
                        string stderr = await ReadRecentStderrAsync(stderrTask, stderrLines, stderrLock).ConfigureAwait(false);
                        throw new InvalidOperationException(
                            string.IsNullOrWhiteSpace(stderr)
                                ? "Claude CLI web search returned an error result."
                                : $"Claude CLI web search returned an error result: {stderr}");
                    }

                    throw new InvalidOperationException($"Claude CLI web search error: {resultText}");
                }

                if (string.IsNullOrWhiteSpace(resultText))
                {
                    string stderr = await ReadRecentStderrAsync(stderrTask, stderrLines, stderrLock).ConfigureAwait(false);
                    throw new InvalidOperationException(
                        string.IsNullOrWhiteSpace(stderr)
                            ? "Claude CLI web search returned an empty result."
                            : $"Claude CLI web search returned an empty result: {stderr}");
                }

                return (resultText, usage);
            }

            if (toolUseStarted)
            {
                lastEmittedLength = 0;
                onStatusChanged?.Invoke("Searching web...");
            }

            if (deltaAppended && onPartialSummary is not null && streamBuffer is not null)
            {
                string? partial = UnfoldResponseParser.TryExtractPartialSummary(streamBuffer.ToString());
                if (!string.IsNullOrEmpty(partial) && partial.Length > lastEmittedLength)
                {
                    lastEmittedLength = partial.Length;
                    onPartialSummary(partial);
                }
            }
        }
    }

    private static async Task<string> ReadRecentStderrAsync(
        Task stderrTask,
        Queue<string> stderrLines,
        object stderrLock)
    {
        try
        {
            await stderrTask.WaitAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
        }
        catch (TimeoutException) { }

        return ClaudeCliProvider.FormatStderr(stderrLines, stderrLock);
    }
}
