using System.Windows;
using System.Windows.Controls;

namespace GameShelf.App.Controls;

/// <summary>
/// Reusable translucent glass container card referencing central Theme.xaml brushes.
/// Uses semi-transparent brushes only (no BlurEffect) and UseLayoutRounding for crisp 1px borders.
/// </summary>
public class GlassCard : Border
{
    public GlassCard()
    {
        SetResourceReference(BackgroundProperty, "GlassSurfaceBrush");
        SetResourceReference(BorderBrushProperty, "GlassBorderBrush");
        SetResourceReference(CornerRadiusProperty, "PanelCornerRadius");
        BorderThickness = new Thickness(1);
        Padding = new Thickness(24);
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
    }
}
