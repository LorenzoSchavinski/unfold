using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;

namespace Unfold.Providers;

public sealed class CodexCliProvider : IUnfoldProvider
{
    private static readonly TimeSpan ExecutionTimeout = TimeSpan.FromSeconds(45);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly Regex ValidModelRegex = new("^[A-Za-z0-9._:/-]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly object _schemaLock = new();
    private readonly object _activeProcessesLock = new();
    private readonly HashSet<Process> _activeProcesses = new();

    private string? _schemaFilePath;
    private int _disposed;

    public AiProviderKind Kind => AiProviderKind.CodexCli;
    public string DisplayName => "Codex";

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

        EnsureSchemaFile();
        return Task.CompletedTask;
    }

    public async Task<ProviderExecutionResult> ExplainAsync(
        CaptureContext context,
        AppSettings settings,
        IReadOnlyCollection<string> knownTerms,
        Action<string>? onPartialSummary,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfDisposed();

        var sw = Stopwatch.StartNew();
        string model = NormalizeModel(settings.CodexModel);
        string effort = NormalizeEffort(settings.EffortLevel);
        SpeedTierKind speedTier = settings.SpeedTier;

        string executablePath = ResolveExecutable()
            ?? throw new InvalidOperationException(@"Codex CLI not found on PATH or in %APPDATA%\npm.");

        string schemaPath = EnsureSchemaFile();
        string outputFile = Path.Combine(Path.GetTempPath(), $"unfold-codex-out-{Guid.NewGuid():N}.json");

        string systemPrompt = UnfoldPromptBuilder.BuildSystemPrompt();
        string userPrompt = UnfoldPromptBuilder.BuildUserPrompt(context, settings, knownTerms);
        string combinedPrompt = string.Concat(systemPrompt, "\n\n", userPrompt);

        ProcessStartInfo startInfo = BuildStartInfo(executablePath, schemaPath, outputFile, model, effort, speedTier);

        using var process = new Process { StartInfo = startInfo };
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(ExecutionTimeout);
        bool started = false;

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Failed to start Codex CLI process.");
            }

