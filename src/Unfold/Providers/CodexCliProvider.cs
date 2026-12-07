using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;

namespace Unfold.Providers;

public sealed class CodexCliProvider : IUnfoldProvider
{
    private static readonly TimeSpan ExecutionTimeout = TimeSpan.FromSeconds(45);

    private readonly object _schemaLock = new();
    private readonly object _activeProcessesLock = new();
    private readonly HashSet<Process> _activeProcesses = new();

    private string? _schemaFilePath;
    private string? _webSearchSchemaFilePath;
    private int _disposed;

    public AiProviderKind Kind => AiProviderKind.CodexCli;
    public string DisplayName => "Codex";
    public bool SupportsWebSearch => true;

    public ProviderAvailability CheckAvailability()
    {
        string? executablePath = ResolveExecutable();
        if (executablePath is null)
        {
            return new ProviderAvailability(
                Kind,
                DisplayName,
                false,
                @"Codex CLI not found on PATH or in %APPDATA%\npm");
        }

        return new ProviderAvailability(Kind, DisplayName, true, $"Ready ({executablePath})");
    }

    public Task WarmUpAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        if (ResolveExecutable() is null)
        {
            throw new InvalidOperationException(@"Codex CLI not found on PATH or in %APPDATA%\npm.");
        }

        EnsureSchemaFile(useWebSearch: false);
        return Task.CompletedTask;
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

        var sw = Stopwatch.StartNew();
        string model = CodexCliHelper.NormalizeModel(settings.CodexModel);
        string effort = CodexCliHelper.NormalizeEffort(settings.EffortLevel);
        SpeedTierKind speedTier = settings.SpeedTier;

        string executablePath = ResolveExecutable()
            ?? throw new InvalidOperationException(@"Codex CLI not found on PATH or in %APPDATA%\npm.");

        string schemaPath = EnsureSchemaFile(useWebSearch);
        string outputFile = Path.Combine(Path.GetTempPath(), $"unfold-codex-out-{Guid.NewGuid():N}.json");

        if (useWebSearch)
        {
            onStatusChanged?.Invoke("Searching web...");
        }

        string systemPrompt = useWebSearch
            ? UnfoldPromptBuilder.BuildWebSearchSystemPrompt()
            : UnfoldPromptBuilder.BuildSystemPrompt();
        string userPrompt = UnfoldPromptBuilder.BuildUserPrompt(context, settings);
        string combinedPrompt = string.Concat(systemPrompt, "\n\n", userPrompt);

        ProcessStartInfo startInfo = CodexCliHelper.BuildStartInfo(
            executablePath,
            schemaPath,
            outputFile,
            model,
            effort,
            speedTier,
            useWebSearch);

