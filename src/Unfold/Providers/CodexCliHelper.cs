using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Unfold.Models;

namespace Unfold.Providers;

internal static class CodexCliHelper
{
    internal static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly Regex ValidModelRegex =
        new("^[A-Za-z0-9._:/-]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly char[] UnsafeCmdCharacters =
        ['"', '%', '\r', '\n', '\0', '&', '|', '<', '>', '^'];

    internal static string NormalizeModel(string? model)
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

    internal static string NormalizeEffort(string? effort)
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

    internal static ProcessStartInfo BuildStartInfo(
        string executablePath,
        string schemaPath,
        string outputFile,
        string model,
        string effort,
        SpeedTierKind speedTier,
        bool useWebSearch = false)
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
                .Append(QuoteCmdArgument(executablePath));

            if (useWebSearch)
            {
                sb.Append(" --search");
            }

            sb.Append(" exec --json --ephemeral --skip-git-repo-check --sandbox read-only --output-schema ")
                .Append(QuoteCmdArgument(schemaPath))
                .Append(" -o ")
                .Append(QuoteCmdArgument(outputFile))
                .Append(" -c ")
                .Append(QuoteCmdArgument($"model_reasoning_effort='{effort}'"))
                .Append(" -c ")
                .Append(QuoteCmdArgument("approval_policy='never'"));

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
        if (useWebSearch)
        {
            startInfo.ArgumentList.Add("--search");
        }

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
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("approval_policy=\"never\"");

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

    internal static string ResolveErrorDetail(string stderr, string stdout)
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

    private static string? ResolveServiceTierValue(SpeedTierKind speedTier)
    {
        return speedTier switch
        {
            SpeedTierKind.Fast => "fast",
            SpeedTierKind.Priority => "priority",
            _ => null,
        };
    }

    private static bool IsBatchScript(string path)
    {
        string ext = Path.GetExtension(path);
        return string.Equals(ext, ".cmd", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ext, ".bat", StringComparison.OrdinalIgnoreCase);
    }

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
}
