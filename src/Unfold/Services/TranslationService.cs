using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;
using Unfold.Providers;
using Unfold.Storage;

namespace Unfold.Services;

public sealed class TranslationService : IDisposable
{
    private const string AutoSourceLanguage = "Auto";
    private const string AutoSameAsTextLanguage = "Auto (same as text)";
    private const string MyMemoryEndpoint = "https://api.mymemory.translated.net/get";
    private const string MyMemoryProvider = "MyMemory";
    private const string MyMemoryAutoDetectIso = "autodetect";
    private const string LocalAiProvider = "Local Mini AI";
    private const int MaxCacheEntries = 250;
    private const double LocalAiTemperature = 0.1;
    private const int LocalAiMaxTokens = 256;

    private static readonly (char Open, char Close)[] WrappingQuotePairs = [('"', '"'), ('\'', '\''), ('“', '”'), ('「', '」'), ('『', '』')];

    private readonly DebugLogStore _debugLogStore;
    private readonly SettingsStore? _settingsStore;
    private readonly LocalAiRuntimeManager? _localAiRuntimeManager;
    private readonly LocalAiServerClient? _localAiServerClient;
    private readonly HttpClient _httpClient = new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(10),
    };
    private readonly object _cacheLock = new object();
    private readonly Dictionary<string, LinkedListNode<(string Key, CachedTranslation Value)>> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, CachedTranslation Value)> _cacheOrder = new();
    private int _disposed;

    public TranslationService(
        DebugLogStore debugLogStore,
        SettingsStore? settingsStore = null,
        LocalAiRuntimeManager? localAiRuntimeManager = null,
        LocalAiServerClient? localAiServerClient = null)
    {
        _debugLogStore = debugLogStore ?? throw new ArgumentNullException(nameof(debugLogStore));
        _settingsStore = settingsStore;
        _localAiRuntimeManager = localAiRuntimeManager;
        _localAiServerClient = localAiServerClient;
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
        string? knownSrcIso = ResolveSourceIso(sourceLanguageName, text);

        // Only a known source can prove the text is already in the target language; unknown sources go to MyMemory's autodetect.
        if (knownSrcIso is not null && string.Equals(knownSrcIso, tgtIso, StringComparison.OrdinalIgnoreCase))
        {
            return text;
        }

        string srcIso = knownSrcIso ?? MyMemoryAutoDetectIso;
        string label = string.IsNullOrWhiteSpace(termLabel) ? text : termLabel;
        string cacheKey = $"{srcIso}\0{tgtIso}\0{text}";

        var myMemoryLog = new TranslationLog(MyMemoryProvider, label, srcIso, tgtIso, text);
        if (TryGetCached(cacheKey, out CachedTranslation cached))
        {
            RecordDebug(myMemoryLog with { Provider = cached.Provider }, fromCache: true, succeeded: true, errorMessage: null, elapsedMs: 0, string.Empty, cached.Text, TokenUsage.ZeroExact);
            return cached.Text;
        }

        string requestUrl = $"{MyMemoryEndpoint}?q={Uri.EscapeDataString(text)}&langpair={Uri.EscapeDataString(srcIso)}|{Uri.EscapeDataString(tgtIso)}";
        long startTimestamp = Stopwatch.GetTimestamp();
        string rawBody = string.Empty;
        Exception myMemoryFailure;
        AppSettings? localAiSettings;
        LocalAiServerClient? localAiClient;

        try
        {
            using HttpResponseMessage response = await _httpClient.GetAsync(requestUrl, cancellationToken).ConfigureAwait(false);
            rawBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"MyMemory HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
            }

            string translated = ParseTranslatedText(rawBody);
            SetCached(cacheKey, new CachedTranslation(translated, MyMemoryProvider));

            RecordDebug(myMemoryLog, fromCache: false, succeeded: true, errorMessage: null, ElapsedMs(startTimestamp), requestUrl, rawBody, TokenUsage.ZeroExact);
            return translated;
        }
        catch (Exception ex)
        {
            RecordDebug(myMemoryLog, fromCache: false, succeeded: false, ex.Message, ElapsedMs(startTimestamp), requestUrl, rawBody, TokenUsage.ZeroExact);

            if (!IsServiceFailure(ex, cancellationToken) || !TryGetReadyLocalAi(out localAiSettings, out localAiClient))
            {
                throw;
            }

            myMemoryFailure = ex;
        }

        string? translatedLocally = await TranslateWithLocalAiAsync(
            myMemoryLog with { Provider = LocalAiProvider }, targetLanguageName, localAiClient, localAiSettings, cancellationToken).ConfigureAwait(false);
        if (translatedLocally is null)
        {
            // The local fallback is opportunistic; when it also fails, surface the original MyMemory failure.
            ExceptionDispatchInfo.Throw(myMemoryFailure);
        }

        SetCached(cacheKey, new CachedTranslation(translatedLocally, LocalAiProvider));
        return translatedLocally;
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

    /// <summary>Returns null when the local model fails; the failure is recorded in the debug log.</summary>
    private async Task<string?> TranslateWithLocalAiAsync(
        TranslationLog log,
        string targetLanguageName,
        LocalAiServerClient client,
        AppSettings settings,
        CancellationToken cancellationToken)
    {
        string systemPrompt = $"Translate the user text into {targetLanguageName}. Output only the translated text with no quotes, preamble, or explanation.";
        long startTimestamp = Stopwatch.GetTimestamp();
        string rawContent = string.Empty;

        try
        {
            (string content, TokenUsage? usage) = await client.StreamChatCompletionAsync(
                systemPrompt,
                [new DeepChatTurn(true, log.InputText)],
                settings,
                jsonObjectMode: false,
                temperature: LocalAiTemperature,
                maxTokens: LocalAiMaxTokens,
                onDelta: null,
                cancellationToken).ConfigureAwait(false);
            rawContent = content;

            string translated = StripWrappingQuotes(content.Trim());
            if (translated.Length == 0)
            {
                throw new InvalidOperationException("Local Mini AI returned an empty translation.");
            }

            RecordDebug(log, fromCache: false, succeeded: true, errorMessage: null, ElapsedMs(startTimestamp), systemPrompt, rawContent, usage ?? TokenUsage.Unknown);
            return translated;
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            RecordDebug(log, fromCache: false, succeeded: false, ex.Message, ElapsedMs(startTimestamp), systemPrompt, rawContent, TokenUsage.Unknown);
            return null;
        }
    }

    /// <summary>Strips one quote pair only when it wraps the whole text, so inner quotes like 「寿司」は… or students' survive.</summary>
    private static string StripWrappingQuotes(string text)
    {
        if (text.Length < 2)
        {
            return text;
        }

        foreach ((char open, char close) in WrappingQuotePairs)
        {
            if (text[0] != open || text[^1] != close)
            {
                continue;
            }

            // A quote inside means the outer marks belong to separate quoted segments, not one wrapping pair.
            string inner = text[1..^1];
            return inner.IndexOf(open) < 0 && inner.IndexOf(close) < 0 ? inner.Trim() : text;
        }

        return text;
    }

    // JsonException covers non-JSON HTTP 200 bodies such as captive portal pages.
    private static bool IsServiceFailure(Exception ex, CancellationToken cancellationToken) =>
        ex is HttpRequestException
            or InvalidOperationException
            or JsonException
            || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested);

    private bool TryGetReadyLocalAi(
        [NotNullWhen(true)] out AppSettings? settings,
        [NotNullWhen(true)] out LocalAiServerClient? client)
    {
        settings = null;
        client = null;
        if (_settingsStore is null || _localAiRuntimeManager is null || _localAiServerClient is null)
        {
            return false;
        }

        AppSettings current = _settingsStore.Current;
        if (!_localAiRuntimeManager.IsRuntimeInstalled(out _) || !_localAiRuntimeManager.IsModelInstalled(current))
        {
            return false;
        }

        settings = current;
        client = _localAiServerClient;
        return true;
    }

    private static long ElapsedMs(long startTimestamp) =>
        (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

    private bool TryGetCached(string key, out CachedTranslation value)
    {
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out LinkedListNode<(string Key, CachedTranslation Value)>? node))
            {
                _cacheOrder.Remove(node);
                _cacheOrder.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private void SetCached(string key, CachedTranslation value)
    {
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out LinkedListNode<(string Key, CachedTranslation Value)>? existing))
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

            var node = new LinkedListNode<(string Key, CachedTranslation Value)>((key, value));
            _cacheOrder.AddFirst(node);
            _cache[key] = node;
        }
    }

    /// <summary>Returns null when the source is Auto and detection cannot identify the language.</summary>
    private static string? ResolveSourceIso(string sourceLanguageName, string text)
    {
        string trimmed = sourceLanguageName?.Trim() ?? string.Empty;
        if (trimmed.Length == 0
            || string.Equals(trimmed, AutoSourceLanguage, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, AutoSameAsTextLanguage, StringComparison.OrdinalIgnoreCase))
        {
            return LanguageDetector.DetectIso(text);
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
        TranslationLog log,
        bool fromCache,
        bool succeeded,
        string? errorMessage,
        long elapsedMs,
        string requestUrl,
        string rawResponse,
        TokenUsage usage)
    {
        if (!_debugLogStore.IsEnabled)
        {
            _debugLogStore.RecordUsageOnly("Translation", usage, fromCache: fromCache, succeeded: succeeded);
            return;
        }

        var record = new DebugRequestRecord(
            Id: Guid.NewGuid(),
            TimestampUtc: DateTimeOffset.UtcNow,
            Kind: "Translation",
            Term: log.Label,
            SourceApp: string.Empty,
            CaptureSource: string.Empty,
            Provider: log.Provider,
            Model: $"{log.SrcIso}->{log.TgtIso}",
            Effort: string.Empty,
            SpeedTier: string.Empty,
            FromCache: fromCache,
            Succeeded: succeeded,
            ErrorMessage: errorMessage,
            CaptureMs: 0,
            QueueWaitMs: 0,
            ProviderMs: elapsedMs,
            TotalMs: elapsedMs,
            InputTokens: usage.InputTokens,
            CacheReadTokens: usage.CacheReadTokens,
            CacheWriteTokens: usage.CacheWriteTokens,
            OutputTokens: usage.OutputTokens,
            CostUsd: usage.CostUsd,
            HasExactUsage: usage.IsExact,
            SystemPrompt: requestUrl,
            UserPrompt: log.InputText,
            RawResponse: rawResponse);

        _debugLogStore.Record(record);
    }

    private readonly record struct CachedTranslation(string Text, string Provider);

    private readonly record struct TranslationLog(string Provider, string Label, string SrcIso, string TgtIso, string InputText);
}
