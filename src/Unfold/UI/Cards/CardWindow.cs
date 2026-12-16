using System;
using System.Windows;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using Unfold.Capture;
using Unfold.Models;

namespace Unfold.UI;

internal sealed class CardWindow<T> : Window where T : LookupCard, new()
{
    public T Card { get; } = new();
    public int Depth { get; }

    public CardWindow(int depth)
    {
        Depth = depth;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowActivated = ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        UseLayoutRounding = true;
        Content = Card;
        SetBinding(WidthProperty, new Binding(nameof(Width)) { Source = Card, Mode = BindingMode.OneWay });
        PopupMotionHelper.PrepareEntrance(Card.Frame, Card.Frame.Slide);
        Loaded += OnWindowLoaded;
    }

    public bool TryGetPhysicalBounds(out Rect physicalBounds, out double dpiScale) =>
        PopupCardLayoutHelper.TryGetPhysicalBounds(this, out physicalBounds, out dpiScale);

    public bool ContainsPhysicalPoint(ScreenPoint point) =>
        PopupCardLayoutHelper.ContainsPhysicalPoint(this, point);

    // The shadow belongs to the hover grace area, but it must not intercept lookups.
    public bool ContainsVisiblePoint(ScreenPoint point)
    {
        if (!TryGetPhysicalBounds(out Rect bounds, out double dpi)) return false;
        Thickness margin = Card.Frame.Margin;
        return point.PhysicalX >= bounds.Left + margin.Left * dpi && point.PhysicalX <= bounds.Right - margin.Right * dpi &&
               point.PhysicalY >= bounds.Top + margin.Top * dpi && point.PhysicalY <= bounds.Bottom - margin.Bottom * dpi;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        NativeMethods.MakeNoActivateToolWindow(new WindowInteropHelper(this).Handle);
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnWindowLoaded;
        PopupMotionHelper.PlayEntrance(Card.Frame, Card.Frame.Slide);
    }
}
