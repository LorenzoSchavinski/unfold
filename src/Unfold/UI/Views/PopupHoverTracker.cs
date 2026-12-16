using System;
using System.Collections.Generic;
using System.Windows;
using Unfold.Models;
using Unfold.Storage;
using static Unfold.UI.PopupHoverTracker;

namespace Unfold.UI;

internal static class PopupHoverTracker
{
    internal static readonly TimeSpan LockTickInterval = TimeSpan.FromMilliseconds(25);
    internal static readonly TimeSpan DismissGrace = TimeSpan.FromMilliseconds(280);
    internal static readonly TimeSpan WatchInterval = TimeSpan.FromMilliseconds(60);
    internal const int FailureNoticeDurationMs = 3200;
    private const long AutoLockClickGraceMs = 450;

    internal static bool CanUnpin(long autoLockedAtMs) =>
        autoLockedAtMs == 0 || Environment.TickCount64 - autoLockedAtMs >= AutoLockClickGraceMs;

    internal static double LockProgress(TimeSpan elapsed, int delayMs) =>
        elapsed.TotalMilliseconds / Math.Max(1, delayMs);

    internal const double StationaryMoveThresholdDip = 6.0;
    private const double OriginZoneRadiusDip = 36.0;
    private const double CorridorPaddingDip = 12.0;
    // Overshooting a card edge briefly should not start the dismiss grace.
    // Window bounds already include the 10 DIP shadow inset around the visible card,
    // so this adds on top of it for ~66 DIP of slack from the visible edge.
    private const double LeaveMarginDip = 56.0;

    public static bool SameTerm(PopupSlot s, string term)
    {
        string incoming = KnownWordsStore.NormalizeTerm(term);
        return incoming == KnownWordsStore.NormalizeTerm(s.Context.Term) ||
               incoming == KnownWordsStore.NormalizeTerm(s.Card.CurrentTerm);
    }

    public static bool HasUnlockedRootFor(IReadOnlyList<PopupSlot> slots, CaptureContext context)
    {
        for (int i = 0; i < slots.Count; i++)
            if (slots[i] is { Parent: null, IsLocked: false, IsTransientNotice: false } e &&
                string.Equals(context.SourceAppTitle, e.Context.SourceAppTitle, StringComparison.OrdinalIgnoreCase) &&
                SameTerm(e, context.Term))
                return true;
        return false;
    }

    public static bool HasDirectChildWithTerm(IReadOnlyList<PopupSlot> slots, PopupSlot parent, string term)
    {
        for (int i = 0; i < slots.Count; i++)
            if (ReferenceEquals(slots[i].Parent, parent) && SameTerm(slots[i], term)) return true;
        return false;
    }

    /// <summary>Latches <paramref name="hasPointerMoved"/> once the cursor leaves the stationary threshold around its spawn position.</summary>
    internal static void UpdatePointerMovement(
        ScreenPoint cursor, ScreenPoint initialCursor, double dpiScale, ref bool hasPointerMoved)
    {
        if (hasPointerMoved) return;
        double dx = cursor.PhysicalX - initialCursor.PhysicalX;
        double dy = cursor.PhysicalY - initialCursor.PhysicalY;
        double threshold = Math.Max(StationaryMoveThresholdDip, StationaryMoveThresholdDip * dpiScale);
        hasPointerMoved = dx * dx + dy * dy > threshold * threshold;
    }

    /// <summary>
    /// Shared Explain and Dictionary engagement rule. <paramref name="originPoint"/> is where the pointer
    /// approaches from: the spawn cursor for root cards, the hovered term anchor for child cards.
    /// </summary>
    internal static bool IsSelfEngaged(
        bool isDragging, bool isInside, bool hasPointerMoved, bool hasPointerEntered,
        ScreenPoint cursor, ScreenPoint originPoint, Rect? physicalBounds, double dpiScale)
    {
        if (isDragging || isInside) return true;
        // A still pointer never dismisses: spawn clamping, DPI settling, and async content resizes
        // can all shift the card off a cursor the user has not moved.
        if (!hasPointerMoved) return true;
        if (physicalBounds is Rect marginBounds && IsWithinLeaveMargin(marginBounds, dpiScale, cursor)) return true;
        if (hasPointerEntered) return false;
        if (IsWithinOriginZone(originPoint, cursor, dpiScale)) return true;
        return physicalBounds is Rect bounds && IsInSafeCorridor(originPoint, bounds, dpiScale, cursor);
    }

    private static bool IsWithinLeaveMargin(Rect bounds, double dpiScale, ScreenPoint cursor)
    {
        double margin = Math.Max(LeaveMarginDip, LeaveMarginDip * dpiScale);
        return cursor.PhysicalX >= bounds.Left - margin && cursor.PhysicalX <= bounds.Right + margin &&
               cursor.PhysicalY >= bounds.Top - margin && cursor.PhysicalY <= bounds.Bottom + margin;
    }

