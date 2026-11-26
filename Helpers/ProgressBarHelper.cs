using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Animation;

namespace AutoVeo.Helpers;

/// <summary>Lets a ProgressBar fill smoothly (300 ms ease-out) instead of jumping to each new value.</summary>
public static class ProgressBarHelper
{
    public static readonly DependencyProperty AnimatedValueProperty =
        DependencyProperty.RegisterAttached("AnimatedValue", typeof(double), typeof(ProgressBarHelper), new PropertyMetadata(0.0, OnAnimatedValueChanged));

    public static double GetAnimatedValue(DependencyObject d) => (double)d.GetValue(AnimatedValueProperty);
    public static void SetAnimatedValue(DependencyObject d, double value) => d.SetValue(AnimatedValueProperty, value);

    private static void OnAnimatedValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not RangeBase bar) return;
        bar.BeginAnimation(RangeBase.ValueProperty, new DoubleAnimation((double)e.NewValue, TimeSpan.FromMilliseconds(300))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
    }
}
