using System;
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

    internal static ProcessStartInfo BuildStartInfo(
        string executablePath,
        string model,
        string effort,
        SpeedTierKind speedTier,
        Func<string> ensureFastModeSettingsFile)
    {
        string systemPrompt = UnfoldPromptBuilder.BuildSystemPrompt();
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
        foreach (string name in StrippedEnvironmentVariables)
        {
            startInfo.Environment.Remove(name);
        }

        startInfo.Environment["CLAUDE_CODE_ENTRYPOINT"] = "unfold";

        if (IsBatchScript(executablePath))
        {
            ValidateCmdPath(executablePath, "executable path");

            string singleLinePrompt = systemPrompt.Replace("\r\n", " ").Replace('\n', ' ');
            startInfo.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
            var sb = new StringBuilder();
            sb.Append("/d /s /c \"\"")
                .Append(executablePath)
                .Append("\" -p --input-format stream-json --output-format stream-json --include-partial-messages --verbose --tools \"\" --strict-mcp-config --no-session-persistence --effort ")
                .Append(effort)
                .Append(" --system-prompt ")
                .Append(QuoteCmdArgument(singleLinePrompt));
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
        string[] baseArgs =
        [
            "-p", "--input-format", "stream-json", "--output-format", "stream-json",
            "--include-partial-messages", "--verbose", "--tools", string.Empty,
            "--strict-mcp-config", "--no-session-persistence", "--effort", effort,
            "--system-prompt", systemPrompt,
        ];
        foreach (string arg in baseArgs) startInfo.ArgumentList.Add(arg);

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

    internal static string SerializeUserTurn(string userPrompt) =>
        JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = userPrompt } });

    internal static bool TryProcessStreamLine(
        string line,
        StringBuilder? streamBuffer,
        out bool deltaAppended,
        out string? resultText,
        out bool isError)
    {
        deltaAppended = false;
        resultText = null;
        isError = false;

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

                return true;
            }

            if (streamBuffer is not null &&
                string.Equals(type, "stream_event", StringComparison.Ordinal) &&
                root.TryGetProperty("event", out JsonElement ev) && ev.ValueKind == JsonValueKind.Object &&
                TryGetString(ev, "type", out string? evType) && string.Equals(evType, "content_block_delta", StringComparison.Ordinal) &&
                ev.TryGetProperty("delta", out JsonElement delta) && delta.ValueKind == JsonValueKind.Object &&
                TryGetString(delta, "type", out string? deltaType) && string.Equals(deltaType, "text_delta", StringComparison.Ordinal) &&
                TryGetString(delta, "text", out string? chunk) && !string.IsNullOrEmpty(chunk))
            {
                streamBuffer.Append(chunk);
                deltaAppended = true;
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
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