    private static bool IsWithinOriginZone(ScreenPoint origin, ScreenPoint cursor, double dpiScale)
    {
        double dx = cursor.PhysicalX - origin.PhysicalX;
        double dy = cursor.PhysicalY - origin.PhysicalY;
        double radius = OriginZoneRadiusDip * dpiScale;
        return dx * dx + dy * dy <= radius * radius;
    }

    private static bool IsInSafeCorridor(ScreenPoint anchor, Rect bounds, double dpiScale, ScreenPoint cursor)
    {
        double pad = CorridorPaddingDip * dpiScale;
        double left = bounds.Left - pad;
        double right = bounds.Right + pad;
        double top = bounds.Top - pad;
        double bottom = bounds.Bottom + pad;

        double px = cursor.PhysicalX;
        double py = cursor.PhysicalY;
        if (px >= left && px <= right && py >= top && py <= bottom) return true;

        double ax = anchor.PhysicalX;
        double ay = anchor.PhysicalY;
        return IsPointInTriangle(px, py, ax, ay, left, top, right, top) ||
               IsPointInTriangle(px, py, ax, ay, right, top, right, bottom) ||
               IsPointInTriangle(px, py, ax, ay, right, bottom, left, bottom) ||
               IsPointInTriangle(px, py, ax, ay, left, bottom, left, top);
    }

    private static bool IsPointInTriangle(
        double px, double py, double ax, double ay, double bx, double by, double cx, double cy)
    {
        double d1 = Cross(ax, ay, bx, by, px, py);
        double d2 = Cross(bx, by, cx, cy, px, py);
        double d3 = Cross(cx, cy, ax, ay, px, py);

        bool hasNeg = d1 < 0 || d2 < 0 || d3 < 0;
        bool hasPos = d1 > 0 || d2 > 0 || d3 > 0;
        if (hasNeg && hasPos) return false;

        return d1 != 0 || d2 != 0 || d3 != 0;
    }

    private static double Cross(double ax, double ay, double bx, double by, double px, double py) =>
        (bx - ax) * (py - ay) - (by - ay) * (px - ax);
}

