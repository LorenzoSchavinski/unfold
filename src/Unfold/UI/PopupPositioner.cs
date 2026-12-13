using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Unfold.Capture;
using Unfold.Models;

namespace Unfold.UI;

internal static class PopupPositioner
{
    private const double RootOffsetX = 14.0;
    private const double RootOffsetY = 18.0;
    private const double CascadeHorizontalOverlap = 12.0;
    private const double CascadeVerticalStep = 14.0;
    private const double CardBorderMarginDip = 10.0;
    private const double SavedPinnedCascadeStep = 24.0;
    private const int SavedPinnedOverlapThresholdPx = 16;
    private const int SavedPinnedCascadeModulo = 6;
    private const double DefaultCardWidth = 348.0;
    private const double EstimatedInitialCardHeight = 140.0;

    internal static void ShowRoot(PopupCardWindow window, ScreenPoint anchor)
    {
        ArgumentNullException.ThrowIfNull(window);

        window.WindowStartupLocation = WindowStartupLocation.Manual;
        IntPtr hWnd = new WindowInteropHelper(window).EnsureHandle();
        PositionRootAtHandle(window, hWnd, anchor);

        window.Show();
        window.UpdateLayout();
        PositionRootAtHandle(window, hWnd, anchor);
    }

    internal static void ShowChild(
        PopupCardWindow parentWindow,
        PopupCardWindow childWindow,
        ScreenPoint anchor)
    {
        ArgumentNullException.ThrowIfNull(parentWindow);
        ArgumentNullException.ThrowIfNull(childWindow);

        childWindow.WindowStartupLocation = WindowStartupLocation.Manual;
        IntPtr childHwnd = new WindowInteropHelper(childWindow).EnsureHandle();
        PositionChildAtHandle(parentWindow, childWindow, childHwnd, anchor);

        childWindow.Show();
        childWindow.UpdateLayout();
        PositionChildAtHandle(parentWindow, childWindow, childHwnd, anchor);
    }

    public static ScreenPoint GetWindowTopLeftPhysical(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        IntPtr hWnd = new WindowInteropHelper(window).Handle;
        if (hWnd != IntPtr.Zero && NativeMethods.GetWindowRect(hWnd, out NativeMethods.RECT rect))
        {
            return new ScreenPoint(rect.Left, rect.Top);
        }

        DpiScale dpi = VisualTreeHelper.GetDpi(window);
        double left = double.IsNaN(window.Left) ? 0.0 : window.Left;
        double top = double.IsNaN(window.Top) ? 0.0 : window.Top;
        return new ScreenPoint(
            (int)Math.Round(left * dpi.DpiScaleX),
            (int)Math.Round(top * dpi.DpiScaleY));
    }

