using System;
using System.Collections.Generic;
using Unfold.Models;
using Unfold.Storage;

namespace Unfold.Services;

public sealed class DebugLogStore
{
    private readonly object _gate = new object();
    private readonly SettingsStore _settingsStore;
    private readonly int _maxEntries;
    private readonly LinkedList<DebugRequestRecord> _entries = new LinkedList<DebugRequestRecord>();
    private int _aiRequests;
    private int _cacheHits;
    private int _errors;
    private int _translations;
    private long _inputTokens;
    private long _cacheReadTokens;
    private long _cacheWriteTokens;
    private long _outputTokens;
    private double _knownCostUsd;
    private int _costReportedRequests;
    private bool _hasEstimatedEntries;

    public event Action? Changed;

    public DebugLogStore(SettingsStore settingsStore, int maxEntries = 100)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        if (maxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Max entries must be positive.");
        }

        _maxEntries = maxEntries;
    }

    public bool IsEnabled => _settingsStore.Current.DebugModeEnabled;

    public void Record(DebugRequestRecord entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        bool recordEntry = IsEnabled;

        lock (_gate)
        {
            AccumulateTotalsLocked(
                entry.Kind,
                entry.InputTokens,
                entry.CacheReadTokens,
                entry.CacheWriteTokens,
                entry.OutputTokens,
                entry.CostUsd,
                entry.HasExactUsage,
                entry.FromCache,
                entry.Succeeded);

            if (recordEntry)
            {
                _entries.AddFirst(entry);
                while (_entries.Count > _maxEntries)
                {
                    _entries.RemoveLast();
                }
            }
        }

        Changed?.Invoke();
    }

    public void RecordUsageOnly(string kind, TokenUsage? usage, bool fromCache, bool succeeded)
    {
        TokenUsage resolved = usage ?? TokenUsage.ZeroExact;

        lock (_gate)
        {
            AccumulateTotalsLocked(
                kind,
                resolved.InputTokens,
                resolved.CacheReadTokens,
                resolved.CacheWriteTokens,
                resolved.OutputTokens,
                resolved.CostUsd,
                resolved.IsExact,
                fromCache,
                succeeded);
        }

        Changed?.Invoke();
    }

    public SessionUsageTotals GetSessionTotals()
    {
        lock (_gate)
        {
            return new SessionUsageTotals(
                _aiRequests,
                _cacheHits,
                _errors,
                _translations,
                _inputTokens,
                _cacheReadTokens,
                _cacheWriteTokens,
                _outputTokens,
                _knownCostUsd,
                _costReportedRequests,
                _hasEstimatedEntries);
        }
    }

    public IReadOnlyList<DebugRequestRecord> GetAll()
    {
        lock (_gate)
        {
            if (_entries.Count == 0)
            {
                return Array.Empty<DebugRequestRecord>();
            }

            var snapshot = new DebugRequestRecord[_entries.Count];
            _entries.CopyTo(snapshot, 0);
            return snapshot;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _aiRequests = 0;
            _cacheHits = 0;
            _errors = 0;
            _translations = 0;
            _inputTokens = 0;
            _cacheReadTokens = 0;
            _cacheWriteTokens = 0;
            _outputTokens = 0;
            _knownCostUsd = 0;
            _costReportedRequests = 0;
            _hasEstimatedEntries = false;
        }

        Changed?.Invoke();
    }

    public static int EstimateTokens(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : (int)Math.Ceiling(text.Length / 4.0);

    private void AccumulateTotalsLocked(
        string kind,
        int inputTokens,
        int cacheReadTokens,
        int cacheWriteTokens,
        int outputTokens,
        double? costUsd,
        bool hasExactUsage,
        bool fromCache,
        bool succeeded)
    {
        if (string.Equals(kind, "Translation", StringComparison.OrdinalIgnoreCase))
        {
            if (!succeeded)
            {
                _errors++;
            }
            else
            {
                _translations++;
            }

            return;
        }

        if (!succeeded)
        {
            _errors++;
        }
        else if (fromCache)
        {
            _cacheHits++;
            return;
        }
        else
        {
            _aiRequests++;
        }

        _inputTokens += Math.Max(0, inputTokens);
        _cacheReadTokens += Math.Max(0, cacheReadTokens);
        _cacheWriteTokens += Math.Max(0, cacheWriteTokens);
        _outputTokens += Math.Max(0, outputTokens);

        if (costUsd is double c && double.IsFinite(c) && c >= 0)
        {
            _knownCostUsd += c;
            _costReportedRequests++;
        }

        if (!hasExactUsage)
        {
            _hasEstimatedEntries = true;
        }
    }
}
