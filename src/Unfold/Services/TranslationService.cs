using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;

namespace Unfold.Services;

public sealed class TranslationService : IDisposable
{
    private const string AutoSourceLanguage = "Auto";
    private const string AutoSameAsTextLanguage = "Auto (same as text)";
    private const string MyMemoryEndpoint = "https://api.mymemory.translated.net/get";
    private const int MaxCacheEntries = 250;

    private readonly DebugLogStore _debugLogStore;
    private readonly HttpClient _httpClient = new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(10),
    };
    private readonly object _cacheLock = new object();
    private readonly Dictionary<string, LinkedListNode<(string Key, string Value)>> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, string Value)> _cacheOrder = new();
    private int _disposed;

    public TranslationService(DebugLogStore debugLogStore)
    {
        _debugLogStore = debugLogStore ?? throw new ArgumentNullException(nameof(debugLogStore));
    }

    public async Task<string> TranslateAsync(
        string text,
        string sourceLanguageName,
        string targetLanguageName,
        string termLabel,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(text);

        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        cancellationToken.ThrowIfCancellationRequested();

        string tgtIso = ProviderModelCatalog.GetIsoLanguageCode(targetLanguageName);
        string srcIso = ResolveSourceIso(sourceLanguageName, tgtIso);

        if (string.Equals(srcIso, tgtIso, StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        string label = string.IsNullOrWhiteSpace(termLabel) ? text : termLabel;
        string cacheKey = $"{srcIso}\0{tgtIso}\0{text}";

        if (TryGetCached(cacheKey, out string cached))
        {
            RecordDebug(
                label,
                srcIso,
                tgtIso,
                fromCache: true,
                succeeded: true,
                errorMessage: null,
                elapsedMs: 0,
                requestUrl: string.Empty,
                inputText: text,
                rawResponse: cached);
            return cached;
        }

        string requestUrl = $"{MyMemoryEndpoint}?q={Uri.EscapeDataString(text)}&langpair={Uri.EscapeDataString(srcIso)}|{Uri.EscapeDataString(tgtIso)}";
        long startTimestamp = Stopwatch.GetTimestamp();
        string rawBody = string.Empty;

        try
        {
            using HttpResponseMessage response = await _httpClient.GetAsync(requestUrl, cancellationToken).ConfigureAwait(false);
            rawBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"MyMemory HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
            }

            string translated = ParseTranslatedText(rawBody);
            SetCached(cacheKey, translated);

            long elapsedMs = (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            RecordDebug(
                label,
                srcIso,
                tgtIso,
                fromCache: false,
                succeeded: true,
                errorMessage: null,
                elapsedMs: elapsedMs,
                requestUrl: requestUrl,
                inputText: text,
                rawResponse: rawBody);

            return translated;
        }
        catch (Exception ex)
        {
            long elapsedMs = (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            RecordDebug(
                label,
                srcIso,
                tgtIso,
                fromCache: false,
                succeeded: false,
                errorMessage: ex.Message,
                elapsedMs: elapsedMs,
                requestUrl: requestUrl,
                inputText: text,
                rawResponse: rawBody);
            throw;
        }
    }

    public void ClearCache()
    {
        lock (_cacheLock)
        {
            _cache.Clear();
            _cacheOrder.Clear();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _httpClient.Dispose();
    }

    private bool TryGetCached(string key, out string value)
    {
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out LinkedListNode<(string Key, string Value)>? node))
            {
                _cacheOrder.Remove(node);
                _cacheOrder.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }

    private void SetCached(string key, string value)
    {
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out LinkedListNode<(string Key, string Value)>? existing))
            {
                existing.Value = (key, value);
                _cacheOrder.Remove(existing);
                _cacheOrder.AddFirst(existing);
                return;
            }

            if (_cache.Count >= MaxCacheEntries && _cacheOrder.Last is { } oldest)
            {
                _cacheOrder.RemoveLast();
                _cache.Remove(oldest.Value.Key);
            }

            var node = new LinkedListNode<(string Key, string Value)>((key, value));
            _cacheOrder.AddFirst(node);
            _cache[key] = node;
        }
    }

    private static string ResolveSourceIso(string sourceLanguageName, string tgtIso)
    {
        string trimmed = sourceLanguageName?.Trim() ?? string.Empty;
        if (trimmed.Length == 0
            || string.Equals(trimmed, AutoSourceLanguage, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, AutoSameAsTextLanguage, StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(tgtIso, "en", StringComparison.OrdinalIgnoreCase) ? "pt-BR" : "en";
        }

        return ProviderModelCatalog.GetIsoLanguageCode(trimmed);
    }

    private static string ParseTranslatedText(string rawBody)
    {
        using JsonDocument doc = JsonDocument.Parse(rawBody);
        JsonElement root = doc.RootElement;

        int responseStatus = 0;
        if (root.TryGetProperty("responseStatus", out JsonElement statusEl))
        {
            if (statusEl.ValueKind == JsonValueKind.Number && statusEl.TryGetInt32(out int numericStatus))
            {
                responseStatus = numericStatus;
            }
            else if (statusEl.ValueKind == JsonValueKind.String && int.TryParse(statusEl.GetString(), out int parsedStatus))
            {
                responseStatus = parsedStatus;
            }
        }

        if (responseStatus != 200)
        {
            string details = root.TryGetProperty("responseDetails", out JsonElement detailsEl)
                && detailsEl.ValueKind == JsonValueKind.String
                ? detailsEl.GetString() ?? string.Empty
                : string.Empty;

            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(details)
                    ? $"MyMemory returned status {responseStatus}."
                    : $"MyMemory returned status {responseStatus}: {details}");
        }

        if (!root.TryGetProperty("responseData", out JsonElement responseData)
            || responseData.ValueKind != JsonValueKind.Object
            || !responseData.TryGetProperty("translatedText", out JsonElement translatedEl)
            || translatedEl.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException("MyMemory response did not contain responseData.translatedText.");
        }

        string? rawTranslated = translatedEl.GetString();
        if (string.IsNullOrWhiteSpace(rawTranslated))
        {
            throw new InvalidOperationException("MyMemory returned an empty translation.");
        }

        return WebUtility.HtmlDecode(rawTranslated);
    }

    private void RecordDebug(
        string termLabel,
        string srcIso,
        string tgtIso,
        bool fromCache,
        bool succeeded,
        string? errorMessage,
        long elapsedMs,
        string requestUrl,
        string inputText,
        string rawResponse)
    {
        if (!_debugLogStore.IsEnabled)
        {
            _debugLogStore.RecordUsageOnly("Translation", TokenUsage.ZeroExact, fromCache: fromCache, succeeded: succeeded);
            return;
        }

        var record = new DebugRequestRecord(
            Id: Guid.NewGuid(),
            TimestampUtc: DateTimeOffset.UtcNow,
            Kind: "Translation",
            Term: termLabel,
            SourceApp: string.Empty,
            CaptureSource: string.Empty,
            Provider: "MyMemory",
            Model: $"{srcIso}->{tgtIso}",
            Effort: string.Empty,
            SpeedTier: string.Empty,
            FromCache: fromCache,
            Succeeded: succeeded,
            ErrorMessage: errorMessage,
            CaptureMs: 0,
            QueueWaitMs: 0,
            ProviderMs: elapsedMs,
            TotalMs: elapsedMs,
            InputTokens: 0,
            CacheReadTokens: 0,
            CacheWriteTokens: 0,
            OutputTokens: 0,
            CostUsd: null,
            HasExactUsage: true,
            SystemPrompt: requestUrl,
            UserPrompt: inputText,
            RawResponse: rawResponse);

        _debugLogStore.Record(record);
    }
}
