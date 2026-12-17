using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace Unfold.UI;

internal static class PopupMotionHelper
{
    private const int EntranceOpacityMs = 140;
    private const int EntranceSlideMs = 155;
    private const double EntranceSlideFromY = 5.0;
    private const double LockPulseScale = 1.09;
    private const int LockPulseHalfMs = 110;
    private const double LockShadowBoost = 0.22;

    // Fade and slide both run on CardShell, which also parents the shadow sibling, so the shadow moves with the card.
    // Text is soft while the Y offset is fractional on this layered window and sharpens once the slide ends at 0.
    internal static void PrepareEntrance(UIElement cardSurface, TranslateTransform slideTransform)
    {
        slideTransform.Y = 0.0;
        cardSurface.Opacity = SystemParameters.ClientAreaAnimation ? 0.0 : 1.0;
    }

    // Base Y is 0 and the slide uses FillBehavior.Stop, so no offset remains after the animation ends.
    internal static void PlayEntrance(UIElement cardSurface, TranslateTransform slideTransform)
    {
        slideTransform.Y = 0.0;
        cardSurface.Opacity = 1.0;
        if (!SystemParameters.ClientAreaAnimation)
        {
            cardSurface.BeginAnimation(UIElement.OpacityProperty, null);
            return;
        }

        var opacityAnim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(EntranceOpacityMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        cardSurface.BeginAnimation(UIElement.OpacityProperty, opacityAnim);

        var slideAnim = new DoubleAnimation(EntranceSlideFromY, 0.0, TimeSpan.FromMilliseconds(EntranceSlideMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        slideTransform.BeginAnimation(TranslateTransform.YProperty, slideAnim);
    }

    public static void SetLockProgressVisual(Border sweepBorder, Border cardBorder, double progress01)
    {
        double p = Math.Clamp(progress01, 0.0, 1.0);
        double width = cardBorder.ActualWidth;
        double midY = cardBorder.ActualHeight / 2;
        if (p <= 0 || width <= 0 || midY <= 0)
        {
            sweepBorder.Visibility = Visibility.Collapsed;
            sweepBorder.Clip = null;
            return;
        }

        // Reveal equal lengths of the upper and lower border from the left midpoint.
        double reach = (width + midY) * p * p * (3 - 2 * p);
        var clip = new StreamGeometry();
        using (var path = clip.Open())
        {
            path.BeginFigure(new Point(0, midY - reach), true, true);
            path.LineTo(new Point(reach, midY), false, false);
            path.LineTo(new Point(0, midY + reach), false, false);
        }
        clip.Freeze();
        sweepBorder.Clip = clip;
        sweepBorder.Visibility = Visibility.Visible;
    }

    internal static void PlayLockPulse(UIElement pinButton, Border shadowHost)
    {
        if (!SystemParameters.ClientAreaAnimation) return;

        if (pinButton.RenderTransform is not ScaleTransform scaleTransform || scaleTransform.IsFrozen)
        {
            scaleTransform = new ScaleTransform(1.0, 1.0);
            pinButton.RenderTransform = scaleTransform;
        }

        pinButton.RenderTransformOrigin = new Point(0.5, 0.5);

        var scaleAnim = new DoubleAnimation(1.0, LockPulseScale, TimeSpan.FromMilliseconds(LockPulseHalfMs))
        {
            AutoReverse = true,
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        scaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        scaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);

        if (shadowHost.Effect is DropShadowEffect shadow)
        {
            if (shadow.IsFrozen)
            {
                shadow = shadow.Clone();
                shadowHost.Effect = shadow;
            }

            double baseOpacity = shadow.ReadLocalValue(DropShadowEffect.OpacityProperty) is double local
                ? local
                : shadow.Opacity;
            var glowAnim = new DoubleAnimation(
                baseOpacity,
                Math.Min(1.0, baseOpacity + LockShadowBoost),
                TimeSpan.FromMilliseconds(LockPulseHalfMs))
            {
                AutoReverse = true,
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            shadow.BeginAnimation(DropShadowEffect.OpacityProperty, glowAnim);
        }
    }

    internal static void UpdateRoundedClip(FrameworkElement element)
    {
        if (element.ActualWidth <= 0.0 || element.ActualHeight <= 0.0) return;

        const double radius = 11.0;
        var clip = new RectangleGeometry(new Rect(0.0, 0.0, element.ActualWidth, element.ActualHeight), radius, radius);
        clip.Freeze();
        element.Clip = clip;
    }
}
