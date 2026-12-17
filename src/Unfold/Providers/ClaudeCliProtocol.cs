using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Unfold.Models;

namespace Unfold.Providers;

internal static class ClaudeCliProtocol
{
    internal const string FastModeSettingsJson = "{\"fastMode\":true}";
    internal static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly Regex ValidModelRegex = new("^[A-Za-z0-9._:/-]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly string[] StrippedEnvironmentVariables =
    [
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
    ];

    internal static void RemoveInheritedSessionVariables(ProcessStartInfo startInfo)
    {
        foreach (string name in StrippedEnvironmentVariables)
        {
            startInfo.Environment.Remove(name);
        }
    }

    internal static string NormalizeModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return string.Empty;
        string trimmed = model.Trim();
        if (!ValidModelRegex.IsMatch(trimmed))
        {
            throw new InvalidOperationException("Claude model name contains invalid characters.");
        }

        return trimmed;
    }

    internal static string NormalizeEffort(string? effort)
    {
        if (string.IsNullOrWhiteSpace(effort)) return "low";
        string normalized = effort.Trim().ToLowerInvariant();
        if (normalized == "minimal") return "low";

        return normalized switch
        {
            "low" or "medium" or "high" or "xhigh" or "max" => normalized,
            _ => throw new InvalidOperationException($"Invalid Claude effort level '{effort}'."),
        };
    }

    private readonly record struct CliLaunchOptions(string SystemPrompt, bool UseStreamJsonInput, bool AllowWebSearch, bool AllowWebFetch = false);

    internal static ProcessStartInfo BuildStartInfo(
        string executablePath,
        string model,
        string effort,
        SpeedTierKind speedTier,
        Func<string> ensureFastModeSettingsFile,
        bool allowWebSearch = false,
        bool allowWebFetch = false) =>
        BuildStartInfoCore(
            executablePath,
            model,
            effort,
            speedTier,
            ensureFastModeSettingsFile,
            new CliLaunchOptions(
                UnfoldPromptBuilder.BuildSystemPrompt(),
                UseStreamJsonInput: true,
                AllowWebSearch: allowWebSearch,
                AllowWebFetch: allowWebFetch));

    internal static ProcessStartInfo BuildOneShotWebSearchStartInfo(
        string executablePath,
        string model,
        string effort,
        SpeedTierKind speedTier,
        Func<string> ensureFastModeSettingsFile) =>
        BuildStartInfoCore(
            executablePath,
            model,
            effort,
            speedTier,
            ensureFastModeSettingsFile,
            new CliLaunchOptions(
                UnfoldPromptBuilder.BuildWebSearchSystemPrompt(),
                UseStreamJsonInput: false,
                AllowWebSearch: true));

    private static ProcessStartInfo BuildStartInfoCore(
        string executablePath,
        string model,
        string effort,
        SpeedTierKind speedTier,
        Func<string> ensureFastModeSettingsFile,
        CliLaunchOptions options)
    {
        bool fastMode = speedTier != SpeedTierKind.Default;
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

        // Strip host Electron/Claude session vars so nested launches do not conflict while keeping auth.
        RemoveInheritedSessionVariables(startInfo);
        startInfo.Environment["CLAUDE_CODE_ENTRYPOINT"] = "unfold";

        List<string> baseArgs = BuildBaseArguments(options, effort);

        if (IsBatchScript(executablePath))
        {
            ValidateCmdPath(executablePath, "executable path");

            string singleLinePrompt = options.SystemPrompt.Replace("\r\n", " ").Replace('\n', ' ');
            startInfo.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
            var sb = new StringBuilder();
            sb.Append("/d /s /c \"\"").Append(executablePath).Append('"');
            foreach (string arg in baseArgs)
            {
                sb.Append(' ').Append(arg.Length == 0 ? "\"\"" : arg);
            }

            sb.Append(" --system-prompt ").Append(QuoteCmdArgument(singleLinePrompt));
            if (fastMode)
            {
                string fastModeSettingsPath = ensureFastModeSettingsFile();
                ValidateCmdPath(fastModeSettingsPath, "settings path");
                sb.Append(" --settings \"").Append(fastModeSettingsPath).Append('"');
            }
            if (!string.IsNullOrEmpty(model)) sb.Append(" --model ").Append(QuoteCmdArgument(model));
            sb.Append('"');
            startInfo.Arguments = sb.ToString();
            return startInfo;
        }

        startInfo.FileName = executablePath;
        // Never pass --bare: it disables OAuth subscription authentication.
        foreach (string arg in baseArgs) startInfo.ArgumentList.Add(arg);
        startInfo.ArgumentList.Add("--system-prompt");
        startInfo.ArgumentList.Add(options.SystemPrompt);

        if (fastMode)
        {
            startInfo.ArgumentList.Add("--settings");
            startInfo.ArgumentList.Add(FastModeSettingsJson);
        }

        if (!string.IsNullOrEmpty(model))
        {
            startInfo.ArgumentList.Add("--model");
            startInfo.ArgumentList.Add(model);
        }

        return startInfo;
    }