            started = true;
            TrackProcess(process);

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            await process.StandardInput.WriteAsync(combinedPrompt.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
            process.StandardInput.Close();

            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                string detail = ResolveErrorDetail(stderr, stdout);
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(detail)
                        ? $"Codex CLI exited with code {process.ExitCode}."
                        : $"Codex CLI exited with code {process.ExitCode}: {detail}");
            }

            if (!File.Exists(outputFile))
            {
                string detail = ResolveErrorDetail(stderr, stdout);
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(detail)
                        ? "Codex CLI did not produce an output file."
                        : $"Codex CLI did not produce an output file: {detail}");
            }

            string raw = await File.ReadAllTextAsync(outputFile, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            sw.Stop();

            UnfoldDefinition definition = UnfoldResponseParser.Parse(raw, context.Term, DisplayName);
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
            if (started)
            {
                KillProcessSafely(process);
            }

            UntrackProcess(process);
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
        lock (_schemaLock)
        {
            schemaPath = _schemaFilePath;
            _schemaFilePath = null;
        }

        TryDeleteFile(schemaPath);
    }

    private static string? ResolveExecutable()
    {
        return CliExecutableResolver.Resolve("codex", @"%APPDATA%\npm\codex.cmd", @"%APPDATA%\npm\codex.exe");
    }

    private static string NormalizeModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return string.Empty;
        }

        string trimmed = model.Trim();
        if (!ValidModelRegex.IsMatch(trimmed))
        {
            throw new InvalidOperationException(
                "Codex model name contains invalid characters. Allowed characters: letters, digits, '.', '_', ':', '/', and '-'.");
        }

        return trimmed;
    }

    private static string NormalizeEffort(string? effort)
    {
        if (string.IsNullOrWhiteSpace(effort))
        {
            return "low";
        }

        string normalized = effort.Trim().ToLowerInvariant();
        return normalized switch
        {
            "minimal" or "low" or "medium" or "high" or "xhigh" => normalized,
            _ => throw new InvalidOperationException(
                $"Invalid Codex effort level '{effort}'. Allowed: minimal, low, medium, high, xhigh."),
        };
    }

    private static string? ResolveServiceTierValue(SpeedTierKind speedTier)
    {
        return speedTier switch
        {
            SpeedTierKind.Fast => "fast",
            SpeedTierKind.Priority => "priority",
            _ => null,
        };
    }

    private string EnsureSchemaFile()
    {
        lock (_schemaLock)
        {
            ThrowIfDisposed();

            if (!string.IsNullOrEmpty(_schemaFilePath) && File.Exists(_schemaFilePath))
            {
                return _schemaFilePath;
            }

            string path = Path.Combine(Path.GetTempPath(), $"unfold-codex-schema-{Guid.NewGuid():N}.json");
            File.WriteAllText(path, UnfoldPromptBuilder.BuildJsonSchema(), Utf8NoBom);
            _schemaFilePath = path;
            return path;
        }
    }

    private static ProcessStartInfo BuildStartInfo(
        string executablePath,
        string schemaPath,
        string outputFile,
        string model,
        string effort,
        SpeedTierKind speedTier)
    {
        string? serviceTier = ResolveServiceTierValue(speedTier);
        var startInfo = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetTempPath(),
        };

        startInfo.Environment.Remove("ELECTRON_RUN_AS_NODE");
        if (!startInfo.Environment.TryGetValue("CODEX_INTERNAL_ORIGINATOR_OVERRIDE", out string? originator) ||
            string.IsNullOrWhiteSpace(originator))
        {
            startInfo.Environment["CODEX_INTERNAL_ORIGINATOR_OVERRIDE"] = "Unfold";
        }

        if (IsBatchScript(executablePath))
        {
            startInfo.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
            var sb = new StringBuilder();
            sb.Append("/d /s /c \"")
                .Append(QuoteCmdArgument(executablePath))
                .Append(" exec --json --ephemeral --skip-git-repo-check --sandbox read-only --output-schema ")
                .Append(QuoteCmdArgument(schemaPath))
                .Append(" -o ")
                .Append(QuoteCmdArgument(outputFile))
                .Append(" -c ")
                .Append(QuoteCmdArgument($"model_reasoning_effort='{effort}'"));

            if (serviceTier is not null)
            {
                sb.Append(" -c ").Append(QuoteCmdArgument($"service_tier='{serviceTier}'"));
            }

            if (!string.IsNullOrEmpty(model))
            {
                sb.Append(" -m ").Append(QuoteCmdArgument(model));
            }

            sb.Append(" -\"");
            startInfo.Arguments = sb.ToString();
            return startInfo;
        }

        startInfo.FileName = executablePath;
        startInfo.ArgumentList.Add("exec");
        startInfo.ArgumentList.Add("--json");
        startInfo.ArgumentList.Add("--ephemeral");
        startInfo.ArgumentList.Add("--skip-git-repo-check");
        startInfo.ArgumentList.Add("--sandbox");
        startInfo.ArgumentList.Add("read-only");
        startInfo.ArgumentList.Add("--output-schema");
        startInfo.ArgumentList.Add(schemaPath);
        startInfo.ArgumentList.Add("-o");
        startInfo.ArgumentList.Add(outputFile);
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add($"model_reasoning_effort=\"{effort}\"");

        if (serviceTier is not null)
        {
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add($"service_tier=\"{serviceTier}\"");
        }

        if (!string.IsNullOrEmpty(model))
        {
            startInfo.ArgumentList.Add("-m");
            startInfo.ArgumentList.Add(model);
        }

        startInfo.ArgumentList.Add("-");
        return startInfo;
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

    private static bool IsBatchScript(string path)
    {
        string ext = Path.GetExtension(path);
        return string.Equals(ext, ".cmd", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ext, ".bat", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly char[] UnsafeCmdCharacters = ['"', '%', '\r', '\n', '\0', '&', '|', '<', '>', '^'];

    private static string QuoteCmdArgument(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        if (value.IndexOfAny(UnsafeCmdCharacters) >= 0)
        {
            throw new InvalidOperationException(
                "Command argument contains characters that cannot be safely passed through cmd.exe.");
        }

        return "\"" + value + "\"";
    }

    internal static TokenUsage? TryParseUsageFromJsonl(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return null;
        bool found = false;
        long input = 0, cached = 0, cacheWrite = 0, output = 0;

        foreach (string line in stdout.Split('\n'))
        {
            using JsonDocument? doc = TryParseJsonObject(line);
            if (doc is null) continue;
            JsonElement root = doc.RootElement;
            if (ReadString(root, "type") != "turn.completed" ||
                !root.TryGetProperty("usage", out JsonElement u) ||
                u.ValueKind != JsonValueKind.Object) continue;

            found = true;
            input += ReadToken(u, "input_tokens");
            cached += ReadToken(u, "cached_input_tokens");
            cacheWrite += ReadToken(u, "cache_write_input_tokens");
            output += ReadToken(u, "output_tokens");
        }

        return found ? new TokenUsage(Cap(input), Cap(cached), Cap(cacheWrite), Cap(output), null, true) : null;
        static int Cap(long v) => (int)Math.Min(v, int.MaxValue);
    }

    private static JsonDocument? TryParseJsonObject(string raw)
    {
        string s = raw.Trim();
        if (s.Length == 0 || s[0] != '{') return null;
        try
        {
            JsonDocument d = JsonDocument.Parse(s);
            if (d.RootElement.ValueKind == JsonValueKind.Object) return d;
            d.Dispose();
        }
        catch (JsonException) { }
        return null;
    }

    private static long ReadToken(JsonElement o, string k) =>
        o.TryGetProperty(k, out JsonElement e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out long v) ? Math.Max(0L, v) : 0L;

    private static string? ReadString(JsonElement o, string k) =>
        o.TryGetProperty(k, out JsonElement e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    private static string ResolveErrorDetail(string stderr, string stdout)
    {
        if (!string.IsNullOrWhiteSpace(stderr)) return stderr.Trim();
        if (string.IsNullOrWhiteSpace(stdout)) return string.Empty;

        var msgs = new List<string>();
        foreach (string line in stdout.Split('\n'))
        {
            using JsonDocument? doc = TryParseJsonObject(line);
            if (doc is null) continue;
            JsonElement root = doc.RootElement;
            string? msg = root.TryGetProperty("error", out JsonElement err)
                ? (err.ValueKind == JsonValueKind.String ? err.GetString() : err.ValueKind == JsonValueKind.Object ? ReadString(err, "message") : null)
                : null;
            msg ??= ReadString(root, "message");
            if (string.IsNullOrWhiteSpace(msg)) continue;
            string t = msg.Trim();
            if (!msgs.Contains(t)) msgs.Add(t);
        }

        return msgs.Count > 0 ? string.Join("; ", msgs) : stdout.Trim();
    }
}
