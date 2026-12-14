using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Unfold.Capture;
using Unfold.Models;

namespace Unfold.Overlays;

public partial class ModeSwitcherWindow : Window
{
    private const double RowHeight = 50.0;
    private const double SheetWidth = 196.0;
    private const double SealSize = 27.0;
    private const double SealCenterX = 27.0;
    private const double LabelLeft = 66.0;
    private const double LabelFontSize = 15.0;
    private const double DividerThickness = 0.8;
    private const double ChosenSealScale = 1.07;
    private const double ExitScale = 0.96;
    private const long HoldCommitThresholdMs = 220;
    private const int PointerMoveThresholdPx = 4;
    private const int FlickDeadzonePx = 6;
    private const double FlickRowTravelPx = 40.0;
    private const string IdleHint = "Move up or down · Release or click";

    private static readonly TimeSpan FlickSampleInterval = TimeSpan.FromMilliseconds(20);
    private static readonly Duration GlideDuration = TimeSpan.FromMilliseconds(210);
    private static readonly Duration EntranceScaleDuration = TimeSpan.FromMilliseconds(220);
    private static readonly Duration EntranceFadeDuration = TimeSpan.FromMilliseconds(90);
    private static readonly Duration ExitDuration = TimeSpan.FromMilliseconds(120);
    private static readonly IEasingFunction GlideEase = Frozen(new CubicEase { EasingMode = EasingMode.EaseOut });
    private static readonly IEasingFunction EntranceEase = Frozen(new BackEase { Amplitude = 0.3, EasingMode = EasingMode.EaseOut });
    private static readonly IEasingFunction ExitEase = Frozen(new CubicEase { EasingMode = EasingMode.EaseIn });

    // Lens gradient geometry from the prototype; the colors come from ModeOverlayTheme.
    private const double DarkGlassMidOffset = 0.52;
    private const double LightGlassMidOffset = 0.58;
    private const double RimMidOffset = 0.5;
    private static readonly Point DarkGlassEnd = new(0.08, 1);
    private static readonly Point LightGlassEnd = new(0.07, 1);
    private static readonly Point RimEnd = new(0.05, 1);

    private readonly ModeOverlayTheme _theme;
    private readonly List<Row> _rows = new();
    private readonly GradientStop _glassTop;
    private readonly GradientStop _glassMid;
    private readonly GradientStop _glassBottom;
    private readonly GradientStop _rimTop;
    private readonly GradientStop _rimMid;
    private readonly GradientStop _rimBottom;
    private readonly SolidColorBrush _centerLineBrush;

    private int _highlighted;
    private int _openRow;
    private ScreenPoint? _openCursorPhysical;
    private DispatcherTimer? _flickTimer;
    private long _openedAtMs;
    private bool _openedViaHoldKey;
    private bool _selectionTouched;
    private bool _closing;

    public event Action<UnfoldMode, ScreenPoint>? ModeCommitted;
    public event Action? Dismissed;

    public ModeSwitcherWindow(UnfoldMode currentMode, ModeOverlayTheme theme)
    {
        InitializeComponent();
        _theme = theme;
        FontFamily = theme.FontFamily;
        _theme.ApplyToSwitcherResources(Resources);

        IReadOnlyList<ModePalette> palettes = ModeVisuals.All;
        _highlighted = IndexOf(palettes, currentMode);

        ModeHighlightColors highlight = _theme.GetHighlightColors(palettes[_highlighted]);
        _glassTop = new GradientStop(highlight.GlassTop, 0);
        _glassMid = new GradientStop(highlight.GlassMid, theme.IsLight ? LightGlassMidOffset : DarkGlassMidOffset);
        _glassBottom = new GradientStop(highlight.GlassBottom, 1);
        _rimTop = new GradientStop(highlight.RimTop, 0);
        _rimMid = new GradientStop(highlight.RimMid, RimMidOffset);
        _rimBottom = new GradientStop(highlight.RimBottom, 1);
        _centerLineBrush = new SolidColorBrush(highlight.CenterLine);

        PlateGlass.Background = new LinearGradientBrush(
            new GradientStopCollection { _glassTop, _glassMid, _glassBottom },
            new Point(0, 0),
            theme.IsLight ? LightGlassEnd : DarkGlassEnd);
        PlateGlass.BorderBrush = new LinearGradientBrush(
            new GradientStopCollection { _rimTop, _rimMid, _rimBottom }, new Point(0, 0), RimEnd);
        PlateCenterLine.Fill = _centerLineBrush;
        PlateOffset.Y = _highlighted * RowHeight;

        BuildRows(palettes, highlight.ChosenText);
        BuildDividers(palettes.Count);
        HintText.Text = IdleHint;
    }

