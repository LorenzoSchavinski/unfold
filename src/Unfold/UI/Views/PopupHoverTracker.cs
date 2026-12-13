using System;
using System.Collections.Generic;
using System.Windows;
using Unfold.Models;
using Unfold.Storage;

namespace Unfold.UI;

internal static class PopupHoverTracker
{
    private const double AnchorZoneRadiusDip = 36.0;
    private const double CorridorPaddingDip = 12.0;

    public static bool IsDescendantOf(PopupSlot candidate, PopupSlot ancestor)
    {
        PopupSlot? current = candidate.Parent;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor)) return true;
            current = current.Parent;
        }

        return false;
    }

    internal static bool IsPointerInsideSlot(PopupSlot slot, ScreenPoint cursor) =>
        slot.Window.TryGetPhysicalBounds(out Rect bounds, out _)
            ? cursor.PhysicalX >= bounds.Left && cursor.PhysicalX <= bounds.Right &&
              cursor.PhysicalY >= bounds.Top && cursor.PhysicalY <= bounds.Bottom
            : slot.IsPointerInside;

    public static bool HasUnlockedSlot(IReadOnlyList<PopupSlot> slots)
    {
        for (int i = 0; i < slots.Count; i++)
            if (!slots[i].IsLocked && !slots[i].IsTransientNotice) return true;
        return false;
    }

    public static bool IsSlotPointerEngaged(IReadOnlyList<PopupSlot> slots, PopupSlot slot, ScreenPoint cursor)
    {
        if (IsSelfEngaged(slot, cursor)) return true;

        for (int i = 0; i < slots.Count; i++)
        {
            PopupSlot candidate = slots[i];
            if (!IsDescendantOf(candidate, slot)) continue;
            if (candidate.IsLocked || IsSelfEngaged(candidate, cursor)) return true;
        }

        return false;
    }

    public static bool SameTerm(PopupSlot s, string term)
    {
        string incoming = KnownWordsStore.NormalizeTerm(term);
        return incoming == KnownWordsStore.NormalizeTerm(s.Context.Term) ||
               incoming == KnownWordsStore.NormalizeTerm(s.Window.CurrentTerm);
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

    // Detach any surviving pinned child whose parent closed so it lives independently.
    public static void DetachOrphans(List<PopupSlot> slots)
    {
        for (int i = 0; i < slots.Count; i++)
            if (slots[i].Parent is { } p && !slots.Contains(p)) slots[i].DetachFromParent();
    }

    public static void BeginHover(PopupSlot s, LockMode mode)
    {
        s.HasPointerEntered = true;
        s.IsPointerInside = true;
        for (PopupSlot? cur = s; cur is not null; cur = cur.Parent) cur.StopDismissGrace();

        if (!s.IsLocked && !s.IsDragging && (mode == LockMode.HoverHold || mode == LockMode.Both)) s.StartHoverLock();
    }

    public static void ClearHover(PopupSlot s) { s.IsPointerInside = false; s.StopHoverLock(); s.Window.SetLockProgress(0); }

    /// <summary>Runs one cursor watch pass top-down and returns whether any unlocked slot remains.</summary>
    public static bool WatchPass(IReadOnlyList<PopupSlot> slots, Action<PopupCardWindow> enterCard)
    {
        ScreenPoint cursor = PopupSlot.GetCursorPhysicalPoint();
        bool anyUnlocked = false;
        bool occludedByHigherSlot = false;
        for (int i = slots.Count - 1; i >= 0; i--)
        {
            PopupSlot s = slots[i];
            bool inside = IsPointerInsideSlot(s, cursor);
            if (!s.IsLocked && !s.IsTransientNotice)
            {
                anyUnlocked = true;
                if (!s.IsDragging)
                {
                    if (s.IsPointerInside && !inside) ClearHover(s);
                    else if (!s.IsPointerInside && !occludedByHigherSlot && PopupWebSearchHelper.IsPointerInsideVisibleCard(s, cursor))
                        enterCard(s.Window);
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
        List<PopupSlot> slots, PopupSlot s, Action<PopupSlot> closeSlotAndUnpinnedDescendants)
    {
        if (s.IsLocked || s.IsTransientNotice || s.IsDragging || !slots.Contains(s)) return;

        ScreenPoint cursor = PopupSlot.GetCursorPhysicalPoint();
        if (s.IsPointerInside && !IsPointerInsideSlot(s, cursor)) s.IsPointerInside = false;
        if (IsSlotPointerEngaged(slots, s, cursor)) return;

        PopupSlot? parent = s.Parent;
        closeSlotAndUnpinnedDescendants(s);
        for (PopupSlot? a = parent; a is not null; a = a.Parent)
        {
            if (!slots.Contains(a) || a.IsLocked || a.IsTransientNotice || IsSlotPointerEngaged(slots, a, cursor)) continue;
            ClearHover(a);
            a.RestartDismissGrace();
        }
    }

    /// <summary>Advances hover lock progress on a live slot and returns true when it just auto locked.</summary>
    public static bool AdvanceHoverLock(PopupSlot s, int hoverLockDelayMs)
    {
        if (s.IsLocked || s.IsDragging || !s.IsPointerInside) { s.StopHoverLock(); return false; }
        if (!IsPointerInsideSlot(s, PopupSlot.GetCursorPhysicalPoint())) { ClearHover(s); s.RestartDismissGrace(); return false; }

        double progress = s.HoverLockStopwatch.Elapsed.TotalMilliseconds / Math.Max(1, hoverLockDelayMs);
        if (progress >= 1.0) { s.AutoLockedAtMs = Environment.TickCount64; s.SetLocked(true); return true; }
        s.Window.SetLockProgress(progress);
        return false;
    }

    private static bool IsSelfEngaged(PopupSlot slot, ScreenPoint cursor)
    {
        if (slot.IsDragging || IsPointerInsideSlot(slot, cursor)) return true;
        if (slot.HasPointerEntered) return false;

        bool hasBounds = slot.Window.TryGetPhysicalBounds(out Rect bounds, out double dpiScale);
        if (IsWithinAnchorZone(slot.AnchorPoint, cursor, dpiScale)) return true;
        if (!hasBounds) return false;

        return IsInSafeCorridor(slot.AnchorPoint, bounds, dpiScale, cursor);
    }

    private static bool IsWithinAnchorZone(ScreenPoint anchor, ScreenPoint cursor, double dpiScale)
    {
        double dx = cursor.PhysicalX - anchor.PhysicalX;
        double dy = cursor.PhysicalY - anchor.PhysicalY;
        double radius = AnchorZoneRadiusDip * dpiScale;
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
