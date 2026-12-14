using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using Unfold.Capture;
using Unfold.Models;

namespace Unfold.Overlays;

public partial class ModeToastWindow : Window
{
    private const double EdgePadding = 12.0;
    private const long WsExTransparent = 0x00000020L;

    private static readonly TimeSpan FadeInEnd = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan HoldEnd = FadeInEnd + TimeSpan.FromMilliseconds(920);
    private static readonly TimeSpan FadeOutEnd = HoldEnd + TimeSpan.FromMilliseconds(180);

    private static ModeToastWindow? _current;

    private ModeToastWindow(ModePalette palette, ModeOverlayTheme theme)
    {
        InitializeComponent();
        FontFamily = theme.FontFamily;
        Toast.Background = theme.ToastBackgroundBrush;
        Toast.BorderBrush = theme.ToastBorderBrush;
        CaptionText.Foreground = theme.ToastCaptionBrush;
        SealImage.Source = ModeIconFactory.CreateSealIcon(palette.Mode);
        ModeNameText.Text = palette.Label;
        ModeNameText.Foreground = theme.GetToastAccentBrush(palette);
    }

    public static void ShowModeChanged(UnfoldMode mode, ScreenPoint anchorPhysical, ModeOverlayTheme theme)
    {
        _current?.Close();
        var toast = new ModeToastWindow(ModeVisuals.Get(mode), theme);
        _current = toast;
        toast.Present(anchorPhysical);
    }

    protected override void OnClosed(EventArgs e)
    {
        // Detach the lifetime animation so a replaced toast never runs its Close callback again.
        Toast.BeginAnimation(OpacityProperty, null);
        if (ReferenceEquals(_current, this))
        {
            _current = null;
        }

        base.OnClosed(e);
    }

    private void Present(ScreenPoint anchor)
    {
        IntPtr hWnd = new WindowInteropHelper(this).EnsureHandle();
        // No-activate plus transparent ex-styles keep the toast from taking focus or swallowing clicks.
        NativeMethods.MakeNoActivateToolWindow(hWnd);
        long exStyle = NativeMethods.GetWindowLongPtr(hWnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        NativeMethods.SetWindowLongPtr(hWnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle | WsExTransparent));

        Toast.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Size size = Toast.DesiredSize;
        Place(hWnd, anchor, size);
        Show();
        // A DPI change on first show can shift the window, so place it again like PopupPositioner does.
        Place(hWnd, anchor, size);

        var lifetime = new DoubleAnimationUsingKeyFrames();
        lifetime.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        lifetime.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(FadeInEnd), new CubicEase { EasingMode = EasingMode.EaseOut }));
        lifetime.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(HoldEnd)));
        lifetime.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(FadeOutEnd), new CubicEase { EasingMode = EasingMode.EaseIn }));
        lifetime.Completed += (_, _) => Close();
        Toast.BeginAnimation(OpacityProperty, lifetime);
    }

    // Centers the toast on the spot where the switcher card appeared; the Toast margin is the shadow gutter.
    private void Place(IntPtr hWnd, ScreenPoint anchor, Size size) =>
        ModeOverlayTheme.PlaceWindowAtAnchor(
            hWnd,
            anchor,
            new Point(size.Width / 2.0, size.Height / 2.0),
            size,
            shadowMarginDip: Toast.Margin.Left,
            edgePaddingDip: EdgePadding);
}