        using var process = new Process { StartInfo = startInfo };
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ExecutionTimeout);
        bool started = false;
        Task<string>? stdoutTask = null;
        Task<string>? stderrTask = null;

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Failed to start Codex CLI process.");
            }

            ChildProcessJob.TryAssign(process);
            started = true;
            TrackProcess(process);

            stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            await process.StandardInput.WriteAsync(combinedPrompt.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
            process.StandardInput.Close();

            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                string detail = CodexCliHelper.ResolveErrorDetail(stderr, stdout);
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(detail)
                        ? $"Codex CLI exited with code {process.ExitCode}."
                        : $"Codex CLI exited with code {process.ExitCode}: {detail}");
            }

            if (!File.Exists(outputFile))
            {
                string detail = CodexCliHelper.ResolveErrorDetail(stderr, stdout);
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(detail)
                        ? "Codex CLI did not produce an output file."
                        : $"Codex CLI did not produce an output file: {detail}");
            }

            string raw = await File.ReadAllTextAsync(outputFile, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            sw.Stop();

            UnfoldDefinition parsed = UnfoldResponseParser.Parse(raw, context.Term, DisplayName);
            UnfoldDefinition definition = useWebSearch
                ? parsed with { NeedsWebSearch = false, UsedWebSearch = true }
                : parsed;
            TokenUsage? usage = TryParseUsageFromJsonl(stdout);
            return new ProviderExecutionResult(
                Definition: definition,
                SystemPrompt: systemPrompt,
                UserPrompt: userPrompt,
                RawResponse: raw,
                ModelUsed: string.IsNullOrEmpty(model) ? "default" : model,
                EffortUsed: effort,
                SpeedTierUsed: speedTier.ToString(),
                ProviderMs: sw.ElapsedMilliseconds,
                Usage: usage);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Codex CLI timed out after {(int)ExecutionTimeout.TotalSeconds} seconds.");
        }
        finally
        {
            if (stdoutTask is { IsCompleted: false } || stderrTask is { IsCompleted: false })
            {
                try
                {
                    timeoutCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            if (started)
            {
                KillProcessSafely(process);
            }

            UntrackProcess(process);

            try
            {
                process.Dispose();
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
            }

            await ObserveStreamTaskAsync(stdoutTask).ConfigureAwait(false);
            await ObserveStreamTaskAsync(stderrTask).ConfigureAwait(false);
            TryDeleteFile(outputFile);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Process[] running;
        lock (_activeProcessesLock)
        {
            running = new Process[_activeProcesses.Count];
            _activeProcesses.CopyTo(running);
            _activeProcesses.Clear();
        }

        foreach (Process process in running)
        {
            KillProcessSafely(process);
        }

        string? schemaPath;
        string? webSearchSchemaPath;
        lock (_schemaLock)
        {
            schemaPath = _schemaFilePath;
            _schemaFilePath = null;
            webSearchSchemaPath = _webSearchSchemaFilePath;
            _webSearchSchemaFilePath = null;
        }

        TryDeleteFile(schemaPath);
        TryDeleteFile(webSearchSchemaPath);
    }

    private static string? ResolveExecutable()
    {
        return CliExecutableResolver.Resolve("codex", @"%APPDATA%\npm\codex.cmd", @"%APPDATA%\npm\codex.exe");
    }

    private string EnsureSchemaFile(bool useWebSearch)
    {
        lock (_schemaLock)
        {
            ThrowIfDisposed();

            string? cachedPath = useWebSearch ? _webSearchSchemaFilePath : _schemaFilePath;
            if (!string.IsNullOrEmpty(cachedPath) && File.Exists(cachedPath))
            {
                return cachedPath;
            }

            string prefix = useWebSearch ? "unfold-codex-websearch-schema" : "unfold-codex-schema";
            string path = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}.json");
            File.WriteAllText(
                path,
                UnfoldPromptBuilder.BuildJsonSchema(includeFoundWebInfo: useWebSearch),
                CodexCliHelper.Utf8NoBom);

            if (useWebSearch)
            {
                _webSearchSchemaFilePath = path;
            }
            else
            {
                _schemaFilePath = path;
            }

            return path;
        }
    }

    private void TrackProcess(Process process)
    {
        lock (_activeProcessesLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                KillProcessSafely(process);
                throw new ObjectDisposedException(nameof(CodexCliProvider));
            }

            _activeProcesses.Add(process);
        }
    }

    private void UntrackProcess(Process process)
    {
        lock (_activeProcessesLock)
        {
            _activeProcesses.Remove(process);
        }
    }

    private static void KillProcessSafely(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        catch (NotSupportedException)
        {
        }
        catch (Win32Exception)
        {
        }
        catch (AggregateException)
        {
        }
    }

    private static async Task ObserveStreamTaskAsync(Task<string>? task)
    {
        if (task is null || task.IsCompletedSuccessfully)
        {
            return;
        }

        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    internal static TokenUsage? TryParseUsageFromJsonl(string? stdout) =>
        CodexCliHelper.TryParseUsageFromJsonl(stdout);
}
