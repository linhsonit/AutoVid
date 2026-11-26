using System.Windows;

namespace AutoVeo.Helpers;

/// <summary>Attached properties used by the theme's TextBox template.</summary>
public static class TextBoxHelper
{
    public static readonly DependencyProperty WatermarkProperty =
        DependencyProperty.RegisterAttached("Watermark", typeof(string), typeof(TextBoxHelper), new PropertyMetadata(string.Empty));

    public static string GetWatermark(DependencyObject d) => (string)d.GetValue(WatermarkProperty);
    public static void SetWatermark(DependencyObject d, string value) => d.SetValue(WatermarkProperty, value);
}
