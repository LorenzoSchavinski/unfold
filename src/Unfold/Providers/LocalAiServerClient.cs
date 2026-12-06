using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;

namespace Unfold.Providers;

public sealed class LocalAiServerClient : IDisposable
{
    private const int DefaultIdleMinutes = 30;
    private const int MaxStderrLines = 30;

    private readonly LocalAiRuntimeManager _runtime;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _lock = new();
    private readonly HttpClient _httpClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Timer _idleTimer;

    private Process? _process;
    private CancellationTokenSource? _startupCts;
    private int _port;
    private string? _modelPath;
    private bool _useGpu;
    private long _lastActivityUtcTicks;
    private int _idleMinutes = DefaultIdleMinutes;
    private int _activeRequests;
    private int _disposed;

    public event Action? StateChanged;

    public bool IsRunning { get { lock (_lock) return IsAlive(_process); } }
    public string? LoadedModelPath { get { lock (_lock) return IsAlive(_process) ? _modelPath : null; } }
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public LocalAiServerClient(LocalAiRuntimeManager runtimeManager)
    {
        _runtime = runtimeManager ?? throw new ArgumentNullException(nameof(runtimeManager));
        var interval = TimeSpan.FromSeconds(60);
        _idleTimer = new Timer(OnIdleTimerTick, null, interval, interval);
    }

    public async Task WarmUpAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        UpdateIdleMinutes(settings);

        if (!_runtime.IsRuntimeInstalled(out bool usingVulkanGpu) || !_runtime.IsModelInstalled(settings))
            return;

        string? modelPath = _runtime.ResolveModelPath(settings);
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
            return;

