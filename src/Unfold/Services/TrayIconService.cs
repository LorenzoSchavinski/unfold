using System;
using System.Runtime.InteropServices;
using System.Threading;
using Unfold.Models;
using Unfold.Storage;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace Unfold.Services;

public sealed class TrayIconService : IDisposable
{
    private const int IconSize = 32;
    private const int MaxNotifyTextLength = 63;

    private readonly SettingsStore _settingsStore;
    private readonly SynchronizationContext? _syncContext;
    private readonly int _uiThreadId;
    private readonly Drawing.Icon _activeIcon;
    private readonly Drawing.Icon _pausedIcon;
    private readonly WinForms.ToolStripMenuItem _learningModeItem;
    private readonly WinForms.ToolStripMenuItem _settingsItem;
    private readonly WinForms.ToolStripMenuItem _knownWordsItem;
    private readonly WinForms.ToolStripMenuItem _debugInspectorItem;
    private readonly WinForms.ToolStripMenuItem _exitItem;
    private readonly WinForms.ContextMenuStrip _contextMenu;
    private readonly WinForms.NotifyIcon _notifyIcon;
    private int _disposed;

    public event Action? OpenSettingsRequested;
    public event Action? OpenKnownWordsRequested;
    public event Action? OpenDebugRequested;
    public event Action? ExitRequested;

    public TrayIconService(SettingsStore settingsStore)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _syncContext = SynchronizationContext.Current;
        _uiThreadId = Environment.CurrentManagedThreadId;

        _activeIcon = CreateTrayIcon(learningEnabled: true);
        _pausedIcon = CreateTrayIcon(learningEnabled: false);

        _learningModeItem = new WinForms.ToolStripMenuItem("Learning Mode")
        {
            CheckOnClick = false
        };
        _learningModeItem.Click += OnLearningModeClick;

        _settingsItem = new WinForms.ToolStripMenuItem("Settings...");
        _settingsItem.Click += OnSettingsClick;

        _knownWordsItem = new WinForms.ToolStripMenuItem("Known Words...");
        _knownWordsItem.Click += OnKnownWordsClick;

        _debugInspectorItem = new WinForms.ToolStripMenuItem("Debug Inspector...");
        _debugInspectorItem.Click += OnDebugInspectorClick;

        _exitItem = new WinForms.ToolStripMenuItem("Quit Unfold");
        _exitItem.Click += OnExitClick;

        _contextMenu = new WinForms.ContextMenuStrip();
        _contextMenu.Items.Add(_learningModeItem);
        _contextMenu.Items.Add(_settingsItem);
        _contextMenu.Items.Add(_knownWordsItem);
        _contextMenu.Items.Add(_debugInspectorItem);
        _contextMenu.Items.Add(new WinForms.ToolStripSeparator());
        _contextMenu.Items.Add(_exitItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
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

        AppSettings settings = _settingsStore.Current;
        bool enabled = settings.LearningModeEnabled;
        _learningModeItem.Checked = enabled;
        _debugInspectorItem.Visible = settings.DebugModeEnabled;
        _notifyIcon.Icon = enabled ? _activeIcon : _pausedIcon;

        string text = enabled ? "Unfold (Learning Mode ON)" : "Unfold (Paused)";
        _notifyIcon.Text = text.Length <= MaxNotifyTextLength
            ? text
            : text[..MaxNotifyTextLength];
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _settingsStore.SettingsChanged -= OnSettingsChanged;
        _notifyIcon.MouseClick -= OnNotifyIconMouseClick;
        _learningModeItem.Click -= OnLearningModeClick;
        _settingsItem.Click -= OnSettingsClick;
        _knownWordsItem.Click -= OnKnownWordsClick;
        _debugInspectorItem.Click -= OnDebugInspectorClick;
        _exitItem.Click -= OnExitClick;

        _notifyIcon.Visible = false;
        _notifyIcon.Icon = null;
        _notifyIcon.Dispose();
        _contextMenu.Dispose();
        _activeIcon.Dispose();
        _pausedIcon.Dispose();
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
            ToggleLearningMode();
        }
    }

    private void OnLearningModeClick(object? sender, EventArgs e)
    {
        ToggleLearningMode();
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

    private void ToggleLearningMode()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _settingsStore.Update(static s => s with { LearningModeEnabled = !s.LearningModeEnabled });
    }

    private static Drawing.Icon CreateTrayIcon(bool learningEnabled)
    {
        using Drawing.Bitmap bitmap = new Drawing.Bitmap(IconSize, IconSize, Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (Drawing.Graphics graphics = Drawing.Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            graphics.TextRenderingHint = Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            graphics.PixelOffsetMode = Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            graphics.Clear(Drawing.Color.Transparent);

            Drawing.Color baseColor = Drawing.Color.FromArgb(255, 28, 31, 38);
            Drawing.Color borderColor = Drawing.Color.FromArgb(72, 255, 255, 255);
            Drawing.Color glyphColor = Drawing.Color.FromArgb(255, 245, 247, 250);
            Drawing.Color dotColor = learningEnabled
                ? Drawing.Color.FromArgb(255, 86, 227, 159)
                : Drawing.Color.FromArgb(255, 130, 138, 150);

            Drawing.RectangleF badgeRect = new Drawing.RectangleF(1.5f, 1.5f, 29f, 29f);
            using (Drawing.Drawing2D.GraphicsPath badgePath = CreateRoundedRectPath(badgeRect, 7.5f))
            using (Drawing.SolidBrush badgeBrush = new Drawing.SolidBrush(baseColor))
            using (Drawing.Pen borderPen = new Drawing.Pen(borderColor, 1f))
            {
                graphics.FillPath(badgeBrush, badgePath);
                graphics.DrawPath(borderPen, badgePath);
            }

            using (Drawing.Font font = new Drawing.Font("Segoe UI", 18f, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel))
            using (Drawing.SolidBrush glyphBrush = new Drawing.SolidBrush(glyphColor))
            using (Drawing.StringFormat format = new Drawing.StringFormat
            {
                Alignment = Drawing.StringAlignment.Center,
                LineAlignment = Drawing.StringAlignment.Center
            })
            {
                Drawing.RectangleF textRect = new Drawing.RectangleF(0.5f, 0.5f, 29f, 30f);
                graphics.DrawString("U", font, glyphBrush, textRect, format);
            }

            using (Drawing.SolidBrush ringBrush = new Drawing.SolidBrush(baseColor))
            using (Drawing.SolidBrush dotBrush = new Drawing.SolidBrush(dotColor))
            {
                graphics.FillEllipse(ringBrush, 20f, 20f, 10.5f, 10.5f);
                graphics.FillEllipse(dotBrush, 21.5f, 21.5f, 7.5f, 7.5f);
            }
        }

        IntPtr hIcon = bitmap.GetHicon();
        try
        {
            using Drawing.Icon tempIcon = Drawing.Icon.FromHandle(hIcon);
            return (Drawing.Icon)tempIcon.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static Drawing.Drawing2D.GraphicsPath CreateRoundedRectPath(Drawing.RectangleF rect, float radius)
    {
        float diameter = radius * 2f;
        Drawing.Drawing2D.GraphicsPath path = new Drawing.Drawing2D.GraphicsPath();
        path.AddArc(rect.X, rect.Y, diameter, diameter, 180f, 90f);
        path.AddArc(rect.Right - diameter, rect.Y, diameter, diameter, 270f, 90f);
        path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0f, 90f);
        path.AddArc(rect.X, rect.Bottom - diameter, diameter, diameter, 90f, 90f);
        path.CloseFigure();
        return path;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
