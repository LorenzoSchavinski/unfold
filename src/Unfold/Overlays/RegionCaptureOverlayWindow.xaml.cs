using System;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Unfold.Capture;
using Unfold.Models;
using Drawing = System.Drawing;

namespace Unfold.Overlays;

public partial class RegionCaptureOverlayWindow : Window
{
    private const int MinSelectionPixels = 8;
    private const byte SelectionTintAlpha = 0x1F;
    // Stretch="Fill" ignores image DPI; 96 keeps one image pixel per device independent unit.
    private const double ImageDpi = 96.0;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    private static RegionCaptureOverlayWindow? _active;

    // Continuations run asynchronously so the caller never resumes inside an input handler before Close.
    private readonly TaskCompletionSource<RegionCaptureResult?> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly Drawing.Bitmap _frozenDesktop;
    private readonly Drawing.Rectangle _virtualScreen;
    private readonly string _sourceAppTitle;

    private Point _dragStart;
    private bool _isDragging;
    private bool _isCompleted;
    private bool _isClosed;

    private RegionCaptureOverlayWindow(
        ModePalette palette,
        Drawing.Bitmap frozenDesktop,
        Drawing.Rectangle virtualScreen,
        string sourceAppTitle)
    {
        InitializeComponent();
        _frozenDesktop = frozenDesktop;
        _virtualScreen = virtualScreen;
        _sourceAppTitle = sourceAppTitle;

        FrozenImage.Source = ToBitmapSource(frozenDesktop);
        SelectionBorder.Stroke = new SolidColorBrush(palette.AccentColor);
        Color tint = palette.AccentColor;
        tint.A = SelectionTintAlpha;
        SelectionBorder.Fill = new SolidColorBrush(tint);
        Root.SizeChanged += (_, e) => VeilGeometry.Rect = new Rect(e.NewSize);
    }

    public static bool IsOverlayActive => _active is not null;

    public static Task<RegionCaptureResult?> PickRegionAsync(UnfoldMode activeMode)
    {
        if (_active is not null)
        {
            _active.Cancel();
            return Task.FromResult<RegionCaptureResult?>(null);
        }

        // Read the title and freeze the desktop before the overlay exists, so neither sees it.
        string sourceAppTitle = NativeMethods.GetWindowTitle(NativeMethods.GetForegroundWindow());
        Drawing.Rectangle virtualScreen = System.Windows.Forms.SystemInformation.VirtualScreen;
        Drawing.Bitmap frozenDesktop = CaptureScreen(virtualScreen);

        RegionCaptureOverlayWindow overlay;
        try
        {
            overlay = new RegionCaptureOverlayWindow(
                ModeVisuals.Get(activeMode),
                frozenDesktop,
                virtualScreen,
                sourceAppTitle);
        }
        catch
        {
            frozenDesktop.Dispose();
            throw;
        }

        _active = overlay;
        try
        {
            overlay.Present();
        }
        catch
        {
            // Cancel clears _active, frees the bitmap, and closes the half shown window.
            overlay.Cancel();
            throw;
        }

        return overlay._completion.Task;
    }

    public static void CancelActive()
    {
        _active?.Cancel();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _dragStart = e.GetPosition(Root);
        _isDragging = CaptureMouse();
        if (!_isDragging)
        {
            return;
        }

        UpdateSelection(_dragStart);
        SelectionBorder.Visibility = Visibility.Visible;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_isDragging)
        {
            return;
        }