    public void OpenAt(ScreenPoint cursorPhysical, bool openedViaHoldKey)
    {
        _openCursorPhysical = cursorPhysical;
        _openRow = _highlighted;
        _openedViaHoldKey = openedViaHoldKey;
        _openedAtMs = Environment.TickCount64;

        Root.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Size windowSize = Root.DesiredSize;
        Thickness margin = Root.Margin;
        double innerWidth = Math.Ceiling(windowSize.Width - margin.Left - margin.Right);
        double innerHeight = windowSize.Height - margin.Top - margin.Bottom;
        // Lock the initial width so shortening HintText on first hover does not shrink and shift the window.
        Root.MinWidth = innerWidth;
        windowSize = new Size(innerWidth + margin.Left + margin.Right, windowSize.Height);

        double rowCenterY = (_highlighted + 0.5) * RowHeight;
        Point anchor = new(windowSize.Width / 2.0, margin.Top + rowCenterY);

        // Grow out of the highlighted row so the entrance blooms from under the cursor.
        Root.RenderTransformOrigin = new Point(0.5, rowCenterY / innerHeight);

        IntPtr hWnd = new WindowInteropHelper(this).EnsureHandle();
        PlaceAtCursor(hWnd, cursorPhysical, anchor, windowSize);
        Show();
        Activate();
        // A DPI change on first show can shift the window, so place it again like PopupPositioner does.
        PlaceAtCursor(hWnd, cursorPhysical, anchor, windowSize);

        Root.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, EntranceFadeDuration));
        RootScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, EntranceScaleDuration) { EasingFunction = EntranceEase });
        RootScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, EntranceScaleDuration) { EasingFunction = EntranceEase });

        if (openedViaHoldKey)
        {
            // A fast flick can leave the window before WPF sees a move, so poll the cursor.
            _flickTimer = new DispatcherTimer(FlickSampleInterval, DispatcherPriority.Input, (_, _) => TrackFlick(), Dispatcher);
        }
    }

    public bool ContainsPhysicalPoint(ScreenPoint point)
    {
        if (!IsLoaded || !IsVisible || PresentationSource.FromVisual(this)?.CompositionTarget is not { } target)
        {
            return false;
        }

        Rect bounds = new(PointToScreen(new Point(0, 0)), target.TransformToDevice.Transform(new Vector(ActualWidth, ActualHeight)));
        return bounds.Contains(point.PhysicalX, point.PhysicalY);
    }

    public void HandleTriggerKeyReleased()
    {
        if (_closing || !_openedViaHoldKey)
        {
            return;
        }

        // The last tick can be one interval stale.
        TrackFlick();
        _openedViaHoldKey = false;
        _flickTimer?.Stop();
        bool heldLongEnough = Environment.TickCount64 - _openedAtMs >= HoldCommitThresholdMs;
        if (_selectionTouched || heldLongEnough)
        {
            Commit(_highlighted);
        }
    }

    public void Cancel()
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        _flickTimer?.Stop();
        Dismissed?.Invoke();
        PlayExit();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_closing || _openCursorPhysical is null)
        {
            return;
        }

        // Ignore the synthetic move WPF raises when the window appears under a still cursor.
        if (!_selectionTouched)
        {
            Point screen = PointToScreen(e.GetPosition(this));
            if (Math.Abs(screen.X - _openCursorPhysical.PhysicalX) < PointerMoveThresholdPx &&
                Math.Abs(screen.Y - _openCursorPhysical.PhysicalY) < PointerMoveThresholdPx)
            {
                return;
            }

            _selectionTouched = true;
        }

        MoveHighlight(RowAt(e.GetPosition(Sheet).Y));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_closing)
        {
            return;
        }

        Point position = e.GetPosition(Sheet);
        if (position.X < 0 || position.Y < 0 || position.X > Sheet.ActualWidth || position.Y >= Sheet.ActualHeight)
        {
            return;
        }

        Commit(RowAt(position.Y));
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (_closing)
        {
            return;
        }

        // The trigger chord may still hold Alt, which reroutes keys through SystemKey.
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        switch (key)
        {
            case Key.Up:
                Step(-1);
                break;
            case Key.Down:
                Step(1);
                break;
            case Key.Enter:
            case Key.Space:
                Commit(_highlighted);
                break;
            case Key.Escape:
                Cancel();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        Cancel();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _flickTimer?.Stop();
        if (_closing)
        {
            return;
        }

        _closing = true;
        Dismissed?.Invoke();
    }

    private void TrackFlick()
    {
        if (_closing || _openCursorPhysical is null || !NativeMethods.GetCursorPos(out NativeMethods.POINT cursor))
        {
            return;
        }

        // Inside the window OnMouseMove owns the highlight.
        int dy = cursor.Y - _openCursorPhysical.PhysicalY;
        if (Math.Abs(dy) <= FlickDeadzonePx || ContainsPhysicalPoint(new ScreenPoint(cursor.X, cursor.Y)))
        {
            return;
        }

        // The first row step is immediate past the deadzone; each further FlickRowTravelPx adds one.
        int steps = Math.Sign(dy) * (1 + (int)((Math.Abs(dy) - FlickDeadzonePx) / FlickRowTravelPx));
        _selectionTouched = true;
        MoveHighlight(Math.Clamp(_openRow + steps, 0, _rows.Count - 1));
    }

    private void Step(int delta)
    {
        _selectionTouched = true;
        MoveHighlight(Math.Clamp(_highlighted + delta, 0, _rows.Count - 1));
    }

    private void Commit(int index)
    {
        if (_closing)
        {
            return;
        }

        MoveHighlight(index);
        _closing = true;
        _flickTimer?.Stop();
        // Read before PlayExit closes the window and its presentation source goes away.
        ScreenPoint cardCenter = GetCardCenterPhysical();
        ModeCommitted?.Invoke(_rows[_highlighted].Palette.Mode, cardCenter);
        PlayExit();
    }

    // PointToScreen throws without a presentation source, so fall back to the open cursor the card was centered on.
    private ScreenPoint GetCardCenterPhysical()
    {
        if (PresentationSource.FromVisual(this) is null)
        {
            return _openCursorPhysical ?? new ScreenPoint(0, 0);
        }

        Point center = PointToScreen(new Point(ActualWidth / 2.0, Root.Margin.Top + (_rows.Count * RowHeight / 2.0)));
        return new ScreenPoint((int)Math.Round(center.X), (int)Math.Round(center.Y));
    }

    private void MoveHighlight(int index)
    {
        if (index == _highlighted)
        {
            return;
        }

        Row previous = _rows[_highlighted];
        Row next = _rows[index];
        _highlighted = index;

        Glide(PlateOffset, TranslateTransform.YProperty, index * RowHeight);
        ModeHighlightColors highlight = _theme.GetHighlightColors(next.Palette);
        Glide(_glassTop, GradientStop.ColorProperty, highlight.GlassTop);
        Glide(_glassMid, GradientStop.ColorProperty, highlight.GlassMid);
        Glide(_glassBottom, GradientStop.ColorProperty, highlight.GlassBottom);
        Glide(_rimTop, GradientStop.ColorProperty, highlight.RimTop);
        Glide(_rimMid, GradientStop.ColorProperty, highlight.RimMid);
        Glide(_rimBottom, GradientStop.ColorProperty, highlight.RimBottom);
        Glide(_centerLineBrush, SolidColorBrush.ColorProperty, highlight.CenterLine);

        GlideRow(previous, 1.0, _theme.IdleRowTextColor);
        previous.Label.FontWeight = FontWeights.Normal;
        GlideRow(next, ChosenSealScale, highlight.ChosenText);
        next.Label.FontWeight = FontWeights.SemiBold;
        HintText.Text = $"Release or click for {next.Palette.Label}";
    }

    // Labels change weight and color only; scaling text with a transform blurs the glyphs.
    private static void GlideRow(Row row, double sealScale, Color text)
    {
        Glide(row.SealScale, ScaleTransform.ScaleXProperty, sealScale);
        Glide(row.SealScale, ScaleTransform.ScaleYProperty, sealScale);
        Glide(row.LabelBrush, SolidColorBrush.ColorProperty, text);
    }

    private void PlayExit()
    {
        var fade = new DoubleAnimation(0.0, ExitDuration) { EasingFunction = ExitEase };
        fade.Completed += (_, _) => Close();
        Root.BeginAnimation(OpacityProperty, fade);
        RootScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(ExitScale, ExitDuration) { EasingFunction = ExitEase });
        RootScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(ExitScale, ExitDuration) { EasingFunction = ExitEase });
    }

    private void BuildRows(IReadOnlyList<ModePalette> palettes, Color chosenText)
    {
        for (int i = 0; i < palettes.Count; i++)
        {
            ModePalette palette = palettes[i];
            bool chosen = i == _highlighted;
            double sealScale = chosen ? ChosenSealScale : 1.0;
            var sealTransform = new ScaleTransform(sealScale, sealScale);
            var labelBrush = new SolidColorBrush(chosen ? chosenText : _theme.IdleRowTextColor);

            var seal = new Image
            {
                Source = ModeIconFactory.CreateSealIcon(palette.Mode),
                Width = SealSize,
                Height = SealSize,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(SealCenterX - (SealSize / 2.0), 0, 0, 0),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = sealTransform,
            };
            var label = new TextBlock
            {
                Text = palette.Label,
                FontSize = LabelFontSize,
                FontWeight = chosen ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = labelBrush,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(LabelLeft, 0, 0, 0),
            };

            var cell = new Grid { Height = RowHeight };
            cell.Children.Add(seal);
            cell.Children.Add(label);
            Rows.Children.Add(cell);
            _rows.Add(new Row(palette, sealTransform, label, labelBrush));
        }
    }

    private void BuildDividers(int rowCount)
    {
        for (int i = 1; i < rowCount; i++)
        {
            var divider = new Rectangle { Width = SheetWidth, Height = DividerThickness, Fill = _theme.DividerBrush };
            Canvas.SetTop(divider, (i * RowHeight) - (DividerThickness / 2.0));
            Dividers.Children.Add(divider);
        }
    }

    // The transparent margin around the card holds the backing sheets and shadow; passing it as both the
    // shadow margin and the edge padding keeps the whole window inside the work area, as before.
    private void PlaceAtCursor(IntPtr hWnd, ScreenPoint cursorPhysical, Point anchor, Size windowSize) =>
        ModeOverlayTheme.PlaceWindowAtAnchor(hWnd, cursorPhysical, anchor, windowSize, Root.Margin.Left, Root.Margin.Left);

    private int RowAt(double sheetY) => Math.Clamp((int)Math.Floor(sheetY / RowHeight), 0, _rows.Count - 1);

    private static int IndexOf(IReadOnlyList<ModePalette> palettes, UnfoldMode mode)
    {
        for (int i = 0; i < palettes.Count; i++)
        {
            if (palettes[i].Mode == mode)
            {
                return i;
            }
        }

        throw new ArgumentOutOfRangeException(nameof(mode), mode, "ModeVisuals.All has no palette for this mode.");
    }

    private static void Glide(Animatable target, DependencyProperty property, double to) =>
        target.BeginAnimation(property, new DoubleAnimation(to, GlideDuration) { EasingFunction = GlideEase });

    private static void Glide(Animatable target, DependencyProperty property, Color to) =>
        target.BeginAnimation(property, new ColorAnimation(to, GlideDuration) { EasingFunction = GlideEase });

    private static IEasingFunction Frozen(EasingFunctionBase ease)
    {
        ease.Freeze();
        return ease;
    }

    private sealed record Row(ModePalette Palette, ScaleTransform SealScale, TextBlock Label, SolidColorBrush LabelBrush);
}
