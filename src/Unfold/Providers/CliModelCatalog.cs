using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Storage;

namespace Unfold.Providers;

internal sealed record CliModelCache(IReadOnlyList<string> ClaudeModels, IReadOnlyList<string> CodexModels);

internal static class CliModelCatalog
{
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(10);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly string CachePath = Path.Combine(JsonFileStore.AppDataDirectory, "cli-models.json");

    public static CliModelCache LoadCached()
    {
        CliModelCache loaded = JsonFileStore.LoadOrDefault(CachePath, static () => new CliModelCache([], []));
        return new CliModelCache(
            loaded.ClaudeModels ?? Array.Empty<string>(),
            loaded.CodexModels ?? Array.Empty<string>());
    }

    public static async Task<CliModelCache> RefreshAsync(CancellationToken cancellationToken)
    {
        CliModelCache current = LoadCached();
        Task<IReadOnlyList<string>?> claudeTask = FetchClaudeModelsAsync(cancellationToken);
        Task<IReadOnlyList<string>?> codexTask = FetchCodexModelsAsync(cancellationToken);
        await Task.WhenAll(claudeTask, codexTask).ConfigureAwait(false);

        IReadOnlyList<string>? claude = await claudeTask.ConfigureAwait(false);
        IReadOnlyList<string>? codex = await codexTask.ConfigureAwait(false);

        IReadOnlyList<string> nextClaude = claude is { Count: > 0 } ? claude : current.ClaudeModels;
        IReadOnlyList<string> nextCodex = codex is { Count: > 0 } ? codex : current.CodexModels;
        CliModelCache updated = new(nextClaude, nextCodex);

        if (claude is { Count: > 0 } || codex is { Count: > 0 })
        {
            try { JsonFileStore.SaveAtomic(CachePath, updated); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        return updated;
    }

    private static async Task<IReadOnlyList<string>?> FetchClaudeModelsAsync(CancellationToken cancellationToken)
    {
        string? exe = ClaudeCliProvider.ResolveExecutable();
        if (exe is null) return null;

        var startInfo = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = "-p --input-format stream-json --output-format stream-json --verbose --agent \"\" --no-session-persistence",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
        };
        ClaudeCliProtocol.RemoveInheritedSessionVariables(startInfo);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(FetchTimeout);
        using var process = new Process { StartInfo = startInfo };

        try
        {
            if (!process.Start()) return null;
            ChildProcessJob.TryAssign(process);
            _ = DrainAsync(process.StandardError);

            const string request = "{\"type\":\"control_request\",\"request_id\":\"init-1\",\"request\":{\"subtype\":\"initialize\"}}";
            await process.StandardInput.WriteLineAsync(request.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(timeoutCts.Token).ConfigureAwait(false);

            while (await process.StandardOutput.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (TryParseClaudeModels(line, out List<string>? models)) return models;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or Win32Exception or JsonException)
        {
        }
        finally
        {
            ClaudeCliProvider.KillProcessSafely(process);
        }

        return null;
    }

    private static async Task<IReadOnlyList<string>?> FetchCodexModelsAsync(CancellationToken cancellationToken)
    {
        string? exe = CliExecutableResolver.Resolve("codex", @"%APPDATA%\npm\codex.cmd", @"%APPDATA%\npm\codex.exe");
        if (exe is null) return null;

        var startInfo = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = "app-server",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
        };

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(FetchTimeout);
        using var process = new Process { StartInfo = startInfo };

        try
        {
            if (!process.Start()) return null;
            ChildProcessJob.TryAssign(process);
            _ = DrainAsync(process.StandardError);

            await process.StandardInput.WriteLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"unfold\",\"version\":\"1.0\"}}}".AsMemory(),
                timeoutCts.Token).ConfigureAwait(false);
            await process.StandardInput.WriteLineAsync(
                "{\"jsonrpc\":\"2.0\",\"method\":\"initialized\"}".AsMemory(),
                timeoutCts.Token).ConfigureAwait(false);
            await process.StandardInput.WriteLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"model/list\",\"params\":{}}".AsMemory(),
                timeoutCts.Token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(timeoutCts.Token).ConfigureAwait(false);

            while (await process.StandardOutput.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (TryParseCodexModels(line, out List<string>? models)) return models;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or Win32Exception or JsonException)
        {
        }
        finally
        {
            ClaudeCliProvider.KillProcessSafely(process);
        }

        return null;
    }

    private static bool TryParseClaudeModels(string line, out List<string>? models)
    {
        models = null;
        using JsonDocument doc = JsonDocument.Parse(line);
        JsonElement root = doc.RootElement;
        if (!root.TryGetProperty("type", out JsonElement typeEl) || typeEl.GetString() != "control_response")
            return false;

        if (!root.TryGetProperty("response", out JsonElement outer)
            || !outer.TryGetProperty("response", out JsonElement inner)
            || !inner.TryGetProperty("models", out JsonElement array)
            || array.ValueKind != JsonValueKind.Array)
            return true;

        models = [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement item in array.EnumerateArray())
        {
            string? id = TryGetString(item, "resolvedModel") ?? TryGetString(item, "value");
            if (!string.IsNullOrWhiteSpace(id) && seen.Add(id)) models.Add(id);
        }

        return true;
    }

    private static bool TryParseCodexModels(string line, out List<string>? models)
    {
        models = null;
        using JsonDocument doc = JsonDocument.Parse(line);
        JsonElement root = doc.RootElement;
        if (!root.TryGetProperty("id", out JsonElement idEl) || idEl.ValueKind != JsonValueKind.Number || idEl.GetInt32() != 2)
            return false;

        if (!root.TryGetProperty("result", out JsonElement result)
            || !result.TryGetProperty("data", out JsonElement array)
            || array.ValueKind != JsonValueKind.Array)
            return true;

        models = [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.TryGetProperty("hidden", out JsonElement hidden) && hidden.ValueKind == JsonValueKind.True)
                continue;

            string? id = TryGetString(item, "model") ?? TryGetString(item, "id");
            if (!string.IsNullOrWhiteSpace(id) && seen.Add(id)) models.Add(id);
        }

        return true;
    }

    private static string? TryGetString(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()?.Trim()
            : null;

    private static async Task DrainAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is not null) { }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { }
    }
}