        UpdateSelection(e.GetPosition(Root));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_isDragging)
        {
            return;
        }

        _isDragging = false;
        Point dragEnd = e.GetPosition(Root);
        ReleaseMouseCapture();
        Complete(CreateResult(dragEnd));
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        // Capture taken away mid drag (e.g. by a system dialog) leaves no reliable end point.
        if (_isDragging)
        {
            _isDragging = false;
            Cancel();
        }
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        e.Handled = true;
        Cancel();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape)
        {
            return;
        }

        e.Handled = true;
        Cancel();
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        // Alt+Tab or the Windows key would otherwise leave the fullscreen topmost overlay stuck.
        // A drag in progress is handled by OnLostMouseCapture instead.
        if (!_isDragging)
        {
            Cancel();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        Complete(null);
        base.OnClosed(e);
    }

    private void Present()
    {
        IntPtr hWnd = new WindowInteropHelper(this).EnsureHandle();
        PlaceOverVirtualScreen(hWnd);
        Show();
        // A DPI change on first show can resize the window, so place it again like ModeToastWindow does.
        PlaceOverVirtualScreen(hWnd);
        Activate();
        Focus();
    }

    private void PlaceOverVirtualScreen(IntPtr hWnd)
    {
        // Physical placement avoids mixed DPI rounding; WPF then renders the whole window at one scale,
        // so the Fill-stretched screenshot stays pixel aligned with the real desktop.
        bool placed = NativeMethods.SetWindowPos(
            hWnd,
            IntPtr.Zero,
            _virtualScreen.Left,
            _virtualScreen.Top,
            _virtualScreen.Width,
            _virtualScreen.Height,
            SwpNoZOrder | SwpNoActivate);
        if (!placed)
        {
            throw new Win32Exception();
        }
    }

    private void UpdateSelection(Point current)
    {
        var selection = new Rect(_dragStart, current);
        CutoutGeometry.Rect = selection;
        Canvas.SetLeft(SelectionBorder, selection.X);
        Canvas.SetTop(SelectionBorder, selection.Y);
        SelectionBorder.Width = selection.Width;
        SelectionBorder.Height = selection.Height;
    }

    private RegionCaptureResult? CreateResult(Point dragEnd)
    {
        // PointToScreen returns physical pixels, which already accounts for the window's DPI scale.
        Point start = Root.PointToScreen(_dragStart);
        Point end = Root.PointToScreen(dragEnd);

        int left = ToBitmapX(Math.Floor(Math.Min(start.X, end.X)));
        int top = ToBitmapY(Math.Floor(Math.Min(start.Y, end.Y)));
        int right = ToBitmapX(Math.Ceiling(Math.Max(start.X, end.X)));
        int bottom = ToBitmapY(Math.Ceiling(Math.Max(start.Y, end.Y)));
        if (right - left < MinSelectionPixels || bottom - top < MinSelectionPixels)
        {
            return null;
        }

        Drawing.Rectangle physicalRect = Drawing.Rectangle.FromLTRB(left, top, right, bottom);
        var anchor = new ScreenPoint(
            _virtualScreen.Left + left + (physicalRect.Width / 2),
            _virtualScreen.Top + bottom);
        return new RegionCaptureResult(physicalRect, _frozenDesktop, anchor, _sourceAppTitle);
    }

    private int ToBitmapX(double screenX) =>
        Math.Clamp((int)screenX - _virtualScreen.Left, 0, _frozenDesktop.Width);

    private int ToBitmapY(double screenY) =>
        Math.Clamp((int)screenY - _virtualScreen.Top, 0, _frozenDesktop.Height);

    private void Cancel()
    {
        Complete(null);
    }

    private void Complete(RegionCaptureResult? result)
    {
        if (_isCompleted)
        {
            return;
        }

        _isCompleted = true;
        if (ReferenceEquals(_active, this))
        {
            _active = null;
        }

        // Release the frozen screen copy now; the closed window's visual tree would otherwise keep it alive until collected.
        FrozenImage.Source = null;

        // A result transfers bitmap ownership to the caller; otherwise the overlay owns and frees it.
        // Every exit (including Alt+F4 through OnClosed) funnels through this guarded method, so it is freed exactly once.
        if (result is null)
        {
            _frozenDesktop.Dispose();
        }

        _completion.SetResult(result);
        if (!_isClosed)
        {
            Close();
        }
    }

    private static Drawing.Bitmap CaptureScreen(Drawing.Rectangle bounds)
    {
        var bitmap = new Drawing.Bitmap(
            bounds.Width,
            bounds.Height,
            Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            using Drawing.Graphics graphics = Drawing.Graphics.FromImage(bitmap);
            graphics.CopyFromScreen(
                bounds.Left,
                bounds.Top,
                0,
                0,
                bounds.Size,
                Drawing.CopyPixelOperation.SourceCopy);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static BitmapSource ToBitmapSource(Drawing.Bitmap bitmap)
    {
        var bounds = new Drawing.Rectangle(0, 0, bitmap.Width, bitmap.Height);
        Drawing.Imaging.BitmapData data = bitmap.LockBits(
            bounds,
            Drawing.Imaging.ImageLockMode.ReadOnly,
            Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            // Bgr32 ignores the alpha byte, which screen copies do not reliably set to opaque.
            BitmapSource source = BitmapSource.Create(
                data.Width,
                data.Height,
                ImageDpi,
                ImageDpi,
                PixelFormats.Bgr32,
                null,
                data.Scan0,
                data.Stride * data.Height,
                data.Stride);
            source.Freeze();
            return source;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }
}
