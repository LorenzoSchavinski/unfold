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
        if (!_settingsStore.Current.DebugModeEnabled)
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(entry);

        lock (_gate)
        {
            _entries.AddFirst(entry);
            while (_entries.Count > _maxEntries)
            {
                _entries.RemoveLast();
            }
        }

        Changed?.Invoke();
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
        bool hadEntries;
        lock (_gate)
        {
            hadEntries = _entries.Count > 0;
            _entries.Clear();
        }

        if (hadEntries)
        {
            Changed?.Invoke();
        }
    }

    public static int EstimateTokens(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : (int)Math.Ceiling(text.Length / 4.0);
}