internal static class PopupHoverTracker<TSlot, TCard>
    where TSlot : PopupInteraction<TSlot, TCard>
    where TCard : LookupCard, new()
{
    public static bool IsDescendantOf(TSlot candidate, TSlot ancestor)
    {
        TSlot? current = candidate.Parent;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor)) return true;
            current = current.Parent;
        }

        return false;
    }

    internal static bool IsPointerInsideSlot(TSlot slot, ScreenPoint cursor) =>
        slot.Window.TryGetPhysicalBounds(out Rect bounds, out _) ? Contains(bounds, cursor) : slot.IsPointerInside;

    public static bool HasUnlockedSlot(IReadOnlyList<TSlot> slots)
    {
        for (int i = 0; i < slots.Count; i++)
            if (!slots[i].IsLocked && !slots[i].IsTransientNotice) return true;
        return false;
    }

    public static bool IsSlotPointerEngaged(IReadOnlyList<TSlot> slots, TSlot slot, ScreenPoint cursor)
    {
        if (IsSelfEngaged(slot, cursor)) return true;

        for (int i = 0; i < slots.Count; i++)
        {
            TSlot candidate = slots[i];
            if (!IsDescendantOf(candidate, slot)) continue;
            if (candidate.IsLocked || IsSelfEngaged(candidate, cursor)) return true;
        }

        return false;
    }

    public static void CloseMatching(List<TSlot> slots, Predicate<TSlot> shouldClose, Action<TSlot> freeSlot, Action syncWatch)
    {
        List<TSlot>? toClose = null;
        for (int i = slots.Count - 1; i >= 0; i--)
        {
            TSlot s = slots[i];
            if (!shouldClose(s)) continue;
            slots.RemoveAt(i);
            (toClose ??= new List<TSlot>()).Add(s);
        }
        if (toClose is null) return;
        DetachOrphans(slots);
        for (int i = 0; i < toClose.Count; i++) freeSlot(toClose[i]);
        syncWatch();
    }

    // Detach any surviving pinned child whose parent closed so it lives independently.
    private static void DetachOrphans(List<TSlot> slots)
    {
        for (int i = 0; i < slots.Count; i++)
            if (slots[i].Parent is { } p && !slots.Contains(p)) slots[i].DetachFromParent();
    }

    public static void BeginHover(TSlot s, bool autoPinEnabled)
    {
        if (s.IsTransientNotice) return;
        TrackPointerMovement(s, PopupSlot.GetCursorPhysicalPoint());
        s.IsPointerInside = true;
        for (TSlot? cur = s; cur is not null; cur = cur.Parent) cur.StopDismissGrace();

        // A card spawning under a still cursor raises a synthetic MouseEnter; only real movement counts as entry.
        if (!s.HasPointerMoved) return;
        s.HasPointerEntered = true;
        if (!s.IsLocked && !s.IsDragging && autoPinEnabled) s.StartHoverLock();
    }

    public static void EndHover(TSlot s)
    {
        if (s.IsTransientNotice) return;
        ClearHover(s);
        if (!s.IsLocked && !s.IsDragging) s.RestartDismissGrace();
    }

    public static void ClearHover(TSlot s) { s.IsPointerInside = false; s.StopHoverLock(); s.Card.SetLockProgress(0); }

    /// <summary>Runs one cursor watch pass top-down and returns whether any unlocked slot remains.</summary>
    public static bool WatchPass(IReadOnlyList<TSlot> slots, Action<LookupCard> enterCard)
    {
        ScreenPoint cursor = PopupSlot.GetCursorPhysicalPoint();
        bool anyUnlocked = false;
        bool occludedByHigherSlot = false;
        for (int i = slots.Count - 1; i >= 0; i--)
        {
            TSlot s = slots[i];
            bool inside = IsPointerInsideSlot(s, cursor);
            // A stationary notice child must release its parent once the pointer moves.
            TrackPointerMovement(s, cursor);
            if (!s.IsLocked && !s.IsTransientNotice)
            {
                anyUnlocked = true;
                if (!s.IsDragging)
                {
                    if (s.IsPointerInside && !inside) ClearHover(s);
                    else if (s.AwaitsEntry && !occludedByHigherSlot && s.Window.ContainsVisiblePoint(cursor))
                        enterCard(s.Card);
                }
                if (IsSlotPointerEngaged(slots, s, cursor)) s.StopDismissGrace();
                else if (!s.IsDismissGraceRunning) s.RestartDismissGrace();
            }

            if (inside) occludedByHigherSlot = true;
        }

        return anyUnlocked;
    }

    /// <summary>Closes a slot whose dismiss grace expired, then restarts grace on disengaged ancestors.</summary>
    public static void ProcessDismissGrace(
        List<TSlot> slots, TSlot s, Action<TSlot> closeSlotAndUnpinnedDescendants)
    {
        s.StopDismissGrace();
        if (s.IsLocked || s.IsTransientNotice || s.IsDragging || !slots.Contains(s)) return;

        ScreenPoint cursor = PopupSlot.GetCursorPhysicalPoint();
        TrackPointerMovement(s, cursor);
        if (s.IsPointerInside && !IsPointerInsideSlot(s, cursor)) s.IsPointerInside = false;
        if (IsSlotPointerEngaged(slots, s, cursor)) return;

        TSlot? parent = s.Parent;
        closeSlotAndUnpinnedDescendants(s);
        for (TSlot? a = parent; a is not null; a = a.Parent)
        {
            if (!slots.Contains(a) || a.IsLocked || a.IsTransientNotice || IsSlotPointerEngaged(slots, a, cursor)) continue;
            ClearHover(a);
            a.RestartDismissGrace();
        }
    }

    /// <summary>Advances hover lock progress on a live slot and returns true when it just auto locked.</summary>
    public static bool AdvanceHoverLock(TSlot s, AppSettings settings)
    {
        if (!settings.AutoPinEnabled) { s.StopHoverLock(); s.Card.SetLockProgress(0); return false; }
        if (s.IsTransientNotice || s.IsLocked || s.IsDragging || !s.IsPointerInside) { s.StopHoverLock(); return false; }
        if (!IsPointerInsideSlot(s, PopupSlot.GetCursorPhysicalPoint())) { ClearHover(s); s.RestartDismissGrace(); return false; }

        double progress = LockProgress(s.HoverLockStopwatch.Elapsed, settings.HoverLockDelayMs);
        if (progress >= 1.0) { s.AutoLockedAtMs = Environment.TickCount64; s.SetLocked(true); return true; }
        s.Card.SetLockProgress(progress);
        return false;
    }

    private static bool IsSelfEngaged(TSlot slot, ScreenPoint cursor)
    {
        bool hasBounds = slot.Window.TryGetPhysicalBounds(out Rect bounds, out double dpiScale);
        bool isInside = hasBounds ? Contains(bounds, cursor) : slot.IsPointerInside;
        ScreenPoint origin = slot.Parent is null ? slot.InitialCursorPoint : slot.AnchorPoint;
        return PopupHoverTracker.IsSelfEngaged(slot.IsDragging, isInside, slot.HasPointerMoved, slot.HasPointerEntered,
            cursor, origin, hasBounds ? bounds : null, dpiScale);
    }

    private static void TrackPointerMovement(TSlot s, ScreenPoint cursor)
    {
        if (s.HasPointerMoved) return;
        s.Window.TryGetPhysicalBounds(out _, out double dpiScale);
        bool moved = false;
        UpdatePointerMovement(cursor, s.InitialCursorPoint, dpiScale, ref moved);
        s.HasPointerMoved = moved;
    }

    private static bool Contains(Rect bounds, ScreenPoint p) =>
        p.PhysicalX >= bounds.Left && p.PhysicalX <= bounds.Right &&
        p.PhysicalY >= bounds.Top && p.PhysicalY <= bounds.Bottom;
}
