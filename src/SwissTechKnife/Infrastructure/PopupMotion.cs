using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace SwissTechKnife.Infrastructure
{
    /// <summary>How every popup card comes and goes: the scrim fades, the card fades, grows and rises.</summary>
    internal static class PopupMotion
    {
        public static void Animate(FrameworkElement owner, Border scrim, Border card, ScaleTransform scale, TranslateTransform move, bool show, Action onDone = null)
        {
            var ease = (IEasingFunction)owner.FindResource(show ? "Ease.Emphasized" : "Ease.Out");
            var duration = (Duration)owner.FindResource(show ? "Motion.Slow" : "Motion.Normal");
            var fade = new DoubleAnimation(show ? 1 : 0, duration) { EasingFunction = ease };
            if (onDone != null)
            {
                fade.Completed += (s, e) => onDone();
            }
            scrim.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(show ? 1 : 0, duration));
            card.BeginAnimation(UIElement.OpacityProperty, fade);
            var size = new DoubleAnimation(show ? 1 : 0.97, duration) { EasingFunction = ease };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, size);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, size);
            move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(show ? 0 : 6, duration) { EasingFunction = ease });
        }
    }
}
