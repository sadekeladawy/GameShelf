using System.Windows;
using System.Windows.Controls;

namespace GameShelf.App.Controls;

/// <summary>
/// Single-row equal-width panel with clean inter-item spacing and zero negative margins,
/// keeping the first and last Resume cards pixel-aligned with the hero card above them.
/// </summary>
public sealed class EqualColumnsPanel : Panel
{
    public static readonly DependencyProperty SpacingProperty =
        DependencyProperty.Register(
            nameof(Spacing),
            typeof(double),
            typeof(EqualColumnsPanel),
            new FrameworkPropertyMetadata(12.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        int count = InternalChildren.Count;
        if (count == 0) return new Size(0, 0);

        double gap = Math.Max(0, Spacing);
        double totalGap = gap * (count - 1);
        double availW = double.IsInfinity(availableSize.Width) ? 800 : Math.Max(0, availableSize.Width);
        double childW = Math.Max(0, (availW - totalGap) / count);

        double maxH = 0;
        var childConstraint = new Size(childW, availableSize.Height);
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(childConstraint);
            if (child.DesiredSize.Height > maxH) maxH = child.DesiredSize.Height;
        }

        return new Size(double.IsInfinity(availableSize.Width) ? (childW * count + totalGap) : availableSize.Width, maxH);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int count = InternalChildren.Count;
        if (count == 0) return finalSize;

        double gap = Math.Max(0, Spacing);
        double totalGap = gap * (count - 1);
        double childW = Math.Max(0, (finalSize.Width - totalGap) / count);

        double x = 0;
        for (int i = 0; i < count; i++)
        {
            double w = (i == count - 1) ? Math.Max(0, finalSize.Width - x) : Math.Floor(childW);
            InternalChildren[i].Arrange(new Rect(x, 0, w, finalSize.Height));
            x += w + gap;
        }

        return finalSize;
    }
}
