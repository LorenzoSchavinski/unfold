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
        InitialCursorPoint = PopupSlot.GetCursorPhysicalPoint();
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
    public ScreenPoint InitialCursorPoint { get; }
    public bool HasPointerMoved { get; set; }
    // Covers a card spawned under a still cursor whose entry becomes real once the pointer moves.
    public bool AwaitsEntry => !IsPointerInside || (HasPointerMoved && !HasPointerEntered);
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

    public void UpdatePointerMovement(ScreenPoint cursor)
    {
        if (HasPointerMoved) return;
        Window.TryGetPhysicalBounds(out _, out double dpi);
        bool moved = false;
        PopupHoverTracker.UpdatePointerMovement(cursor, InitialCursorPoint, dpi, ref moved);
        HasPointerMoved = moved;
    }

    // A card spawning under a still cursor raises a synthetic MouseEnter; only real movement counts as entry.
    // Returns whether the entry is real and may start hover locking.
    public bool Enter(ScreenPoint cursor)
    {
        UpdatePointerMovement(cursor);
        IsPointerInside = true;
        for (DictionaryPopupSlot? cur = this; cur is not null; cur = cur.Parent) cur.GraceTimer.Stop();
        if (!HasPointerMoved) return false;
        HasPointerEntered = true;
        return true;
    }

    public bool IsSelfEngaged(ScreenPoint cursor)
    {
        bool hasBounds = Window.TryGetPhysicalBounds(out Rect b, out double dpi);
        bool isInside = hasBounds ? b.Contains(ToPoint(cursor)) : IsPointerInside;
        return PopupHoverTracker.IsSelfEngaged(IsDragging, isInside, HasPointerMoved, HasPointerEntered,
            cursor, Parent is null ? InitialCursorPoint : Anchor, hasBounds ? b : null, dpi);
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

    private static Point ToPoint(ScreenPoint p) => new(p.PhysicalX, p.PhysicalY);
}
