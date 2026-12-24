using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace GameShelf.App.Controls;

/// <summary>
/// High-performance responsive VirtualizingWrapPanel supporting container recycling, IScrollInfo,
/// TopPadding/BottomPadding for the scrolling hero header & floating dock, AND responsive column
/// width fitting so the cover grid aligns edge-to-edge with the hero card at every window width & DPI.
/// </summary>
public sealed class VirtualizingWrapPanel : VirtualizingPanel, IScrollInfo
{
    private const double ScrollLineStep = 48.0;
    private const double MouseWheelStep = 96.0;
    private const double CardOuterMargin = 16.0; // 8px left + 8px right inside GameCoverCard

    private Size _extent = new(0, 0);
    private Size _viewport = new(0, 0);
    private Point _offset = new(0, 0);
    private int _itemsPerRow = 1;
    private double _effectiveItemWidth = 190.0;
    private double _effectiveItemHeight = 308.0;

    public static readonly DependencyProperty FooterHeightProperty =
        DependencyProperty.Register(
            nameof(FooterHeight),
            typeof(double),
            typeof(VirtualizingWrapPanel),
            new FrameworkPropertyMetadata(32.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public double FooterHeight
    {
        get => (double)GetValue(FooterHeightProperty);
        set => SetValue(FooterHeightProperty, value);
    }

    public static readonly DependencyProperty ItemWidthProperty =
        DependencyProperty.Register(
            nameof(ItemWidth),
            typeof(double),
            typeof(VirtualizingWrapPanel),
            new FrameworkPropertyMetadata(190.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public static readonly DependencyProperty ItemHeightProperty =
        DependencyProperty.Register(
            nameof(ItemHeight),
            typeof(double),
            typeof(VirtualizingWrapPanel),
            new FrameworkPropertyMetadata(322.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public static readonly DependencyProperty TopPaddingProperty =
        DependencyProperty.Register(
            nameof(TopPadding),
            typeof(double),
            typeof(VirtualizingWrapPanel),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public static readonly DependencyProperty BottomPaddingProperty =
        DependencyProperty.Register(
            nameof(BottomPadding),
            typeof(double),
            typeof(VirtualizingWrapPanel),
            new FrameworkPropertyMetadata(116.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange));

    public double ItemWidth
    {
        get => (double)GetValue(ItemWidthProperty);
        set => SetValue(ItemWidthProperty, value);
    }

    public double ItemHeight
    {
        get => (double)GetValue(ItemHeightProperty);
        set => SetValue(ItemHeightProperty, value);
    }

    public double TopPadding
    {
        get => (double)GetValue(TopPaddingProperty);
        set => SetValue(TopPaddingProperty, value);
    }

    public double BottomPadding
    {
        get => (double)GetValue(BottomPaddingProperty);
        set => SetValue(BottomPaddingProperty, value);
    }

    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentWidth => _extent.Width;
    public double ExtentHeight => _extent.Height;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => _offset.X;
    public double VerticalOffset => _offset.Y;
    public ScrollViewer? ScrollOwner { get; set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        var children = InternalChildren; // Ensures ItemContainerGenerator is initialized
        var generator = ItemContainerGenerator;
        var itemsControl = ItemsControl.GetItemsOwner(this);

        if (generator is null || itemsControl is null)
        {
            return new Size(0, 0);
        }

        int itemCount = itemsControl.HasItems ? itemsControl.Items.Count : 0;
        double minItemW = Math.Max(120, ItemWidth);
        double topPad = Math.Max(0, TopPadding);
        double bottomPad = Math.Max(0, BottomPadding);

        double viewportW = double.IsInfinity(availableSize.Width) ? Math.Max(minItemW, 800) : availableSize.Width;
        double viewportH = double.IsInfinity(availableSize.Height) ? Math.Max(260, 600) : availableSize.Height;

        _itemsPerRow = Math.Max(1, (int)Math.Floor(viewportW / minItemW));

        // Stretch columns cleanly to fill the exact container width so left & right edges match HeroCard!
        double fittedW = Math.Floor(viewportW / _itemsPerRow);
        // Cap overshoot slightly on very narrow single/two-column edge cases
        _effectiveItemWidth = Math.Min(fittedW, minItemW * 1.32);

        // Preserve strict 2:3 cover aspect ratio
        double coverW = Math.Max(60, _effectiveItemWidth - CardOuterMargin);
        double coverH = Math.Round(coverW * 1.5);
        _effectiveItemHeight = coverH + CardOuterMargin + Math.Max(24.0, FooterHeight);

        int totalRows = itemCount == 0 ? 0 : (int)Math.Ceiling((double)itemCount / _itemsPerRow);
        double totalHeight = topPad + (totalRows * _effectiveItemHeight) + bottomPad;

        UpdateScrollInfo(new Size(viewportW, viewportH), new Size(_itemsPerRow * _effectiveItemWidth, totalHeight));

        if (itemCount == 0)
        {
            CleanUpItems(0, -1);
            return new Size(
                double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
                double.IsInfinity(availableSize.Height) ? topPad + bottomPad : availableSize.Height);
        }

        double gridViewTop = Math.Max(0, _offset.Y - topPad);
        double gridViewBottom = Math.Max(0, (_offset.Y + viewportH) - topPad);

        int firstVisibleRow = Math.Max(0, (int)Math.Floor(gridViewTop / _effectiveItemHeight) - 1);
        int lastVisibleRow = gridViewBottom <= 0
            ? 0
            : Math.Min(totalRows - 1, (int)Math.Floor(gridViewBottom / _effectiveItemHeight) + 1);

        int firstIndex = Math.Clamp(firstVisibleRow * _itemsPerRow, 0, itemCount - 1);
        int lastIndex = Math.Clamp(((lastVisibleRow + 1) * _itemsPerRow) - 1, firstIndex, itemCount - 1);

        var startPos = generator.GeneratorPositionFromIndex(firstIndex);
        int childIndex = startPos.Offset == 0 ? startPos.Index : startPos.Index + 1;

        var childConstraint = new Size(_effectiveItemWidth, _effectiveItemHeight);

        using (generator.StartAt(startPos, GeneratorDirection.Forward, true))
        {
            for (int itemIndex = firstIndex; itemIndex <= lastIndex; itemIndex++, childIndex++)
            {
                var child = generator.GenerateNext(out bool newlyRealized) as UIElement;
                if (child is null) continue;

                if (newlyRealized)
                {
                    if (childIndex >= children.Count)
                        AddInternalChild(child);
                    else
                        InsertInternalChild(childIndex, child);

                    generator.PrepareItemContainer(child);
                }

                child.Measure(childConstraint);
            }
        }

        CleanUpItems(firstIndex, lastIndex);

        return new Size(
            double.IsInfinity(availableSize.Width) ? _extent.Width : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? _extent.Height : availableSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var generator = ItemContainerGenerator;
        if (generator is null) return finalSize;

        double itemW = _effectiveItemWidth;
        double itemH = _effectiveItemHeight;
        double topPad = Math.Max(0, TopPadding);
        int perRow = Math.Max(1, _itemsPerRow);

        // Spread any leftover sub-column pixels evenly so rightmost card aligns cleanly with the right rail
        double totalRowW = perRow * itemW;
        double extra = Math.Max(0, finalSize.Width - totalRowW);
        double perColExtra = perRow > 1 ? extra / perRow : 0;

        for (int i = 0; i < InternalChildren.Count; i++)
        {
            var child = InternalChildren[i];
            int itemIndex = generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (itemIndex < 0) continue;

            int row = itemIndex / perRow;
            int col = itemIndex % perRow;

            double cellW = itemW + perColExtra;
            double x = Math.Round((col * cellW) - _offset.X);
            double nextX = col == perRow - 1 ? finalSize.Width : Math.Round(((col + 1) * cellW) - _offset.X);
            double w = Math.Max(40, nextX - x);
            double y = Math.Round(topPad + (row * itemH) - _offset.Y);

            child.Arrange(new Rect(x, y, w, itemH));
        }

        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender, args);
        if (args.Action is NotifyCollectionChangedAction.Reset or NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace)
        {
            if (args.Action == NotifyCollectionChangedAction.Reset)
            {
                SetVerticalOffset(0);
            }

            InvalidateMeasure();
        }
    }

    private void CleanUpItems(int minDesiredGenerated, int maxDesiredGenerated)
    {
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        if (generator is null) return;

        var recyclingGenerator = generator as IRecyclingItemContainerGenerator;

        for (int i = children.Count - 1; i >= 0; i--)
        {
            var childPos = new GeneratorPosition(i, 0);
            int itemIndex = generator.IndexFromGeneratorPosition(childPos);
            if (itemIndex < minDesiredGenerated || itemIndex > maxDesiredGenerated)
            {
                if (recyclingGenerator is not null)
                    recyclingGenerator.Recycle(childPos, 1);
                else
                    generator.Remove(childPos, 1);

                RemoveInternalChildRange(i, 1);
            }
        }
    }

    private void UpdateScrollInfo(Size viewport, Size extent)
    {
        bool changed = false;

        if (_viewport != viewport)
        {
            _viewport = viewport;
            changed = true;
        }

        if (_extent != extent)
        {
            _extent = extent;
            changed = true;
        }

        double maxY = Math.Max(0, _extent.Height - _viewport.Height);
        if (_offset.Y > maxY)
        {
            _offset.Y = maxY;
            changed = true;
        }

        if (changed)
        {
            ScrollOwner?.InvalidateScrollInfo();
        }
    }

    public void LineUp() => SetVerticalOffset(VerticalOffset - ScrollLineStep);
    public void LineDown() => SetVerticalOffset(VerticalOffset + ScrollLineStep);
    public void LineLeft() => SetHorizontalOffset(HorizontalOffset - ScrollLineStep);
    public void LineRight() => SetHorizontalOffset(HorizontalOffset + ScrollLineStep);
    public void PageUp() => SetVerticalOffset(VerticalOffset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(VerticalOffset + ViewportHeight);
    public void PageLeft() => SetHorizontalOffset(HorizontalOffset - ViewportWidth);
    public void PageRight() => SetHorizontalOffset(HorizontalOffset + ViewportWidth);
    public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - MouseWheelStep);
    public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + MouseWheelStep);
    public void MouseWheelLeft() => SetHorizontalOffset(HorizontalOffset - MouseWheelStep);
    public void MouseWheelRight() => SetHorizontalOffset(HorizontalOffset + MouseWheelStep);

    public void SetHorizontalOffset(double offset)
    {
        double clamped = Math.Clamp(offset, 0, Math.Max(0, ExtentWidth - ViewportWidth));
        if (Math.Abs(clamped - _offset.X) > 0.01)
        {
            _offset.X = clamped;
            InvalidateMeasure();
            ScrollOwner?.InvalidateScrollInfo();
        }
    }

    public void SetVerticalOffset(double offset)
    {
        double clamped = Math.Clamp(offset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
        if (Math.Abs(clamped - _offset.Y) > 0.01)
        {
            _offset.Y = clamped;
            InvalidateMeasure();
            ScrollOwner?.InvalidateScrollInfo();
        }
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (visual is UIElement element)
        {
            int childIdx = InternalChildren.IndexOf(element);
            if (childIdx >= 0 && ItemContainerGenerator is not null)
            {
                int itemIndex = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(childIdx, 0));
                if (itemIndex >= 0)
                {
                    int row = itemIndex / Math.Max(1, _itemsPerRow);
                    double top = Math.Max(0, TopPadding) + (row * _effectiveItemHeight);
                    double bottom = top + _effectiveItemHeight;
                    if (top < VerticalOffset)
                        SetVerticalOffset(top);
                    // BottomPadding is the strip the floating dock covers.
                    else if (bottom + BottomPadding > VerticalOffset + ViewportHeight)
                        SetVerticalOffset(Math.Min(top, bottom + BottomPadding - ViewportHeight));
                }
            }
        }

        return rectangle;
    }
}