        await EnsureRunningAsync(modelPath, settings.LocalAiPreferGpu && usingVulkanGpu, settings, cancellationToken).ConfigureAwait(false);
    }

    public async Task<(string Content, TokenUsage? Usage)> StreamChatCompletionAsync(
        string systemPrompt,
        IReadOnlyList<DeepChatTurn> turns,
        AppSettings settings,
        bool jsonObjectMode,
        double temperature,
        int maxTokens,
        Action<string>? onDelta,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(turns);
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        if (!_runtime.IsRuntimeInstalled(out bool usingVulkanGpu))
            throw new InvalidOperationException("Local AI runtime is not installed.");
        if (!_runtime.IsModelInstalled(settings))
            throw new InvalidOperationException("Local AI model is not installed.");

        string? modelPath = _runtime.ResolveModelPath(settings);
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
            throw new FileNotFoundException("Local AI model file was not found.", modelPath);

        Interlocked.Increment(ref _activeRequests);
        try
        {
            int port = await EnsureRunningAsync(modelPath, settings.LocalAiPreferGpu && usingVulkanGpu, settings, cancellationToken).ConfigureAwait(false);
            string json = BuildPayloadJson(systemPrompt, turns, jsonObjectMode, temperature, maxTokens);

            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/v1/chat/completions")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };

            using HttpResponseMessage response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                string body = string.Empty;
                try { body = (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)).Trim(); } catch { }
                string detail = body.Length == 0 ? (response.ReasonPhrase ?? "No response body.") : (body.Length > 500 ? body[..500] : body);
                throw new HttpRequestException($"Local AI server returned HTTP {(int)response.StatusCode}: {detail}", null, response.StatusCode);
            }

            (string content, TokenUsage? usage) = await ReadSseAsync(response, onDelta, cancellationToken).ConfigureAwait(false);
            TouchActivity();
            return (content, usage);
        }
        finally
        {
            Interlocked.Decrement(ref _activeRequests);
        }
    }

    public void UnloadNow()
    {
        if (UnloadCore()) StateChanged?.Invoke();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _idleTimer.Dispose();
        UnloadCore();
        _httpClient.Dispose();
        _lifecycleGate.Dispose();
    }

    private async Task<int> EnsureRunningAsync(string modelPath, bool desiredUseGpu, AppSettings settings, CancellationToken ct)
    {
        bool notifyStateChanged = false;
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            UpdateIdleMinutes(settings);
            TouchActivity();

            lock (_lock)
            {
                if (IsAlive(_process) &&
                    _port > 0 &&
                    string.Equals(_modelPath, modelPath, StringComparison.OrdinalIgnoreCase) &&
                    _useGpu == desiredUseGpu)
                {
                    return _port;
                }
            }

            bool stoppedPrevious = UnloadCore();
            try
            {
                (Process process, int port) = await StartWithFallbackAsync(modelPath, desiredUseGpu, ct).ConfigureAwait(false);
                lock (_lock)
                {
                    if (IsDisposed)
                    {
                        KillAndDispose(process);
                        throw new ObjectDisposedException(nameof(LocalAiServerClient));
                    }

                    _process = process;
                    _port = port;
                    _modelPath = modelPath;
                    _useGpu = desiredUseGpu;
                }

                TouchActivity();
                notifyStateChanged = true;
                return port;
            }
            catch
            {
                if (stoppedPrevious) notifyStateChanged = true;
                throw;
            }
        }
        finally
        {
            try { _lifecycleGate.Release(); } catch (ObjectDisposedException) { }
            if (notifyStateChanged && !IsDisposed) StateChanged?.Invoke();
        }
    }

    private async Task<(Process Process, int Port)> StartWithFallbackAsync(string modelPath, bool useGpu, CancellationToken ct)
    {
        try
        {
            return await StartAndWaitHealthyAsync(modelPath, useGpu, ct).ConfigureAwait(false);
        }
        catch (StartupExitException ex) when (useGpu && ex.ExitCode != 0 && !ct.IsCancellationRequested)
        {
            return await StartAndWaitHealthyAsync(modelPath, useGpu: false, ct).ConfigureAwait(false);
        }
    }

    private async Task<(Process Process, int Port)> StartAndWaitHealthyAsync(string modelPath, bool useGpu, CancellationToken ct)
    {
        string exe = _runtime.ServerExecutablePath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            throw new FileNotFoundException("llama-server.exe was not found.", exe);

        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = _runtime.RuntimeDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        string[] args = ["-m", modelPath, "--host", "127.0.0.1", "--port", port.ToString(CultureInfo.InvariantCulture), "-c", "4096", "-ngl", useGpu ? "99" : "0", "--no-webui"];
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

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var startupCts = new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, startupCts.Token);
        lock (_lock) _startupCts = startupCts;

        try
        {
            await WaitForHealthAsync(process, port, stderr, stderrLock, linkedCts.Token).ConfigureAwait(false);
            return (process, port);
        }
        catch
        {
            KillAndDispose(process);
            throw;
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_startupCts, startupCts)) _startupCts = null;
            }
        }
    }

    private async Task WaitForHealthAsync(Process process, int port, Queue<string> stderr, object stderrLock, CancellationToken ct)
    {
        StartupExitException ExitError() => new(process.ExitCode, $"llama-server exited during startup (code {process.ExitCode}). {FormatStderr(stderr, stderrLock)}");

        string healthUrl = $"http://127.0.0.1:{port}/health";
        var timeout = TimeSpan.FromSeconds(45);
        var deadline = Stopwatch.StartNew();

        while (deadline.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            if (process.HasExited) throw ExitError();

            try
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromSeconds(2));
                using HttpResponseMessage response = await _httpClient
                    .GetAsync(healthUrl, HttpCompletionOption.ResponseHeadersRead, probeCts.Token)
                    .ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.OK) return;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (HttpRequestException) { }

            await Task.Delay(150, ct).ConfigureAwait(false);
        }

        if (process.HasExited) throw ExitError();
        throw new TimeoutException($"llama-server did not become healthy within 45s. {FormatStderr(stderr, stderrLock)}");
    }

    private static string BuildPayloadJson(string systemPrompt, IReadOnlyList<DeepChatTurn> turns, bool jsonObjectMode, double temperature, int maxTokens)
    {
        var messages = new List<object>(turns.Count + 1) { new { role = "system", content = systemPrompt ?? string.Empty } };
        for (int i = 0; i < turns.Count; i++)
            messages.Add(new { role = turns[i].IsUser ? "user" : "assistant", content = turns[i].Text ?? string.Empty });

        var body = new Dictionary<string, object>(6)
        {
            ["messages"] = messages,
            ["stream"] = true,
            ["stream_options"] = new { include_usage = true },
            ["temperature"] = temperature,
            ["max_tokens"] = maxTokens,
        };
        if (jsonObjectMode) body["response_format"] = new { type = "json_object" };
        return JsonSerializer.Serialize(body);
    }

    private static async Task<(string Content, TokenUsage? Usage)> ReadSseAsync(HttpResponseMessage response, Action<string>? onDelta, CancellationToken ct)
    {
        var content = new StringBuilder(512);
        TokenUsage? usage = null;

        await using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (true)
        {
            string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) break;
            if (line.Length == 0 || !line.StartsWith("data:", StringComparison.Ordinal)) continue;

            ReadOnlySpan<char> data = line.AsSpan(5).Trim();
            if (data.IsEmpty) continue;
            if (data.Equals("[DONE]", StringComparison.Ordinal)) break;

            ParseSseChunk(data.ToString(), content, onDelta, ref usage);
        }

        return (content.ToString(), usage);
    }

    private static void ParseSseChunk(string json, StringBuilder content, Action<string>? onDelta, ref TokenUsage? usage)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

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

    private static int ReadInt(JsonElement el, string name) =>
        el.TryGetProperty(name, out JsonElement p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v) ? v : 0;

    private void OnIdleTimerTick(object? state)
    {
        if (IsDisposed || Volatile.Read(ref _activeRequests) > 0 || !IsRunning) return;

        try { if (!_lifecycleGate.Wait(0)) return; }
        catch (ObjectDisposedException) { return; }

        (Process?, CancellationTokenSource?) d = default;
        try
        {
            // Recheck under gate + lock to close TOCTOU.
            lock (_lock)
            {
                long t = Interlocked.Read(ref _lastActivityUtcTicks);
                if (!IsDisposed && Volatile.Read(ref _activeRequests) == 0 && IsAlive(_process) &&
                    t > 0 && DateTimeOffset.UtcNow.UtcTicks - t >= Volatile.Read(ref _idleMinutes) * TimeSpan.TicksPerMinute)
                    d = DetachLocked();
            }

            if (!StopDetached(d)) return;
        }
        finally { try { _lifecycleGate.Release(); } catch (ObjectDisposedException) { } }

        if (!IsDisposed) StateChanged?.Invoke();
    }

    private bool UnloadCore()
    {
        (Process?, CancellationTokenSource?) d;
        lock (_lock) d = DetachLocked();
        return StopDetached(d);
    }

    private (Process?, CancellationTokenSource?) DetachLocked()
    {
        var d = (_process, _startupCts);
        (_process, _startupCts, _port, _modelPath, _useGpu) = (null, null, 0, null, false);
        return d;
    }

    private static bool StopDetached((Process? Proc, CancellationTokenSource? Cts) d)
    {
        if (d.Cts is not null) try { d.Cts.Cancel(); } catch (ObjectDisposedException) { }
        if (d.Proc is null) return false;
        KillAndDispose(d.Proc);
        return true;
    }

    private void UpdateIdleMinutes(AppSettings settings) =>
        Volatile.Write(ref _idleMinutes, settings.LocalAiIdleUnloadMinutes <= 0 ? DefaultIdleMinutes : settings.LocalAiIdleUnloadMinutes);

    private void TouchActivity() =>
        Interlocked.Exchange(ref _lastActivityUtcTicks, DateTimeOffset.UtcNow.UtcTicks);

    private static string FormatStderr(Queue<string> lines, object gate)
    {
        lock (gate) return lines.Count == 0 ? "No stderr output captured." : "Recent stderr: " + string.Join(" | ", lines);
    }

    private static bool IsAlive(Process? process)
    {
        if (process is null) return false;
        try { return !process.HasExited; }
        catch (InvalidOperationException) { return false; }
        catch (Win32Exception) { return false; }
    }

    private static void KillAndDispose(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3000);
            }
        }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
        finally { process.Dispose(); }
    }

    private sealed class StartupExitException(int exitCode, string message) : InvalidOperationException(message)
    {
        public int ExitCode { get; } = exitCode;
    }
}
