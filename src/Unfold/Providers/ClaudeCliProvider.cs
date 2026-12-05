using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;

namespace Unfold.Providers;

public sealed class ClaudeCliProvider : IUnfoldProvider
{
    private const int MaxStderrLines = 40;
    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(35);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly Regex ValidModelRegex = new("^[A-Za-z0-9._:/-]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly string[] StrippedEnvironmentVariables =
    {
        "ELECTRON_RUN_AS_NODE",
        "CLAUDECODE",
        "CLAUDE_CODE_SESSION_ID",
        "CLAUDE_CODE_HOST_SESSION_ID",
        "CLAUDE_CODE_CHILD_SESSION",
        "CLAUDE_CODE_SESSION_ATTENDED",
        "CLAUDE_CODE_MESSAGING_SOCKET",
        "CLAUDE_CODE_MESSAGING_TOKEN",
        "CLAUDE_CODE_EXECPATH",
        "CLAUDE_CODE_DESKTOP_APP_VERSION",
        "CLAUDE_EFFORT",
        "CLAUDE_PID",
        "CLAUDE_AGENT_SDK_VERSION",
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _processLock = new();
    private readonly object _stderrLock = new();
    private readonly Queue<string> _stderrLines = new(MaxStderrLines);

    private Process? _process;
    private string? _activeModel;
    private int _disposed;

    public AiProviderKind Kind => AiProviderKind.ClaudeCli;
    public string DisplayName => "Claude";

    public ProviderAvailability CheckAvailability()
    {
        string? executablePath = ResolveExecutable();
        if (executablePath is null)
        {
            return new ProviderAvailability(
                Kind,
                DisplayName,
                false,
                @"Claude CLI not found on PATH or in %USERPROFILE%\.local\bin");
        }

        return new ProviderAvailability(Kind, DisplayName, true, $"Ready ({executablePath})");
    }

    public async Task WarmUpAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfDisposed();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            EnsureResidentProcess(NormalizeModel(settings.ClaudeModel));
        }
        finally
        {
            ReleaseGateSafely();
        }
    }

    public async Task<UnfoldDefinition> ExplainAsync(
        CaptureContext context,
        AppSettings settings,
        IReadOnlyCollection<string> knownTerms,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(settings);
        ThrowIfDisposed();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            Process process = EnsureResidentProcess(NormalizeModel(settings.ClaudeModel));
            string userPrompt = UnfoldPromptBuilder.BuildUserPrompt(context, settings, knownTerms);
            string requestLine = SerializeUserTurn(userPrompt);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(ResponseTimeout);

            string resultText;
            try
            {
                await process.StandardInput.WriteLineAsync(requestLine.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
                resultText = await ReadResultAsync(process, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TearDownProcess();
                throw new TimeoutException($"Claude CLI timed out after {(int)ResponseTimeout.TotalSeconds} seconds.");
            }
            catch (OperationCanceledException)
            {
                TearDownProcess();
                throw;
            }
            catch
            {
                TearDownProcess();
                throw;
            }

            return UnfoldResponseParser.Parse(resultText, context.Term, DisplayName);
        }
        finally
        {
            ReleaseGateSafely();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        TearDownProcess();

        bool acquired = false;
        try
        {
            acquired = _gate.Wait(TimeSpan.FromSeconds(2));
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (acquired)
            {
                _gate.Release();
            }
        }
        finally
        {
            _gate.Dispose();
        }
    }

    private static string? ResolveExecutable()
    {
        return CliExecutableResolver.Resolve("claude", @"%USERPROFILE%\.local\bin\claude.exe");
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
                "Claude model name contains invalid characters. Allowed characters: letters, digits, '.', '_', ':', '/', and '-'.");
        }

        return trimmed;
    }

    private Process EnsureResidentProcess(string model)
    {
        lock (_processLock)
        {
            if (_process is not null &&
                !_process.HasExited &&
                string.Equals(_activeModel, model, StringComparison.Ordinal))
            {
                return _process;
            }
        }

        TearDownProcess();

        string executablePath = ResolveExecutable()
            ?? throw new InvalidOperationException(@"Claude CLI not found on PATH or in %USERPROFILE%\.local\bin.");

        ClearStderr();

        ProcessStartInfo startInfo = BuildStartInfo(executablePath, model);
        var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("Failed to start Claude CLI process.");
        }

        lock (_processLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                KillAndDisposeProcess(process);
                throw new ObjectDisposedException(nameof(ClaudeCliProvider));
            }

