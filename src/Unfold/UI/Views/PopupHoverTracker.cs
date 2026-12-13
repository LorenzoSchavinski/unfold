using System.Collections.Generic;
using System.Windows;
using Unfold.Models;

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