    public static ScreenPoint GetWindowCenterPhysical(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        IntPtr hWnd = new WindowInteropHelper(window).Handle;
        if (hWnd != IntPtr.Zero && NativeMethods.GetWindowRect(hWnd, out NativeMethods.RECT rect))
        {
            return new ScreenPoint((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2);
        }

        DpiScale dpi = VisualTreeHelper.GetDpi(window);
        double left = double.IsNaN(window.Left) ? 0.0 : window.Left;
        double top = double.IsNaN(window.Top) ? 0.0 : window.Top;
        double centerX = left + (window.ActualWidth / 2.0);
        double centerY = top + (window.ActualHeight / 2.0);
        return new ScreenPoint(
            (int)Math.Round(centerX * dpi.DpiScaleX),
            (int)Math.Round(centerY * dpi.DpiScaleY));
    }

    public static void ShowSavedPinned(
        PopupCardWindow window,
        ScreenPoint anchor,
        int cascadeIndex,
        IReadOnlyList<ScreenPoint>? existingTopLefts = null)
    {
        ArgumentNullException.ThrowIfNull(window);

        int step = ((cascadeIndex % SavedPinnedCascadeModulo) + SavedPinnedCascadeModulo) % SavedPinnedCascadeModulo;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        IntPtr hWnd = new WindowInteropHelper(window).EnsureHandle();
        PositionSavedPinnedAtHandle(window, hWnd, anchor, step, existingTopLefts);

        window.Show();
        ClampToMonitor(window, anchor);
    }

    internal static void ClampToMonitor(PopupCardWindow window, ScreenPoint referencePoint)
    {
        ArgumentNullException.ThrowIfNull(window);

        IntPtr hWnd = new WindowInteropHelper(window).Handle;
        if (hWnd == IntPtr.Zero)
        {
            return;
        }

        window.UpdateLayout();

        (NativeMethods.RECT workArea, double scaleX, double scaleY) =
            NativeMethods.GetMonitorMetricsAtPoint(referencePoint.PhysicalX, referencePoint.PhysicalY);

        NativeMethods.RECT rect = NativeMethods.GetWindowRectPhysical(hWnd);
        (int width, int height) = GetPhysicalSize(window, rect, scaleX, scaleY);

        int clampedX = ClampCoordinate(rect.Left, workArea.Left, workArea.Right - width);
        int clampedY = ClampCoordinate(rect.Top, workArea.Top, workArea.Bottom - height);

        if (clampedX != rect.Left || clampedY != rect.Top)
        {
            NativeMethods.MoveWindowPhysical(hWnd, clampedX, clampedY);
        }
    }

    private static void PositionRootAtHandle(PopupCardWindow window, IntPtr hWnd, ScreenPoint anchor)
    {
        if (hWnd == IntPtr.Zero)
        {
            return;
        }

        (NativeMethods.RECT workArea, double scaleX, double scaleY) =
            NativeMethods.GetMonitorMetricsAtPoint(anchor.PhysicalX, anchor.PhysicalY);

        NativeMethods.RECT rect = NativeMethods.GetWindowRectPhysical(hWnd);
        (int width, int height) = GetPhysicalSize(window, rect, scaleX, scaleY);

        int desiredX = anchor.PhysicalX + (int)Math.Round(RootOffsetX * scaleX);
        int desiredY = anchor.PhysicalY + (int)Math.Round(RootOffsetY * scaleY);

        int clampedX = ClampCoordinate(desiredX, workArea.Left, workArea.Right - width);
        int clampedY = ClampCoordinate(desiredY, workArea.Top, workArea.Bottom - height);

        NativeMethods.MoveWindowPhysical(hWnd, clampedX, clampedY);
    }

    private static void PositionSavedPinnedAtHandle(
        PopupCardWindow window,
        IntPtr hWnd,
        ScreenPoint anchor,
        int cascadeStep,
        IReadOnlyList<ScreenPoint>? existingTopLefts)
    {
        if (hWnd == IntPtr.Zero)
        {
            return;
        }

        (NativeMethods.RECT workArea, double scaleX, double scaleY) =
            NativeMethods.GetMonitorMetricsAtPoint(anchor.PhysicalX, anchor.PhysicalY);

        NativeMethods.RECT rect = NativeMethods.GetWindowRectPhysical(hWnd);
        (int width, int height) = GetPhysicalSize(window, rect, scaleX, scaleY);

        int baseX = anchor.PhysicalX - (int)Math.Round(CardBorderMarginDip * scaleX);
        int baseY = anchor.PhysicalY - (int)Math.Round(CardBorderMarginDip * scaleY);
        int clampedBaseX = ClampCoordinate(baseX, workArea.Left, workArea.Right - width);
        int clampedBaseY = ClampCoordinate(baseY, workArea.Top, workArea.Bottom - height);

        int desiredX = baseX;
        int desiredY = baseY;
        if (cascadeStep > 0 && HasNearbyWindow(existingTopLefts, clampedBaseX, clampedBaseY))
        {
            desiredX = baseX + (int)Math.Round(cascadeStep * SavedPinnedCascadeStep * scaleX);
            desiredY = baseY + (int)Math.Round(cascadeStep * SavedPinnedCascadeStep * scaleY);
        }

        int clampedX = ClampCoordinate(desiredX, workArea.Left, workArea.Right - width);
        int clampedY = ClampCoordinate(desiredY, workArea.Top, workArea.Bottom - height);

        NativeMethods.MoveWindowPhysical(hWnd, clampedX, clampedY);
    }

    private static bool HasNearbyWindow(IReadOnlyList<ScreenPoint>? existingTopLefts, int targetX, int targetY)
    {
        if (existingTopLefts is null)
        {
            return false;
        }

        for (int i = 0; i < existingTopLefts.Count; i++)
        {
            ScreenPoint existing = existingTopLefts[i];
            if (Math.Abs(existing.PhysicalX - targetX) <= SavedPinnedOverlapThresholdPx &&
                Math.Abs(existing.PhysicalY - targetY) <= SavedPinnedOverlapThresholdPx)
            {
                return true;
            }
        }

        return false;
    }

    private static void PositionChildAtHandle(
        PopupCardWindow parentWindow,
        PopupCardWindow childWindow,
        IntPtr childHwnd,
        ScreenPoint anchor)
    {
        if (childHwnd == IntPtr.Zero)
        {
            return;
        }

        (NativeMethods.RECT workArea, double scaleX, double scaleY) =
            NativeMethods.GetMonitorMetricsAtPoint(anchor.PhysicalX, anchor.PhysicalY);

        IntPtr parentHwnd = new WindowInteropHelper(parentWindow).Handle;
        NativeMethods.RECT parentRect = parentHwnd != IntPtr.Zero
            ? NativeMethods.GetWindowRectPhysical(parentHwnd)
            : default;
        (int parentWidth, _) = GetPhysicalSize(parentWindow, parentRect, scaleX, scaleY);

        int parentLeft = parentRect.Left;
        int parentTop = parentRect.Top;
        int parentRight = parentRect.Right > parentRect.Left
            ? parentRect.Right
            : parentLeft + parentWidth;

        NativeMethods.RECT childRect = NativeMethods.GetWindowRectPhysical(childHwnd);
        (int childWidth, int childHeight) = GetPhysicalSize(childWindow, childRect, scaleX, scaleY);

        int overlapX = (int)Math.Round(CascadeHorizontalOverlap * scaleX);
        int stepY = (int)Math.Round(CascadeVerticalStep * scaleY);

        int rightCandidate = parentRight - overlapX;
        int leftCandidate = parentLeft - childWidth + overlapX;

        int desiredX = rightCandidate + childWidth <= workArea.Right
            ? rightCandidate
            : leftCandidate;
        int desiredY = parentTop + stepY;

        int clampedX = ClampCoordinate(desiredX, workArea.Left, workArea.Right - childWidth);
        int clampedY = ClampCoordinate(desiredY, workArea.Top, workArea.Bottom - childHeight);

        NativeMethods.MoveWindowPhysical(childHwnd, clampedX, clampedY);
    }

    private static (int Width, int Height) GetPhysicalSize(
        PopupCardWindow window,
        NativeMethods.RECT rect,
        double scaleX,
        double scaleY)
    {
        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;

        if (width <= 0)
        {
            double logicalWidth = window.ActualWidth > 0
                ? window.ActualWidth
                : (!double.IsNaN(window.Width) && window.Width > 0 ? window.Width : DefaultCardWidth);
            width = (int)Math.Round(logicalWidth * scaleX);
        }

        if (height <= 0)
        {
            double logicalHeight = window.ActualHeight > 0
                ? window.ActualHeight
                : EstimatedInitialCardHeight;
            height = (int)Math.Round(logicalHeight * scaleY);
        }

        return (width, height);
    }

    private static int ClampCoordinate(int value, int min, int max)
    {
        if (max < min)
        {
            return min;
        }

        return Math.Clamp(value, min, max);
    }
}
