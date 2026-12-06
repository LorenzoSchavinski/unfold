using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;

namespace Unfold.Providers;

internal static class LocalAiServerProcessHelper
{
    private const int MaxStderrLines = 30;
    private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan HealthProbeTimeout = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan FirstLineReadTimeout = TimeSpan.FromSeconds(90);
    internal static readonly TimeSpan NextLineReadTimeout = TimeSpan.FromSeconds(30);

    internal static int ReserveEphemeralPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal static string GenerateApiKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    internal static (Process Process, Queue<string> Stderr, object StderrLock) StartServerProcess(
        string executablePath,
        string workingDirectory,
        string modelPath,
        int port,
        bool useGpu,
        string apiKey)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.Environment["LLAMA_API_KEY"] = apiKey;

        string[] args =
        [
            "-m", modelPath,
            "--host", "127.0.0.1",
            "--port", port.ToString(CultureInfo.InvariantCulture),
            "-c", "4096",
            "-ngl", useGpu ? "99" : "0",
            "--no-webui",
        ];
        foreach (string arg in args) startInfo.ArgumentList.Add(arg);

        var stderr = new Queue<string>(MaxStderrLines);
        var stderrLock = new object();
        var process = new Process { StartInfo = startInfo };
        process.OutputDataReceived += static (_, _) => { };
        process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            lock (stderrLock)
            {
                if (stderr.Count >= MaxStderrLines) stderr.Dequeue();
                stderr.Enqueue(e.Data.Trim());
            }
        };

        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("Failed to start llama-server.exe.");
        }

        ChildProcessJob.TryAssign(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return (process, stderr, stderrLock);
    }

    internal static async Task WaitForHealthAsync(
        HttpClient httpClient,
        Process process,
        int port,
        string apiKey,
        Queue<string> stderr,
        object stderrLock,
        CancellationToken ct)
    {
        StartupExitException ExitError() =>
            new(process.ExitCode, $"llama-server exited during startup (code {process.ExitCode}). {FormatStderr(stderr, stderrLock)}");

        string healthUrl = $"http://127.0.0.1:{port}/health";
        var deadline = Stopwatch.StartNew();

        while (deadline.Elapsed < HealthTimeout)
        {
            ct.ThrowIfCancellationRequested();
            if (process.HasExited) throw ExitError();

            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(HealthProbeTimeout);
                using var request = new HttpRequestMessage(HttpMethod.Get, healthUrl);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                using HttpResponseMessage response = await httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, probeCts.Token)
                    .ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.OK) return;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (HttpRequestException) { }

            await Task.Delay(150, ct).ConfigureAwait(false);
        }

        if (process.HasExited) throw ExitError();
        throw new TimeoutException($"llama-server did not become healthy within {(int)HealthTimeout.TotalSeconds}s. {FormatStderr(stderr, stderrLock)}");
    }

    internal static bool IsPortBindFailure(StartupExitException ex)
    {
        string msg = ex.Message;
        return msg.Contains("bind", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("address already in use", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("10048", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("EADDRINUSE", StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task<(string Content, TokenUsage? Usage)> SendChatCompletionAsync(
        HttpClient httpClient,
        int port,
        string apiKey,
        string systemPrompt,
        IReadOnlyList<DeepChatTurn> turns,
        bool jsonObjectMode,
        double temperature,
        int maxTokens,
        Action<string>? onDelta,
        CancellationToken ct,
        double topP = 0.9,
        double repeatPenalty = 1.05,
        double presencePenalty = 0.0)
    {
        string json = BuildPayloadJson(systemPrompt, turns, jsonObjectMode, temperature, maxTokens, topP, repeatPenalty, presencePenalty);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/v1/chat/completions")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        HttpResponseMessage response;
        using (var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            headerCts.CancelAfter(FirstLineReadTimeout);
            try
            {
                response = await httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Local AI server did not respond within {(int)FirstLineReadTimeout.TotalSeconds}s.");
            }
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                string body = string.Empty;
                try { body = (await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim(); } catch { }
                string detail = body.Length == 0 ? (response.ReasonPhrase ?? "No response body.") : (body.Length > 500 ? body[..500] : body);
                throw new HttpRequestException($"Local AI server returned HTTP {(int)response.StatusCode}: {detail}", null, response.StatusCode);
            }

            return await ReadSseAsync(response, onDelta, ct).ConfigureAwait(false);
        }
    }

    internal static string BuildPayloadJson(
        string systemPrompt,
        IReadOnlyList<DeepChatTurn> turns,
        bool jsonObjectMode,
        double temperature,
        int maxTokens,
        double topP = 0.9,
        double repeatPenalty = 1.05,
        double presencePenalty = 0.0)
    {
        var messages = new List<object>(turns.Count + 1) { new { role = "system", content = systemPrompt ?? string.Empty } };
        for (int i = 0; i < turns.Count; i++)
            messages.Add(new { role = turns[i].IsUser ? "user" : "assistant", content = turns[i].Text ?? string.Empty });

        var body = new Dictionary<string, object>(9)
        {
            ["messages"] = messages,
            ["stream"] = true,
            ["stream_options"] = new { include_usage = true },
            ["temperature"] = temperature,
            ["max_tokens"] = maxTokens,
        };
        if (topP > 0) body["top_p"] = topP;
        if (repeatPenalty > 0) body["repeat_penalty"] = repeatPenalty;
        if (presencePenalty > 0) body["presence_penalty"] = presencePenalty;
        if (jsonObjectMode) body["response_format"] = new { type = "json_object" };
        return JsonSerializer.Serialize(body);
    }

    internal static async Task<(string Content, TokenUsage? Usage)> ReadSseAsync(
        HttpResponseMessage response,
        Action<string>? onDelta,
        CancellationToken ct)
    {
        var content = new StringBuilder(512);
        TokenUsage? usage = null;

        await using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        bool receivedFirstLine = false;
        while (true)
        {
            TimeSpan timeout = receivedFirstLine ? NextLineReadTimeout : FirstLineReadTimeout;
            string? line;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                readCts.CancelAfter(timeout);
                try
                {
                    line = await reader.ReadLineAsync(readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"Local AI server stream timed out after {(int)timeout.TotalSeconds}s without data.");
                }
            }

            if (line is null) break;
            receivedFirstLine = true;
            if (line.Length == 0 || !line.StartsWith("data:", StringComparison.Ordinal)) continue;

            ReadOnlySpan<char> data = line.AsSpan(5).Trim();
            if (data.IsEmpty) continue;
            if (data.Equals("[DONE]", StringComparison.Ordinal)) break;

            ParseSseChunk(data.ToString(), content, onDelta, ref usage);
        }

        return (content.ToString(), usage);
    }

    internal static void ParseSseChunk(string json, StringBuilder content, Action<string>? onDelta, ref TokenUsage? usage)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return;
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            if (root.TryGetProperty("choices", out JsonElement choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 &&
                choices[0].ValueKind == JsonValueKind.Object && choices[0].TryGetProperty("delta", out JsonElement delta) && delta.ValueKind == JsonValueKind.Object &&
                delta.TryGetProperty("content", out JsonElement contentProp) && contentProp.ValueKind == JsonValueKind.String)
            {
                string? piece = contentProp.GetString();
                if (!string.IsNullOrEmpty(piece))
                {
                    content.Append(piece);
                    onDelta?.Invoke(piece);
                }
            }

            if (root.TryGetProperty("usage", out JsonElement u) && u.ValueKind == JsonValueKind.Object)
            {
                int cached = u.TryGetProperty("prompt_tokens_details", out JsonElement d) && d.ValueKind == JsonValueKind.Object ? ReadInt(d, "cached_tokens") : 0;
                usage = new TokenUsage(ReadInt(u, "prompt_tokens"), cached, 0, ReadInt(u, "completion_tokens"), 0.0, IsExact: true);
            }
        }
    }

    internal static bool IsAlive(Process? process)
    {
        if (process is null) return false;
        try { return !process.HasExited; }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException) { return false; }
    }

    internal static void KillAndDispose(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3000);
            }
        }
        catch (Exception ex) when (ex is AggregateException
            or NotSupportedException
            or ObjectDisposedException
            or InvalidOperationException
            or Win32Exception)
        {
        }
        finally
        {
            try { process.Dispose(); }
            catch (ObjectDisposedException) { }
        }
    }

    private static string FormatStderr(Queue<string> lines, object gate)
    {
        lock (gate) return lines.Count == 0 ? "No stderr output captured." : "Recent stderr: " + string.Join(" | ", lines);
    }

    private static int ReadInt(JsonElement el, string name) =>
        el.TryGetProperty(name, out JsonElement p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v) ? v : 0;

    internal sealed class StartupExitException(int exitCode, string message) : InvalidOperationException(message)
    {
        public int ExitCode { get; } = exitCode;
    }
}
