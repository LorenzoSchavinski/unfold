using System;
using System.IO;
using System.Threading;
using Unfold.Models;

namespace Unfold.Storage;

public sealed class SettingsStore : IDisposable
{
    private const int SaveDebounceMs = 150;

    private readonly object _gate = new object();
    private readonly object _saveGate = new object();
    private readonly string _filePath;
    private readonly Timer _saveTimer;
    private AppSettings _current;
    private AppSettings? _pendingSave;
    private bool _disposed;

    public event Action<AppSettings>? SettingsChanged;

    public AppSettings Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public SettingsStore(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? Path.Combine(JsonFileStore.AppDataDirectory, "settings.json")
            : filePath;

        _current = JsonFileStore.LoadOrDefault(_filePath, static () => new AppSettings()).Sanitize();
        _saveTimer = new Timer(OnSaveTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Save(AppSettings settings)
    {
        if (settings is null)
        {
            throw new ArgumentNullException(nameof(settings));
        }

        AppSettings next;
        bool changed;
        lock (_gate)
        {
            next = settings.Sanitize();
            changed = next != _current;
            _current = next;
            _pendingSave = next;
            if (!_disposed)
            {
                _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }

        PersistPending();
        if (changed)
        {
            SettingsChanged?.Invoke(next);
        }
    }

    public void Update(Func<AppSettings, AppSettings> updater)
    {
        if (updater is null)
        {
            throw new ArgumentNullException(nameof(updater));
        }

        AppSettings next;
        lock (_gate)
        {
            AppSettings updated = updater(_current)
                ?? throw new InvalidOperationException("Settings updater returned null.");
            next = updated.Sanitize();
            if (next == _current)
            {
                return;
            }

            _current = next;
            _pendingSave = next;
            if (!_disposed)
            {
                _saveTimer.Change(SaveDebounceMs, Timeout.Infinite);
            }
        }

        SettingsChanged?.Invoke(next);
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }

        PersistPending();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _saveTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        try
        {
            PersistPending();
        }
        catch
        {
            // Keep Dispose non-throwing during shutdown; explicit callers use Flush().
        }

        _saveTimer.Dispose();
    }

    private void OnSaveTimerElapsed(object? state)
    {
        try
        {
            PersistPending();
        }
        catch
        {
            // Leave _pendingSave intact so a later Update or Flush retries without crashing the timer thread.
        }
    }

    private void PersistPending()
    {
        lock (_saveGate)
        {
            while (true)
            {
                AppSettings? snapshot;
                lock (_gate)
                {
                    snapshot = _pendingSave;
                }

                if (snapshot is null)
                {
                    break;
                }

                JsonFileStore.SaveAtomic(_filePath, snapshot);

                lock (_gate)
                {
                    // Clear only if no newer Update replaced _pendingSave while SaveAtomic ran outside _gate.
                    if (ReferenceEquals(_pendingSave, snapshot))
                    {
                        _pendingSave = null;
                        break;
                    }
                }
            }
        }
    }
}
