using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace Unfold.UI;

internal static class PopupMotionHelper
{
    private const double EntranceOffsetY = 5.0;
    private const int EntranceOpacityMs = 140;
    private const int EntranceSlideMs = 155;
    private const double LockPulseScale = 1.09;
    private const int LockPulseHalfMs = 110;
    private const double LockShadowBoost = 0.22;

    internal static void PrepareEntrance(UIElement cardBorder, TranslateTransform slideTransform)
    {
        if (SystemParameters.ClientAreaAnimation)
        {
            cardBorder.Opacity = 0.0;
            slideTransform.Y = EntranceOffsetY;
            return;
        }

        cardBorder.Opacity = 1.0;
        slideTransform.Y = 0.0;
    }

    internal static void PlayEntrance(UIElement cardBorder, TranslateTransform slideTransform)
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            cardBorder.BeginAnimation(UIElement.OpacityProperty, null);
            slideTransform.BeginAnimation(TranslateTransform.YProperty, null);
            cardBorder.Opacity = 1.0;
            slideTransform.Y = 0.0;
            return;
        }

        cardBorder.Opacity = 1.0;
        slideTransform.Y = 0.0;

        var opacityAnim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(EntranceOpacityMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        var slideAnim = new DoubleAnimation(EntranceOffsetY, 0.0, TimeSpan.FromMilliseconds(EntranceSlideMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };

        cardBorder.BeginAnimation(UIElement.OpacityProperty, opacityAnim);
        slideTransform.BeginAnimation(TranslateTransform.YProperty, slideAnim);
    }

    public static void SetLockProgressVisual(Border sweepBorder, Border cardBorder, double progress01)
    {
        double p = Math.Clamp(progress01, 0.0, 1.0);
        if (p <= 0.001)
        {
            sweepBorder.Visibility = Visibility.Collapsed;
            sweepBorder.Clip = null;
            return;
        }

        sweepBorder.Visibility = Visibility.Visible;
        double width = cardBorder.ActualWidth;
        double height = cardBorder.ActualHeight;
        if (width > 0 && height > 0)
        {
            var clip = new RectangleGeometry(new Rect(0, 0, width * p, height));
            clip.Freeze();
            sweepBorder.Clip = clip;
            return;
        }

        sweepBorder.Clip = null;
    }

    internal static void PlayLockPulse(Border cardBorder, FrameworkElement lockButton)
    {
        if (!SystemParameters.ClientAreaAnimation) return;

        if (lockButton.RenderTransform is not ScaleTransform scaleTransform || scaleTransform.IsFrozen)
        {
            scaleTransform = new ScaleTransform(1.0, 1.0);
            lockButton.RenderTransform = scaleTransform;
        }

        lockButton.RenderTransformOrigin = new Point(0.5, 0.5);

        var scaleAnim = new DoubleAnimation(1.0, LockPulseScale, TimeSpan.FromMilliseconds(LockPulseHalfMs))
        {
            AutoReverse = true,
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        scaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        scaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);

        if (cardBorder.Effect is DropShadowEffect shadow)
        {
            if (shadow.IsFrozen)
            {
                shadow = shadow.Clone();
                cardBorder.Effect = shadow;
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

    internal static void UpdateRoundedClip(FrameworkElement element, double radius)
    {
        if (element.ActualWidth <= 0.0 || element.ActualHeight <= 0.0) return;

        var clip = new RectangleGeometry(new Rect(0.0, 0.0, element.ActualWidth, element.ActualHeight), radius, radius);
        clip.Freeze();
        element.Clip = clip;
    }
}