    private static List<string> BuildBaseArguments(CliLaunchOptions options, string effort)
    {
        var args = new List<string>(20) { "-p" };
        if (options.UseStreamJsonInput)
        {
            args.Add("--input-format");
            args.Add("stream-json");
        }

        // Passing --agent "" blocks a user's default agent in ~/.claude/settings.json from injecting disallowedTools.
        args.AddRange([
            "--output-format", "stream-json",
            "--include-partial-messages", "--verbose",
            "--agent", string.Empty,
        ]);

        if (options.AllowWebSearch)
        {
            string tools = options.AllowWebFetch ? "WebSearch,WebFetch" : "WebSearch";
            args.AddRange(["--tools", tools, "--allowedTools", tools, "--permission-mode", "dontAsk"]);
        }
        else
        {
            args.AddRange(["--tools", string.Empty]);
        }

        args.AddRange(["--strict-mcp-config", "--no-session-persistence", "--effort", effort]);
        return args;
    }

    internal static string SerializeUserTurn(string userPrompt) =>
        JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = userPrompt } });

    internal static bool TryProcessStreamLine(
        string line,
        StringBuilder? streamBuffer,
        out bool deltaAppended,
        out bool toolUseStarted,
        out string? resultText,
        out bool isError,
        out TokenUsage? usage)
    {
        deltaAppended = false;
        toolUseStarted = false;
        resultText = null;
        isError = false;
        usage = null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !TryGetString(root, "type", out string? type))
            {
                return false;
            }

            if (string.Equals(type, "result", StringComparison.Ordinal))
            {
                isError = root.TryGetProperty("is_error", out JsonElement errFlag) && errFlag.ValueKind == JsonValueKind.True;
                if (!TryGetString(root, "result", out resultText) && isError)
                {
                    TryGetString(root, "error", out resultText);
                }

                usage = ParseUsage(root);
                return true;
            }

            if (string.Equals(type, "stream_event", StringComparison.Ordinal) &&
                root.TryGetProperty("event", out JsonElement ev) && ev.ValueKind == JsonValueKind.Object &&
                TryGetString(ev, "type", out string? evType))
            {
                switch (evType)
                {
                    case "message_start":
                        streamBuffer?.Clear();
                        break;

                    case "content_block_start":
                        if (ev.TryGetProperty("content_block", out JsonElement block) &&
                            block.ValueKind == JsonValueKind.Object &&
                            TryGetString(block, "type", out string? blockType) &&
                            string.Equals(blockType, "tool_use", StringComparison.Ordinal))
                        {
                            streamBuffer?.Clear();
                            toolUseStarted = true;
                        }
                        break;

                    case "content_block_delta":
                        if (streamBuffer is not null &&
                            ev.TryGetProperty("delta", out JsonElement delta) &&
                            delta.ValueKind == JsonValueKind.Object &&
                            TryGetString(delta, "type", out string? deltaType) &&
                            string.Equals(deltaType, "text_delta", StringComparison.Ordinal) &&
                            TryGetString(delta, "text", out string? chunk) &&
                            !string.IsNullOrEmpty(chunk))
                        {
                            streamBuffer.Append(chunk);
                            deltaAppended = true;
                        }
                        break;
                }
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static TokenUsage? ParseUsage(JsonElement root)
    {
        if (root.TryGetProperty("model_usage_since_last_result", out JsonElement modelUsage) &&
            modelUsage.ValueKind == JsonValueKind.Object)
        {
            long uncachedInput = 0;
            long cacheRead = 0;
            long cacheWrite = 0;
            long output = 0;
            double costSum = 0;
            bool hasEntries = false;
            bool hasCost = false;

            foreach (JsonProperty entry in modelUsage.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object) continue;

                hasEntries = true;
                uncachedInput += ReadNonNegativeInt(entry.Value, "inputTokens");
                cacheRead += ReadNonNegativeInt(entry.Value, "cacheReadInputTokens");
                cacheWrite += ReadNonNegativeInt(entry.Value, "cacheCreationInputTokens");
                output += ReadNonNegativeInt(entry.Value, "outputTokens");

                if (TryReadNonNegativeDouble(entry.Value, "costUSD", out double entryCost))
                {
                    costSum += entryCost;
                    hasCost = true;
                }
            }

            if (hasEntries)
            {
                double? costUsd = hasCost && double.IsFinite(costSum) && costSum >= 0 ? costSum : null;
                return new TokenUsage(
                    InputTokens: ClampToInt(uncachedInput + cacheRead + cacheWrite),
                    CacheReadTokens: ClampToInt(cacheRead),
                    CacheWriteTokens: ClampToInt(cacheWrite),
                    OutputTokens: ClampToInt(output),
                    CostUsd: costUsd,
                    IsExact: true);
            }
        }

        if (root.TryGetProperty("usage", out JsonElement usageObj) &&
            usageObj.ValueKind == JsonValueKind.Object)
        {
            long uncachedInput = ReadNonNegativeInt(usageObj, "input_tokens");
            long cacheRead = ReadNonNegativeInt(usageObj, "cache_read_input_tokens");
            long cacheWrite = ReadNonNegativeInt(usageObj, "cache_creation_input_tokens");
            long output = ReadNonNegativeInt(usageObj, "output_tokens");
            double? costUsd = TryReadNonNegativeDouble(root, "total_cost_usd", out double totalCost) ? totalCost : null;

            return new TokenUsage(
                InputTokens: ClampToInt(uncachedInput + cacheRead + cacheWrite),
                CacheReadTokens: ClampToInt(cacheRead),
                CacheWriteTokens: ClampToInt(cacheWrite),
                OutputTokens: ClampToInt(output),
                CostUsd: costUsd,
                IsExact: true);
        }

        return null;
    }

    private static int ReadNonNegativeInt(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement el) || el.ValueKind != JsonValueKind.Number)
        {
            return 0;
        }

        if (el.TryGetInt32(out int i32))
        {
            return Math.Max(0, i32);
        }

        if (el.TryGetInt64(out long i64))
        {
            return ClampToInt(i64);
        }

        if (el.TryGetDouble(out double d) && double.IsFinite(d))
        {
            if (d <= 0) return 0;
            return d >= int.MaxValue ? int.MaxValue : (int)d;
        }

        return 0;
    }

    private static int ClampToInt(long value)
    {
        if (value <= 0) return 0;
        return value >= int.MaxValue ? int.MaxValue : (int)value;
    }

    private static bool TryReadNonNegativeDouble(JsonElement obj, string name, out double value)
    {
        if (obj.TryGetProperty(name, out JsonElement el) &&
            el.ValueKind == JsonValueKind.Number &&
            el.TryGetDouble(out double parsed) &&
            double.IsFinite(parsed) &&
            parsed >= 0)
        {
            value = parsed;
            return true;
        }

        value = 0;
        return false;
    }

    private static bool TryGetString(JsonElement obj, string name, out string? value)
    {
        if (obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String)
        {
            value = el.GetString();
            return true;
        }

        value = null;
        return false;
    }

    private static bool IsBatchScript(string path)
    {
        string ext = Path.GetExtension(path);
        return string.Equals(ext, ".cmd", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ext, ".bat", StringComparison.OrdinalIgnoreCase);
    }

    private static void ValidateCmdPath(string path, string label)
    {
        if (path.AsSpan().IndexOfAny("\"%\r\n\0&|<>^") >= 0)
        {
            throw new InvalidOperationException($"Claude CLI {label} contains unsafe shell characters.");
        }
    }

    private static string QuoteCmdArgument(string value)
    {
        string sanitized = value.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Replace('"', '\'');
        var sb = new StringBuilder(sanitized.Length + 2);
        sb.Append('"');
        foreach (char c in sanitized)
        {
            if (c is not ('%' or '&' or '|' or '<' or '>' or '^' or '\0')) sb.Append(c);
        }

        sb.Append('"');
        return sb.ToString();
    }
}
