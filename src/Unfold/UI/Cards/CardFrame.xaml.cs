using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using Unfold.Models;

namespace Unfold.UI;

public partial class CardFrame : Grid
{
    public CardFrame()
    {
        InitializeComponent();
        ClipHost.SizeChanged += (_, _) => PopupMotionHelper.UpdateRoundedClip(ClipHost);
    }
}

[ContentProperty(nameof(Body))]
public abstract class LookupCard : UserControl
{
    internal CardFrame Frame { get; } = new();
    public UIElement Heading { get => Frame.Heading.Child; set => Frame.Heading.Child = value; }
    public UIElement HeaderAction { get => Frame.HeaderAction.Child; set => Frame.HeaderAction.Child = value; }
    public UIElement FooterAction { get => Frame.FooterAction.Child; set => Frame.FooterAction.Child = value; }
    public UIElement SourceOptions { get => Frame.SourceOptions.Child; set => Frame.SourceOptions.Child = value; }
    protected bool IsPreview { get; private set; }
    public UIElement Body { get => Frame.Body.Child; set => Frame.Body.Child = value; }
    public bool IsLocked { get; private set; }
    protected bool IsNotice { get; set; }

    public event Action<LookupCard>? LockToggleRequested;
    public event Action<LookupCard>? SaveToggleRequested;
    public event EventHandler? RetrySaveRequested;
    public event Action<LookupCard>? ContentChanged;
    public event Action<LookupCard>? PointerEnteredCard;
    public event Action<LookupCard>? PointerLeftCard;
    public event Action? DragStarted;
    public event Action<ScreenPoint>? DragEnded;

    protected LookupCard()
    {
        Content = Frame;
        Focusable = false;
        UseLayoutRounding = true;
        Frame.Save.Click += (_, _) => SaveToggleRequested?.Invoke(this);
        Frame.Retry.Click += (_, _) => RetrySaveRequested?.Invoke(this, EventArgs.Empty);
        Frame.Pin.Click += (_, _) => LockToggleRequested?.Invoke(this);
        Frame.Surface.MouseEnter += (_, _) => PointerEnteredCard?.Invoke(this);
        Frame.Surface.MouseLeave += (_, _) => PointerLeftCard?.Invoke(this);
        Frame.Header.PreviewMouseLeftButtonDown += StartDrag;
    }

    protected void ApplyCardAppearance(AppearanceSettings appearance)
    {
        Width = appearance.PopupWidth;
        Resources["BodyFontSize"] = appearance.PopupFontSize;
        Resources["BodyLineHeight"] = Math.Round(appearance.PopupFontSize * 1.48);
        Resources["BodyFontWeight"] = ThemeApplicator.ParseFontWeight(appearance.PopupFontWeight);
        FontFamily = ThemeApplicator.CreateFontFamily(appearance.FontFamily);
    }

    internal static T Preview<T>(Decorator host) where T : LookupCard, new()
    {
        if (host.Child is T current) return current;
        var card = new T { IsPreview = true, IsHitTestVisible = false };
        card.Frame.HeaderActions.Visibility = card.Frame.FooterActions.Visibility = Visibility.Collapsed;
        KeyboardNavigation.SetTabNavigation(card, KeyboardNavigationMode.None);
        host.Child = card;
        return card;
    }

    public void SetSavedState(bool saved) => PopupCardLayoutHelper.ApplySaveButtonState(Frame.Save, saved);

    public void ShowWriteError(string? message)
    {
        Visibility before = Frame.WriteError.Visibility;
        PopupCardLayoutHelper.ApplyWriteError(Frame.WriteError, Frame.ErrorText, message);
        if (before != Frame.WriteError.Visibility) NotifyContentChanged();
    }

    public void ClearWriteError() => ShowWriteError(null);
    protected void NotifyContentChanged() => ContentChanged?.Invoke(this);

    public void SetLocked(bool locked)
    {
        PopupCardLayoutHelper.ApplyLockedChrome(Frame.Surface, Frame.Shadow, Frame.Pin, Frame.Sweep, locked, IsLocked);
        IsLocked = locked;
    }

    public void SetLockProgress(double progress) =>
        PopupMotionHelper.SetLockProgressVisual(Frame.Sweep, Frame.Surface, IsLocked ? 0 : progress);

    private void StartDrag(object sender, MouseButtonEventArgs e)
    {
        if (IsNotice || PopupCardLayoutHelper.IsInsideButton(e.OriginalSource as DependencyObject)
            || Window.GetWindow(this) is not Window window) return;
        DragStarted?.Invoke();
        try { window.DragMove(); }
        catch (InvalidOperationException) { }
        finally { DragEnded?.Invoke(PopupPositioner.GetWindowCenterPhysical(window)); }
    }
}
