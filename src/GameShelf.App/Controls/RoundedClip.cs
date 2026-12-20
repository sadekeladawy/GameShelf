using System.Windows;
using System.Windows.Media;

namespace GameShelf.App.Controls;

/// <summary>
/// Reusable attached property that clips a FrameworkElement's inner content cleanly to a
/// rounded RectangleGeometry (bound to ActualWidth / ActualHeight). Always apply this to the
/// INNER content container inside a rounded Border (with radius = CornerRadius - BorderThickness)
/// so the outer 1px border renders crisply without half-pixel clipping seams on any DPI.
/// </summary>
public static class RoundedClip
{
    public static readonly DependencyProperty RadiusProperty =
        DependencyProperty.RegisterAttached(
            "Radius",
            typeof(double),
            typeof(RoundedClip),
            new PropertyMetadata(0.0, OnRadiusChanged));

    public static double GetRadius(DependencyObject obj) => (double)obj.GetValue(RadiusProperty);
    public static void SetRadius(DependencyObject obj, double value) => obj.SetValue(RadiusProperty, value);

    private static void OnRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe) return;

        fe.SizeChanged -= OnElementSizeChanged;
        fe.Loaded -= OnElementLoaded;

        if ((double)e.NewValue > 0)
        {
            fe.SizeChanged += OnElementSizeChanged;
            fe.Loaded += OnElementLoaded;
            UpdateClip(fe);
        }
        else
        {
            fe.Clip = null;
        }
    }

    private static void OnElementLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe) UpdateClip(fe);
    }

    private static void OnElementSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement fe) UpdateClip(fe);
    }

    private static void UpdateClip(FrameworkElement fe)
    {
        double r = GetRadius(fe);
        if (r <= 0 || fe.ActualWidth <= 0 || fe.ActualHeight <= 0) return;

        var geom = new RectangleGeometry(new Rect(0, 0, fe.ActualWidth, fe.ActualHeight), r, r);
        geom.Freeze();
        fe.Clip = geom;
    }
}
