using System;
using System.Threading;
using Unfold.Models;
using Unfold.Overlays;
using Unfold.Storage;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace Unfold.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly SettingsStore _settingsStore;
    private readonly SynchronizationContext? _syncContext;
    private readonly int _uiThreadId;
    private readonly WinForms.ToolStripMenuItem _switchModeItem;
    private readonly WinForms.ToolStripMenuItem _settingsItem;
    private readonly WinForms.ToolStripMenuItem _knownWordsItem;
    private readonly WinForms.ToolStripMenuItem _debugInspectorItem;
    private readonly WinForms.ToolStripMenuItem _exitItem;
    private readonly WinForms.ContextMenuStrip _contextMenu;
    private readonly WinForms.NotifyIcon _notifyIcon;
    private Drawing.Icon _trayIcon;
    private UnfoldMode _trayIconMode;
    private int _disposed;

    public event Action? ModeSwitcherRequested;
    public event Action? OpenSettingsRequested;
    public event Action? OpenKnownWordsRequested;
    public event Action? OpenDebugRequested;
    public event Action? ExitRequested;

    public TrayIconService(SettingsStore settingsStore)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _syncContext = SynchronizationContext.Current;
        _uiThreadId = Environment.CurrentManagedThreadId;

        _trayIconMode = _settingsStore.Current.ActiveMode;
        _trayIcon = ModeIconFactory.CreateTrayIcon(_trayIconMode, WinForms.SystemInformation.SmallIconSize);

        _switchModeItem = new WinForms.ToolStripMenuItem("Switch Mode...");
        _switchModeItem.Click += OnSwitchModeClick;

        _settingsItem = new WinForms.ToolStripMenuItem("Settings");
        _settingsItem.Click += OnSettingsClick;

        _knownWordsItem = new WinForms.ToolStripMenuItem("Words");
        _knownWordsItem.Click += OnKnownWordsClick;

        _debugInspectorItem = new WinForms.ToolStripMenuItem("Debug Inspector");
        _debugInspectorItem.Click += OnDebugInspectorClick;

        _exitItem = new WinForms.ToolStripMenuItem("Quit");
        _exitItem.Click += OnExitClick;

        _contextMenu = new WinForms.ContextMenuStrip();
        _contextMenu.Items.Add(_switchModeItem);
        _contextMenu.Items.Add(_settingsItem);
        _contextMenu.Items.Add(_knownWordsItem);
        _contextMenu.Items.Add(_debugInspectorItem);
        _contextMenu.Items.Add(new WinForms.ToolStripSeparator());
        _contextMenu.Items.Add(_exitItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _trayIcon,
            Text = BuildTooltip(_trayIconMode),
            ContextMenuStrip = _contextMenu
        };
        _notifyIcon.MouseClick += OnNotifyIconMouseClick;

        _settingsStore.SettingsChanged += OnSettingsChanged;
        RefreshState();
        _notifyIcon.Visible = true;
    }

    public void RefreshState()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        AppSettings current = _settingsStore.Current;
        _debugInspectorItem.Visible = current.DebugModeEnabled;
        if (current.ActiveMode != _trayIconMode) ApplyModeIcon(current.ActiveMode);
    }

    private void ApplyModeIcon(UnfoldMode mode)
    {
        Drawing.Icon previous = _trayIcon;
        _trayIcon = ModeIconFactory.CreateTrayIcon(mode, WinForms.SystemInformation.SmallIconSize);
        _trayIconMode = mode;
        _notifyIcon.Icon = _trayIcon;
        _notifyIcon.Text = BuildTooltip(mode);
        previous.Dispose();
    }

    private static string BuildTooltip(UnfoldMode mode) => $"Unfold — {ModeVisuals.Get(mode).Label}";

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _settingsStore.SettingsChanged -= OnSettingsChanged;
        _notifyIcon.MouseClick -= OnNotifyIconMouseClick;
        _switchModeItem.Click -= OnSwitchModeClick;
        _settingsItem.Click -= OnSettingsClick;
        _knownWordsItem.Click -= OnKnownWordsClick;
        _debugInspectorItem.Click -= OnDebugInspectorClick;
        _exitItem.Click -= OnExitClick;

        _notifyIcon.Visible = false;
        _notifyIcon.Icon = null;
        _notifyIcon.Dispose();
        _contextMenu.Dispose();
        _trayIcon.Dispose();
    }

    private void OnSettingsChanged(AppSettings _)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_syncContext is not null && Environment.CurrentManagedThreadId != _uiThreadId)
        {
            _syncContext.Post(static state => ((TrayIconService)state!).RefreshState(), this);
            return;
        }

        RefreshState();
    }

    private void OnNotifyIconMouseClick(object? sender, WinForms.MouseEventArgs e)
    {
        if (e.Button == WinForms.MouseButtons.Left)
        {
            OpenSettingsRequested?.Invoke();
        }
    }

    private void OnSwitchModeClick(object? sender, EventArgs e)
    {
        ModeSwitcherRequested?.Invoke();
    }

    private void OnSettingsClick(object? sender, EventArgs e)
    {
        OpenSettingsRequested?.Invoke();
    }

    private void OnKnownWordsClick(object? sender, EventArgs e)
    {
        OpenKnownWordsRequested?.Invoke();
    }

    private void OnDebugInspectorClick(object? sender, EventArgs e)
    {
        OpenDebugRequested?.Invoke();
    }

    private void OnExitClick(object? sender, EventArgs e)
    {
        ExitRequested?.Invoke();
    }
}
