using System;
using System.IO;
using Unfold.Models;

namespace Unfold.Storage;

public sealed class SettingsStore
{
    private readonly object _gate = new object();
    private readonly string _filePath;
    private AppSettings _current;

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

        _current = JsonFileStore.LoadOrDefault(_filePath, static () => new AppSettings());
        _current = _current.Sanitize();
    }

    public void Save(AppSettings settings)
    {
        if (settings is null)
        {
            throw new ArgumentNullException(nameof(settings));
        }

        AppSettings saved;
        lock (_gate)
        {
            saved = PersistLocked(settings);
        }

        SettingsChanged?.Invoke(saved);
    }

    public void Update(Func<AppSettings, AppSettings> updater)
    {
        if (updater is null)
        {
            throw new ArgumentNullException(nameof(updater));
        }

        AppSettings saved;
        lock (_gate)
        {
            AppSettings next = updater(_current)
                ?? throw new InvalidOperationException("Settings updater returned null.");
            saved = PersistLocked(next);
        }

        SettingsChanged?.Invoke(saved);
    }

    private AppSettings PersistLocked(AppSettings settings)
    {
        settings = settings.Sanitize();
        JsonFileStore.SaveAtomic(_filePath, settings);
        _current = settings;
        return settings;
    }
}
