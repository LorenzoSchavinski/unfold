using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;
using Unfold.Providers;

namespace Unfold.Services;

internal readonly record struct CodexTurnRequest(
    string UserMessage,
    IReadOnlyList<DeepChatTurn> History,
    string SystemPrompt,
    string Model,
    string Effort,
    SpeedTierKind SpeedTier,
    bool AllowWebSearch,
    TimeSpan Timeout,
    Action<string>? OnDelta,
    Action<Process> OnProcessStarted,
    Action<Process> OnProcessEnded);

internal static class DeepChatCodexRunner
{
    private const int MaxContextChars = 1000;
    private const int MaxSummaryChars = 500;
    private const int MaxTranscriptTurns = 16;
    private const int MaxErrorDetailChars = 400;
    private const StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;
    private static readonly char[] UnsafeCmdChars = ['"', '%', '\r', '\n', '\0', '&', '|', '<', '>', '^'];

    internal static string BuildInitialQuestion(DeepChatContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (HasText(context.FollowUpPrompt))
        {
            return context.FollowUpPrompt!.Trim();
        }

        string term = (context.Term ?? string.Empty).Trim();
        return term.Length == 0
            ? "Explain this concept more deeply in this context with a short concrete example."
            : $"Explain \"{term}\" in more depth for this context (include a short example if helpful).";
    }

    internal static string BuildClipboardPrompt(DeepChatContext context, IReadOnlyList<DeepChatTurn> turns)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(turns);

        var sb = new StringBuilder();
        AppendLineIfPresent(sb, "Term", context.Term);
        AppendLineIfPresent(sb, "Topic", context.Topic);
        AppendLineIfPresent(sb, "Source", context.SourceAppTitle);
        AppendLineIfPresent(sb, "Summary", context.InitialSummary);
        if (HasText(context.SurroundingContext))
        {
            sb.AppendLine("Context:").AppendLine(context.SurroundingContext!.Trim());
        }

        if (sb.Length > 0)
        {
            sb.AppendLine();
        }

        if (turns.Count == 0)
        {
            return sb.Append("Question: ").Append(BuildInitialQuestion(context)).ToString();
        }

        sb.AppendLine("Conversation:");
        foreach (DeepChatTurn turn in turns)
        {
            if (HasText(turn.Text))
            {
                sb.Append(turn.IsUser ? "User: " : "Assistant: ")
                    .AppendLine(turn.Text.Trim())
                    .AppendLine();
            }
        }

