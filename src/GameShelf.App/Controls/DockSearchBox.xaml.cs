using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GameShelf.App.Services;

namespace GameShelf.App.Controls;

public partial class DockSearchBox : UserControl
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(
            nameof(Text),
            typeof(string),
            typeof(DockSearchBox),
            new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnTextChanged));

    public static readonly DependencyProperty PlaceholderProperty =
        DependencyProperty.Register(nameof(Placeholder), typeof(string), typeof(DockSearchBox), new PropertyMetadata("Search games"));

    public static readonly DependencyProperty IsCompactModeProperty =
        DependencyProperty.Register(nameof(IsCompactMode), typeof(bool), typeof(DockSearchBox), new PropertyMetadata(false, OnCompactModeChanged));

    public static readonly DependencyProperty IsExpandedProperty =
        DependencyProperty.Register(nameof(IsExpanded), typeof(bool), typeof(DockSearchBox), new PropertyMetadata(false, OnIsExpandedChanged));

    public static readonly DependencyProperty CollapsedWidthProperty =
        DependencyProperty.Register(nameof(CollapsedWidth), typeof(double), typeof(DockSearchBox), new PropertyMetadata(200.0));

    public static readonly DependencyProperty ExpandedWidthProperty =
        DependencyProperty.Register(nameof(ExpandedWidth), typeof(double), typeof(DockSearchBox), new PropertyMetadata(380.0, OnExpandedWidthChanged));

    public event EventHandler? Cleared;

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public string Placeholder
    {
        get => (string)GetValue(PlaceholderProperty);
        set => SetValue(PlaceholderProperty, value);
    }

    public bool IsCompactMode
    {
        get => (bool)GetValue(IsCompactModeProperty);
        set => SetValue(IsCompactModeProperty, value);
    }

    public bool IsExpanded
    {
        get => (bool)GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    public double CollapsedWidth
    {
        get => (double)GetValue(CollapsedWidthProperty);
        set => SetValue(CollapsedWidthProperty, value);
    }

    public double ExpandedWidth
    {
        get => (double)GetValue(ExpandedWidthProperty);
        set => SetValue(ExpandedWidthProperty, value);
    }

    public bool IsSearchFocused => SearchInput.IsKeyboardFocused;

    public DockSearchBox()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateLayoutState(animate: false);
    }

    public void FocusAndExpand(string? appendText = null)
    {
        IsExpanded = true;
        UpdateLayoutState(animate: true);

        if (!string.IsNullOrEmpty(appendText))
        {
            Text = (Text ?? string.Empty) + appendText;
            SearchInput.CaretIndex = Text.Length;
        }
        else
        {
            SearchInput.SelectAll();
        }

        SearchInput.Focus();
    }

    public void CollapseAndClear()
    {
        Text = string.Empty;
        IsExpanded = false;
        if (SearchInput.IsKeyboardFocused)
        {
            Keyboard.ClearFocus();
        }

        UpdateLayoutState(animate: true);
        Cleared?.Invoke(this, EventArgs.Empty);
    }

    private void OnPillMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        IsExpanded = true;
        UpdateLayoutState(animate: true);
        SearchInput.Focus();
    }

    private void OnIconButtonClick(object sender, RoutedEventArgs e)
    {
        if (IsCompactMode && IsExpanded && string.IsNullOrEmpty(Text))
        {
            CollapseAndClear();
            return;
        }

        IsExpanded = true;
        UpdateLayoutState(animate: true);
        SearchInput.Focus();
    }

    private void OnInputGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        IsExpanded = true;
        PillBorder.SetResourceReference(Border.BackgroundProperty, "GlassInputFocusedBrush");
        PillBorder.SetResourceReference(Border.BorderBrushProperty, "AccentBorderBrush");
        UpdateLayoutState(animate: true);
    }

    private void OnInputLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        PillBorder.SetResourceReference(Border.BackgroundProperty, "GlassInputBrush");
        PillBorder.SetResourceReference(Border.BorderBrushProperty, "GlassBorderBrush");

        if (string.IsNullOrWhiteSpace(Text))
        {
            IsExpanded = false;
            UpdateLayoutState(animate: true);
        }
    }

    private void OnInputPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CollapseAndClear();
            e.Handled = true;
        }
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        CollapseAndClear();
    }

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DockSearchBox box)
        {
            if (!string.IsNullOrEmpty(box.Text) && !box.IsExpanded)
            {
                box.IsExpanded = true;
            }
            else if (string.IsNullOrEmpty(box.Text) && !box.SearchInput.IsKeyboardFocused)
            {
                box.IsExpanded = false;
            }

            box.UpdateLayoutState(animate: box.IsLoaded);
        }
    }

    private static void OnCompactModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DockSearchBox box)
        {
            box.UpdateLayoutState(animate: box.IsLoaded);
        }
    }

    private static void OnIsExpandedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DockSearchBox box)
        {
            box.UpdateLayoutState(animate: box.IsLoaded);
        }
    }

    private static void OnExpandedWidthChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is DockSearchBox box && box.IsExpanded)
        {
            box.UpdateLayoutState(animate: false);
        }
    }

    private void UpdateLayoutState(bool animate)
    {
        bool showInput = !IsCompactMode || IsExpanded || !string.IsNullOrEmpty(Text);
        InputHost.Visibility = showInput ? Visibility.Visible : Visibility.Collapsed;

        double targetWidth = IsExpanded || !string.IsNullOrEmpty(Text)
            ? ExpandedWidth
            : (IsCompactMode ? 40.0 : CollapsedWidth);

        if (animate && AnimationHelper.ShouldAnimate)
        {
            int ms = AnimationHelper.GetDurationMs("AnimSearchExpandMs", 220);
            AnimationHelper.AnimateDouble(PillBorder, WidthProperty, targetWidth, durationMs: ms);
        }
        else
        {
            PillBorder.BeginAnimation(WidthProperty, null);
            PillBorder.Width = targetWidth;
        }
    }
}
