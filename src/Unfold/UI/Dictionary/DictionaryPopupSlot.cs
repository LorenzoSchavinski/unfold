using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Unfold.Dictionary;
using Unfold.Models;

namespace Unfold.UI.Dictionary;

// One open dictionary card: its window, content, hover/lock state, timers, and hit geometry.
internal sealed class DictionaryPopupSlot : IDisposable
{
    private const int HoverLockTickIntervalMs = 25;
    private const int DismissGraceDelayMs = 280;
    private const int FailureNoticeDurationMs = 3200;
    private const int NoPacksNoticeDurationMs = 4500;
    private const int NotFoundNoticeDurationMs = 2600;
    private const double AnchorZoneRadiusDip = 36.0;
    private const double CorridorPaddingDip = 12.0;

    private CancellationTokenSource? _childCts;
    private bool _disposed;

    public DictionaryPopupSlot(DictionaryCardWindow window, DictionaryPopupSlot? parent, string query, CaptureContext? capture, ScreenPoint anchor)
    {
        Window = window;
        Parent = parent;
        Depth = window.Depth;
        Query = query;
        Capture = capture;
        Anchor = anchor;
        ClampAnchor = anchor;
        LockTimer.Tag = GraceTimer.Tag = AutoDismissTimer.Tag = this;
        Window.ContentChanged += OnContentChanged;
    }

    public DictionaryCardWindow Window { get; }
    public string Query { get; }
    public CaptureContext? Capture { get; }
    public ScreenPoint Anchor { get; }
    public ScreenPoint ClampAnchor { get; set; }
    public DictionaryPopupSlot? Parent { get; set; }
    public int Depth { get; set; }
    public bool IsNotice { get; private set; }
    public bool IsLocked => Window.IsLocked;

    public DispatcherTimer LockTimer { get; } = new() { Interval = TimeSpan.FromMilliseconds(HoverLockTickIntervalMs) };
    public DispatcherTimer GraceTimer { get; } = new() { Interval = TimeSpan.FromMilliseconds(DismissGraceDelayMs) };
    public DispatcherTimer AutoDismissTimer { get; } = new();
    public Stopwatch LockWatch { get; } = new();

    public Action? DragStart { get; set; }
    public Action<ScreenPoint>? DragEnd { get; set; }
    public bool IsDragging { get; set; }
    public bool IsPointerInside { get; set; }
    public bool HasPointerEntered { get; set; }
    public long AutoLockedAtMs { get; set; }

    public void ShowLookupResult(DictionaryLookupResult result)
    {
        if (!result.HasEnabledPacks)
            ShowNotice("No dictionary installed",
                "Open Settings → General → Dictionaries to download a starter pack or add a Yomitan .zip.", NoPacksNoticeDurationMs);
        else if (!result.HasAnyResult)
            ShowNotice(result.QueryDisplay, "No entry found in installed dictionaries.", NotFoundNoticeDurationMs);
        else if (result is { Matches.Count: 0, HoveredKanji: { } kanji })
            Window.SetKanjiResult(kanji);
        else
            Window.SetLookupResult(result);
    }

    public void ShowNoKanjiPack() =>
        ShowNotice("No kanji pack installed", "Open Settings → General → Dictionaries to download KANJIDIC.", NoPacksNoticeDurationMs);

    public void ShowKanjiNotFound(string kanji) =>
        ShowNotice("Kanji not found", $"No installed kanji pack contains {kanji}.", NotFoundNoticeDurationMs);

    public void ShowLookupFailure(string message) => ShowNotice("Dictionary lookup failed", message, FailureNoticeDurationMs);

    public void ShowCaptureFailure(string title, string guidance) => ShowNotice(title, guidance, FailureNoticeDurationMs);

    // Notice status is set only here so every notice card is excluded from hover locking.
    private void ShowNotice(string title, string guidance, int durationMs)
    {
        IsNotice = true;
        Window.SetNotice(title, guidance);
        AutoDismissTimer.Interval = TimeSpan.FromMilliseconds(durationMs);
        AutoDismissTimer.Start();
    }

    public void SetLocked() { LockTimer.Stop(); GraceTimer.Stop(); Window.SetLocked(true); Window.SetLockProgress(0); }
    public void ClearHover() { IsPointerInside = false; LockTimer.Stop(); Window.SetLockProgress(0); }
    public void RestartGrace() { GraceTimer.Stop(); GraceTimer.Start(); }

    // Restarting the token drops stale requests from quick hovers.
    public CancellationToken RestartChildLookup()
    {
        CancelChildLookup();
        return (_childCts = new CancellationTokenSource()).Token;
    }

    public void CancelChildLookup()
    {
        _childCts?.Cancel();
        _childCts?.Dispose();
        _childCts = null;
    }

    public void ScheduleClamp() =>
        Window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_disposed) PopupPositioner.ClampToMonitor(Window, ClampAnchor);
        }));

    public bool IsInside(ScreenPoint cursor) => HitTest(cursor, 0) ?? IsPointerInside;

    public bool? HitTest(ScreenPoint cursor, double insetDip)
    {
        if (!Window.TryGetPhysicalBounds(out Rect b, out double dpi)) return null;
        b.Inflate(-insetDip * dpi, -insetDip * dpi);
        return b.Contains(ToPoint(cursor));
    }

    // Before first entry, the anchor zone and corridor hold the card.
    public bool IsSelfEngaged(ScreenPoint cursor)
    {
        if (IsDragging || IsInside(cursor)) return true;
        if (HasPointerEntered) return false;

        bool hasBounds = Window.TryGetPhysicalBounds(out Rect b, out double dpi);
        Point p = ToPoint(cursor), a = ToPoint(Anchor);
        double radius = AnchorZoneRadiusDip * dpi;
        if ((p - a).LengthSquared <= radius * radius) return true;
        if (!hasBounds) return false;

        b.Inflate(CorridorPaddingDip * dpi, CorridorPaddingDip * dpi);
        return b.Contains(p) ||
               InTriangle(p, a, b.TopLeft, b.TopRight) || InTriangle(p, a, b.TopRight, b.BottomRight) ||
               InTriangle(p, a, b.BottomRight, b.BottomLeft) || InTriangle(p, a, b.BottomLeft, b.TopLeft);
    }

    public bool IsDescendantOf(DictionaryPopupSlot ancestor)
    {
        for (DictionaryPopupSlot? cur = Parent; cur is not null; cur = cur.Parent)
            if (ReferenceEquals(cur, ancestor)) return true;
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Window.ContentChanged -= OnContentChanged;
        LockTimer.Stop();
        GraceTimer.Stop();
        AutoDismissTimer.Stop();
        CancelChildLookup();
        Window.Close();
    }

    // Switching candidate surfaces or toggling the Kanji pill resizes the card.
    private void OnContentChanged(DictionaryCardWindow _) => ScheduleClamp();

    private static bool InTriangle(Point p, Point a, Point b, Point c)
    {
        double d1 = Vector.CrossProduct(b - a, p - a), d2 = Vector.CrossProduct(c - b, p - b), d3 = Vector.CrossProduct(a - c, p - c);
        bool hasNeg = d1 < 0 || d2 < 0 || d3 < 0, hasPos = d1 > 0 || d2 > 0 || d3 > 0;
        return !(hasNeg && hasPos) && (d1 != 0 || d2 != 0 || d3 != 0);
    }

    private static Point ToPoint(ScreenPoint p) => new(p.PhysicalX, p.PhysicalY);
}