        return sb.ToString().TrimEnd();
    }

    internal static string BuildSystemPrompt(DeepChatContext context, AppSettings settings, bool allowWebSearch)
    {
        string rawLang = (HasText(context.OutputLanguage) ? context.OutputLanguage : settings.OutputLanguage ?? string.Empty).Trim();
        string lang = rawLang.Length == 0 ||
            rawLang.Equals("Auto", IgnoreCase) ||
            rawLang.Equals("Auto (same as text)", IgnoreCase)
            ? "the same language as the surrounding context"
            : rawLang;

        var sb = new StringBuilder("You are Unfold's deep-dive tutor. Stay grounded in the term, source app, and context.\n")
            .AppendLine("Explain clearly and stay concise unless asked for depth. Use plain text only: no markdown syntax like **, #, or backticks, and never JSON.")
            .AppendLine("If the user corrects the initial summary or topic, accept their correction immediately and drop the earlier assumption.")
            .AppendLine("Answer the user's latest message directly without repeating previous replies.")
            .AppendLine("Never invent facts or names; if you do not reliably know a specific person, product, or detail, say so plainly in one sentence.");

        if (allowWebSearch)
        {
            sb.AppendLine("If you do not reliably know a specific person, game, product, or recent detail, run one short web search (2-3 words: term plus category or group, omitting clip channels, full video titles, and site names) to verify it before answering; base facts only on matching results.");
        }

        sb.Append("Answer in: ").AppendLine(lang);

        AppendLineIfPresent(sb, "Term", context.Term);
        AppendLineIfPresent(sb, "Initial lookup topic (may be wrong)", context.Topic);
        AppendLineIfPresent(sb, "Source app", context.SourceAppTitle);
        AppendLineIfPresent(sb, "Initial lookup summary (may be wrong)", HasText(context.InitialSummary) ? Truncate(context.InitialSummary, MaxSummaryChars) : null);
        if (HasText(context.SurroundingContext))
        {
            sb.AppendLine("Context:").AppendLine(Truncate(context.SurroundingContext, MaxContextChars));
        }

        return sb.ToString().TrimEnd();
    }

    internal static void ApplySystemPrompt(ProcessStartInfo si, string systemPrompt)
    {
        int idx = si.ArgumentList.IndexOf("--system-prompt");
        if (idx >= 0 && idx + 1 < si.ArgumentList.Count)
        {
            si.ArgumentList[idx + 1] = systemPrompt;
            return;
        }

        const string marker = " --system-prompt \"";
        int start = si.Arguments.IndexOf(marker, StringComparison.Ordinal);
        int end = start >= 0 ? si.Arguments.IndexOf('"', start + marker.Length) : -1;
        if (end > start)
        {
            si.Arguments = string.Concat(
                si.Arguments.AsSpan(0, start + 17),
                SanitizeCmdPrompt(systemPrompt),
                si.Arguments.AsSpan(end + 1));
        }
    }

    internal static string BuildTranscript(IReadOnlyList<DeepChatTurn> history, string userMessage)
    {
        if (history.Count == 0)
        {
            return userMessage;
        }

        int start = Math.Max(0, history.Count - MaxTranscriptTurns);
        var sb = new StringBuilder("Conversation so far:\n");
        for (int i = start; i < history.Count; i++)
        {
            DeepChatTurn turn = history[i];
            sb.Append(turn.IsUser ? "User: " : "Assistant: ").AppendLine(turn.Text);
        }

        return sb.Append("User: ").Append(userMessage).ToString();
    }

    internal static string NormalizeEffort(string? effortLevel)
    {
        if (!HasText(effortLevel))
        {
            return "low";
        }

        string normalized = effortLevel!.Trim().ToLowerInvariant();
        return normalized is "minimal" or "low" or "medium" or "high" or "xhigh"
            ? normalized
            : throw new InvalidOperationException($"Invalid Codex effort '{effortLevel}'.");
    }

    internal static async Task<(string Reply, TokenUsage? Usage, string LogPrompt)> SendCodexTurnAsync(
        CodexTurnRequest request,
        CancellationToken ct)
    {
        string exe = CliExecutableResolver.Resolve("codex", @"%APPDATA%\npm\codex.cmd", @"%APPDATA%\npm\codex.exe")
            ?? throw new InvalidOperationException(@"Codex CLI not found on PATH or in %APPDATA%\npm.");

        string outFile = Path.Combine(Path.GetTempPath(), $"unfold-codex-chat-{Guid.NewGuid():N}.txt");
        string transcript = BuildTranscript(request.History, request.UserMessage);

        using var proc = new Process { StartInfo = BuildStartInfo(exe, outFile, request.Model, request.Effort, request.SpeedTier, request.AllowWebSearch) };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(request.Timeout);

        bool started = false;
        Task<string>? outTask = null;
        Task<string>? errTask = null;
        try
        {
            if (!proc.Start())
            {
                throw new InvalidOperationException("Failed to start Codex CLI.");
            }

            ChildProcessJob.TryAssign(proc);
            started = true;
            request.OnProcessStarted(proc);

            outTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            errTask = proc.StandardError.ReadToEndAsync(cts.Token);

            try
            {
                await proc.StandardInput.WriteAsync(string.Concat(request.SystemPrompt, "\n\n", transcript).AsMemory(), cts.Token).ConfigureAwait(false);
                await proc.StandardInput.FlushAsync(cts.Token).ConfigureAwait(false);
                proc.StandardInput.Close();
            }
            catch (IOException)
            {
            }

            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            string stdout = await outTask.ConfigureAwait(false);
            string stderr = await errTask.ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            if (proc.ExitCode != 0 || !File.Exists(outFile))
            {
                throw new InvalidOperationException(BuildExitError(proc.ExitCode, stdout, stderr));
            }

            string reply = await File.ReadAllTextAsync(outFile, Encoding.UTF8, ct).ConfigureAwait(false);
            if (reply.Length > 0)
            {
                request.OnDelta?.Invoke(reply);
            }

            return (reply, CodexCliProvider.TryParseUsageFromJsonl(stdout), transcript);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Codex CLI timed out after {(int)request.Timeout.TotalSeconds}s.");
        }
        finally
        {
            if (started)
            {
                KillProcess(proc, dispose: false);
                request.OnProcessEnded(proc);
            }

            if (outTask is { IsCompleted: false } || errTask is { IsCompleted: false })
            {
                try { cts.Cancel(); }
                catch (ObjectDisposedException) { }
            }

            await ObserveStreamTaskAsync(outTask).ConfigureAwait(false);
            await ObserveStreamTaskAsync(errTask).ConfigureAwait(false);
            TryDeleteFile(outFile);
        }
    }

    internal static void KillProcess(Process? process, bool dispose)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is AggregateException or ObjectDisposedException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
        }
        finally
        {
            if (dispose)
            {
                try
                {
                    process.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }
            }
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

    internal static void TryDeleteFile(string? path)
    {
        if (!HasText(path))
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
        catch
        {
        }
    }

    private static ProcessStartInfo BuildStartInfo(
        string executable,
        string outputFile,
        string model,
        string effort,
        SpeedTierKind speedTier,
        bool allowWebSearch)
    {
        string? tier = speedTier switch
        {
            SpeedTierKind.Fast => "fast",
            SpeedTierKind.Priority => "priority",
            _ => null,
        };

        var si = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = ClaudeCliProtocol.Utf8NoBom,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetTempPath(),
        };

        si.Environment.Remove("ELECTRON_RUN_AS_NODE");
        if (!si.Environment.TryGetValue("CODEX_INTERNAL_ORIGINATOR_OVERRIDE", out string? originator) || !HasText(originator))
        {
            si.Environment["CODEX_INTERNAL_ORIGINATOR_OVERRIDE"] = "Unfold";
        }

        string ext = Path.GetExtension(executable);
        if (ext.Equals(".cmd", IgnoreCase) || ext.Equals(".bat", IgnoreCase))
        {
            si.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
            var sb = new StringBuilder("/d /s /c \"")
                .Append(QuoteCmdArgument(executable))
                .Append(allowWebSearch ? " --search" : string.Empty)
                .Append(" exec --ephemeral --skip-git-repo-check --sandbox read-only --json -o ")
                .Append(QuoteCmdArgument(outputFile))
                .Append(" -c ")
                .Append(QuoteCmdArgument($"model_reasoning_effort='{effort}'"))
                .Append(" -c ")
                .Append(QuoteCmdArgument("approval_policy='never'"));

            if (tier is not null)
            {
                sb.Append(" -c ").Append(QuoteCmdArgument($"service_tier='{tier}'"));
            }

            if (model.Length > 0)
            {
                sb.Append(" -m ").Append(QuoteCmdArgument(model));
            }

            si.Arguments = sb.Append(" -\"").ToString();
            return si;
        }

        si.FileName = executable;
        if (allowWebSearch)
        {
            si.ArgumentList.Add("--search");
        }

        foreach (string arg in new[]
        {
            "exec", "--ephemeral", "--skip-git-repo-check", "--sandbox", "read-only",
            "--json", "-o", outputFile, "-c", $"model_reasoning_effort=\"{effort}\"",
            "-c", "approval_policy=\"never\""
        })
        {
            si.ArgumentList.Add(arg);
        }

        if (tier is not null)
        {
            si.ArgumentList.Add("-c");
            si.ArgumentList.Add($"service_tier=\"{tier}\"");
        }

        if (model.Length > 0)
        {
            si.ArgumentList.Add("-m");
            si.ArgumentList.Add(model);
        }

        si.ArgumentList.Add("-");
        return si;
    }

    private static string BuildExitError(int exitCode, string stdout, string stderr)
    {
        string detail = HasText(stderr) ? stderr.Trim() : Truncate(stdout, MaxErrorDetailChars);
        string prefix = exitCode != 0
            ? $"Codex CLI exited with code {exitCode}"
            : "Codex CLI produced no output";
        return HasText(detail) ? $"{prefix}: {detail}" : prefix + ".";
    }

    private static void AppendLineIfPresent(StringBuilder sb, string label, string? value)
    {
        if (HasText(value))
        {
            sb.Append(label).Append(": ").AppendLine(value!.Trim());
        }
    }

    private static string Truncate(string? text, int maxLength)
    {
        if (!HasText(text))
        {
            return string.Empty;
        }

        string trimmed = text!.Trim();
        if (trimmed.Length <= maxLength)
        {
            return trimmed;
        }

        int cut = char.IsHighSurrogate(trimmed[maxLength - 1]) ? maxLength - 1 : maxLength;
        return trimmed[..cut] + "...";
    }

    private static string QuoteCmdArgument(string value) =>
        value.IndexOfAny(UnsafeCmdChars) >= 0
            ? throw new InvalidOperationException("Unsafe cmd.exe argument.")
            : "\"" + value + "\"";

    private static string SanitizeCmdPrompt(string value)
    {
        var sb = new StringBuilder(value.Length + 2).Append('"');
        foreach (char c in value.Replace('\r', ' ').Replace('\n', ' ').Replace('"', '\''))
        {
            if (c is not ('%' or '&' or '|' or '<' or '>' or '^' or '\0')) sb.Append(c);
        }

        return sb.Append('"').ToString();
    }

    private static bool HasText(string? value) => !string.IsNullOrWhiteSpace(value);
}
