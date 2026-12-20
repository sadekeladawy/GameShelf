using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;
using GameShelf.Core.Models;

namespace GameShelf.App.Views;

public partial class CollectionEditorDialog : Window
{
    private readonly GameCollection _workingCopy;
    private readonly Func<string, bool> _isDuplicateName;
    private readonly bool _isEditMode;

    private AccentColorPreset _selectedPreset;
    private string _selectedGlyph;

    public GameCollection? ResultCollection { get; private set; }

    public CollectionEditorDialog(
        GameCollection? existing,
        Func<string, bool> isDuplicateName,
        bool canPinToHome)
    {
        InitializeComponent();

        _isEditMode = existing is not null;
        _workingCopy = existing?.Clone() ?? new GameCollection();
        _isDuplicateName = isDuplicateName;
        _selectedPreset = _workingCopy.ColorPreset;
        _selectedGlyph = string.IsNullOrWhiteSpace(_workingCopy.IconGlyph)
            ? CollectionIconCatalog.BuiltInIcons[0].Glyph
            : _workingCopy.IconGlyph;

        Title = _isEditMode ? "Edit Collection" : "New Collection";
        DialogTitleText.Text = Title;
        SaveButton.Content = _isEditMode ? "Save" : "Create";
        NameTextBox.Text = _workingCopy.Name;

        bool allowPin = canPinToHome || _workingCopy.PinnedToHome;
        PinToHomeCheckBox.IsChecked = _workingCopy.PinnedToHome;
        PinToHomeCheckBox.IsEnabled = allowPin;
        PinLimitNote.Visibility = allowPin ? Visibility.Collapsed : Visibility.Visible;

        BuildColorSwatches();
        BuildIconButtons();

        SourceInitialized += (_, _) => WindowThemeHelper.ApplyWindowChromeDarkMode(this, isDark: true);
        Loaded += (_, _) =>
        {
            NameTextBox.Focus();
            NameTextBox.SelectAll();
        };
    }

    private void BuildColorSwatches()
    {
        ColorSwatchesPanel.Children.Clear();
        var options = new[]
        {
            ("Coral", AccentColorPreset.Coral),
            ("Aurora", AccentColorPreset.AuroraGreen),
            ("Ocean", AccentColorPreset.OceanBlue),
            ("Violet", AccentColorPreset.Violet)
        };

        foreach (var (label, preset) in options)
        {
            var btn = new RadioButton
            {
                GroupName = "CollectionColor",
                IsChecked = preset == _selectedPreset,
                Margin = new Thickness(0, 0, 8, 6),
                Cursor = System.Windows.Input.Cursors.Hand,
                Tag = preset,
                Style = (Style)FindResource("GlassFilterPillStyle"),
                Padding = new Thickness(11, 6, 13, 6)
            };

            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new Ellipse
            {
                Width = 11,
                Height = 11,
                Fill = CollectionColorPalette.GetBrush(preset),
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            sp.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            });
            btn.Content = sp;
            btn.Checked += (_, _) => _selectedPreset = preset;
            ColorSwatchesPanel.Children.Add(btn);
        }
    }

    private void BuildIconButtons()
    {
        IconsGrid.Children.Clear();
        foreach (var icon in CollectionIconCatalog.BuiltInIcons)
        {
            var rb = new RadioButton
            {
                GroupName = "CollectionIcon",
                IsChecked = string.Equals(icon.Glyph, _selectedGlyph, StringComparison.Ordinal),
                ToolTip = icon.Name,
                Margin = new Thickness(3),
                Width = 42,
                Height = 36,
                Padding = new Thickness(0),
                Cursor = System.Windows.Input.Cursors.Hand,
                Style = (Style)FindResource("GlassFilterPillStyle"),
                Content = new TextBlock
                {
                    Text = icon.Glyph,
                    FontFamily = (FontFamily)FindResource("IconFontFamily"),
                    FontSize = 15,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };

            string glyph = icon.Glyph;
            rb.Checked += (_, _) => _selectedGlyph = glyph;
            IconsGrid.Children.Add(rb);
        }
    }

    private void OnNameTextChanged(object sender, TextChangedEventArgs e)
    {
        ValidateName(showEmptyError: false);
    }

    private bool ValidateName(bool showEmptyError)
    {
        var trimmed = NameTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            if (showEmptyError)
            {
                NameErrorText.Text = "Enter a collection name.";
                NameErrorText.Visibility = Visibility.Visible;
            }
            else
            {
                NameErrorText.Visibility = Visibility.Collapsed;
            }
            return false;
        }

        if (_isDuplicateName(trimmed))
        {
            NameErrorText.Text = $"A collection named \"{trimmed}\" already exists.";
            NameErrorText.Visibility = Visibility.Visible;
            return false;
        }

        NameErrorText.Visibility = Visibility.Collapsed;
        return true;
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (!ValidateName(showEmptyError: true))
        {
            NameTextBox.Focus();
            return;
        }

        _workingCopy.Name = NameTextBox.Text.Trim();
        _workingCopy.ColorPreset = _selectedPreset;
        _workingCopy.IconGlyph = _selectedGlyph;
        _workingCopy.PinnedToHome = PinToHomeCheckBox.IsChecked == true;

        ResultCollection = _workingCopy;
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
