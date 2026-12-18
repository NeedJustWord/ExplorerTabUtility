using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Media;

namespace ExplorerTabUtility.UI.Behaviors;

public static class HoverBorder
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(HoverBorder),
            new PropertyMetadata(false, OnIsEnabledChanged));

    public static readonly DependencyProperty BorderBrushProperty =
        DependencyProperty.RegisterAttached(
            "BorderBrush",
            typeof(Brush),
            typeof(HoverBorder),
            new PropertyMetadata(Brushes.DarkSlateBlue));

    // Getter and setter methods
    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    public static Brush GetBorderBrush(DependencyObject element) => (Brush)element.GetValue(BorderBrushProperty);
    public static void SetBorderBrush(DependencyObject element, Brush? value) => element.SetValue(BorderBrushProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Border element) return;

        if ((bool)e.NewValue)
        {
            element.MouseEnter += OnMouseEnter;
            element.MouseLeave += OnMouseLeave;
        }
        else
        {
            element.MouseEnter -= OnMouseEnter;
            element.MouseLeave -= OnMouseLeave;
        }
    }

    private static void OnMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not Border border) return;

        // Apply hover effect
        var highlightBrush = GetBorderBrush(border);
        border.BorderBrush = highlightBrush;
        border.BorderThickness = new Thickness(1.25);
    }

    private static void OnMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not Border border) return;

        // Back to the values of the style, they may have changed with the theme
        border.ClearValue(Border.BorderBrushProperty);
        border.ClearValue(Border.BorderThicknessProperty);
    }
}