            _process = process;
            _activeModel = model;
        }

        _ = DrainStderrAsync(process);
        return process;
    }

    private static ProcessStartInfo BuildStartInfo(string executablePath, string model)
    {
        string systemPrompt = UnfoldPromptBuilder.BuildSystemPrompt();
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
            // Run from temp so Claude CLI never picks up a repository CLAUDE.md.
            WorkingDirectory = Path.GetTempPath(),
        };

        // Strip host Electron/Claude session vars so nested launches from Claude Code or T3 Code do not conflict, while keeping HOME/USERPROFILE for subscription auth.
        foreach (string name in StrippedEnvironmentVariables)
        {
            startInfo.Environment.Remove(name);
        }

        startInfo.Environment["CLAUDE_CODE_ENTRYPOINT"] = "unfold";

        if (IsBatchScript(executablePath))
        {
            if (executablePath.AsSpan().IndexOfAny("\"%\r\n\0&|<>^") >= 0)
            {
                throw new InvalidOperationException("Claude CLI executable path contains unsafe shell characters.");
            }

            string singleLinePrompt = systemPrompt.Replace("\r\n", " ").Replace('\n', ' ');
            startInfo.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
            var sb = new StringBuilder();
            sb.Append("/d /s /c \"\"")
                .Append(executablePath)
                .Append("\" -p --input-format stream-json --output-format stream-json --verbose --tools \"\" --strict-mcp-config --no-session-persistence --effort low --system-prompt ")
                .Append(QuoteCmdArgument(singleLinePrompt));
            if (!string.IsNullOrEmpty(model))
            {
                sb.Append(" --model ").Append(QuoteCmdArgument(model));
            }
            sb.Append('"');
            startInfo.Arguments = sb.ToString();
            return startInfo;
        }

        startInfo.FileName = executablePath;
        // Never pass --bare: it disables OAuth subscription authentication.
        startInfo.ArgumentList.Add("-p");
        startInfo.ArgumentList.Add("--input-format");
        startInfo.ArgumentList.Add("stream-json");
        startInfo.ArgumentList.Add("--output-format");
        startInfo.ArgumentList.Add("stream-json");
        startInfo.ArgumentList.Add("--verbose");
        startInfo.ArgumentList.Add("--tools");
        startInfo.ArgumentList.Add(string.Empty);
        startInfo.ArgumentList.Add("--strict-mcp-config");
        startInfo.ArgumentList.Add("--no-session-persistence");
        startInfo.ArgumentList.Add("--effort");
        startInfo.ArgumentList.Add("low");
        startInfo.ArgumentList.Add("--system-prompt");
        startInfo.ArgumentList.Add(systemPrompt);

        if (!string.IsNullOrEmpty(model))
        {
            startInfo.ArgumentList.Add("--model");
            startInfo.ArgumentList.Add(model);
        }

        return startInfo;
    }

    private static string SerializeUserTurn(string userPrompt)
    {
        return JsonSerializer.Serialize(new
        {
            type = "user",
            message = new
            {
                role = "user",
                content = userPrompt,
            },
        });
    }

    private async Task<string> ReadResultAsync(Process process, CancellationToken cancellationToken)
    {
        while (true)
        {
            string? line = await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                string stderr = GetRecentStderr();
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(stderr)
                        ? "Claude CLI process exited before returning a result."
                        : $"Claude CLI process exited before returning a result: {stderr}");
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (!TryParseResultLine(line, out string? resultText, out bool isError))
            {
                continue;
            }

            if (isError)
            {
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(resultText)
                        ? "Claude CLI returned an error result."
                        : $"Claude CLI error: {resultText}");
            }

            return resultText ?? string.Empty;
        }
    }

    private static bool TryParseResultLine(string line, out string? resultText, out bool isError)
    {
        resultText = null;
        isError = false;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!root.TryGetProperty("type", out JsonElement typeElement) ||
                typeElement.ValueKind != JsonValueKind.String ||
                !string.Equals(typeElement.GetString(), "result", StringComparison.Ordinal))
            {
                return false;
            }

            if (root.TryGetProperty("is_error", out JsonElement errorFlag) &&
                errorFlag.ValueKind == JsonValueKind.True)
            {
                isError = true;
            }

            if (root.TryGetProperty("result", out JsonElement resultElement) &&
                resultElement.ValueKind == JsonValueKind.String)
            {
                resultText = resultElement.GetString();
            }
            else if (isError &&
                root.TryGetProperty("error", out JsonElement errorElement) &&
                errorElement.ValueKind == JsonValueKind.String)
            {
                resultText = errorElement.GetString();
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task DrainStderrAsync(Process process)
    {
        try
        {
            while (true)
            {
                string? line = await process.StandardError.ReadLineAsync().ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                lock (_stderrLock)
                {
                    if (_stderrLines.Count >= MaxStderrLines)
                    {
                        _stderrLines.Dequeue();
                    }

                    _stderrLines.Enqueue(line.Trim());
                }
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        catch (IOException)
        {
        }
    }

    private void ClearStderr()
    {
        lock (_stderrLock)
        {
            _stderrLines.Clear();
        }
    }

    private string GetRecentStderr()
    {
        lock (_stderrLock)
        {
            return _stderrLines.Count == 0 ? string.Empty : string.Join(Environment.NewLine, _stderrLines);
        }
    }

    private void TearDownProcess()
    {
        Process? process;
        lock (_processLock)
        {
            process = _process;
            _process = null;
            _activeModel = null;
        }

        if (process is not null)
        {
            KillAndDisposeProcess(process);
        }
    }

    private static void KillAndDisposeProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (NotSupportedException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }

        try
        {
            process.Dispose();
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    private void ReleaseGateSafely()
    {
        try
        {
            _gate.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static bool IsBatchScript(string path)
    {
        string ext = Path.GetExtension(path);
        return string.Equals(ext, ".cmd", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ext, ".bat", StringComparison.OrdinalIgnoreCase);
    }

    private static string QuoteCmdArgument(string value)
    {
        // cmd.exe treats \" as a quote toggle rather than an escape, so strip unsafe shell characters and avoid ".
        string sanitized = value
            .Replace("\r\n", " ")
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('"', '\'');

        var sb = new StringBuilder(sanitized.Length + 2);
        sb.Append('"');
        foreach (char c in sanitized)
        {
            if (c is '%' or '&' or '|' or '<' or '>' or '^' or '\0')
            {
                continue;
            }

            sb.Append(c);
        }

        sb.Append('"');
        return sb.ToString();
    }
}
