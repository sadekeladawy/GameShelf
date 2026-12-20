using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GameShelf.App.Services;

namespace GameShelf.App.Controls;

public partial class HotkeyRecorderBox : UserControl
{
    public static readonly DependencyProperty ModifiersProperty =
        DependencyProperty.Register(
            nameof(Modifiers),
            typeof(int),
            typeof(HotkeyRecorderBox),
            new FrameworkPropertyMetadata(
                GlobalHotkeyService.ModControl | GlobalHotkeyService.ModAlt,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnHotkeyChanged));

    public static readonly DependencyProperty VirtualKeyProperty =
        DependencyProperty.Register(
            nameof(VirtualKey),
            typeof(int),
            typeof(HotkeyRecorderBox),
            new FrameworkPropertyMetadata(
                0x47,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnHotkeyChanged));

    public static readonly DependencyProperty ErrorMessageProperty =
        DependencyProperty.Register(
            nameof(ErrorMessage),
            typeof(string),
            typeof(HotkeyRecorderBox),
            new PropertyMetadata(null, OnErrorMessageChanged));

    public int Modifiers
    {
        get => (int)GetValue(ModifiersProperty);
        set => SetValue(ModifiersProperty, value);
    }

    public int VirtualKey
    {
        get => (int)GetValue(VirtualKeyProperty);
        set => SetValue(VirtualKeyProperty, value);
    }

    public string? ErrorMessage
    {
        get => (string?)GetValue(ErrorMessageProperty);
        set => SetValue(ErrorMessageProperty, value);
    }

    public event EventHandler? HotkeyRecorded;

    private bool _isRecording;
    private string? _localValidationError;

    public HotkeyRecorderBox()
    {
        InitializeComponent();
        RefreshVisual();
    }

    private static void OnHotkeyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is HotkeyRecorderBox box) box.RefreshVisual();
    }

    private static void OnErrorMessageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is HotkeyRecorderBox box) box.RefreshMessage();
    }

    private void StartRecording()
    {
        _isRecording = true;
        _localValidationError = null;
        RefreshVisual();
        RefreshMessage();
        Focus();
        Keyboard.Focus(this);
    }

    private void StopRecording()
    {
        _isRecording = false;
        RefreshVisual();
        RefreshMessage();
    }

    private void OnPillClick(object sender, MouseButtonEventArgs e)
    {
        StartRecording();
        e.Handled = true;
    }

    private void OnRecordButtonClick(object sender, RoutedEventArgs e)
    {
        if (_isRecording) StopRecording();
        else StartRecording();
    }

    private void OnResetButtonClick(object sender, RoutedEventArgs e)
    {
        _isRecording = false;
        _localValidationError = null;
        Modifiers = GlobalHotkeyService.ModControl | GlobalHotkeyService.ModAlt;
        VirtualKey = 0x47; // 'G'
        RefreshVisual();
        RefreshMessage();
        HotkeyRecorded?.Invoke(this, EventArgs.Empty);
    }

    private void OnRecorderLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_isRecording)
        {
            StopRecording();
        }
    }

    private void OnRecorderPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_isRecording) return;

        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            _localValidationError = null;
            StopRecording();
            return;
        }

        if (!GlobalHotkeyService.TryConvertWpfKey(key, Keyboard.Modifiers, out int mods, out int vk, out var validationError))
        {
            if (!string.IsNullOrWhiteSpace(validationError))
            {
                _localValidationError = validationError;
                RefreshMessage();
            }
            return;
        }

        _localValidationError = null;
        Modifiers = mods;
        VirtualKey = vk;
        _isRecording = false;
        RefreshVisual();
        RefreshMessage();
        HotkeyRecorded?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshVisual()
    {
        if (_isRecording)
        {
            ShortcutText.Text = "Press keys… (Esc to cancel)";
            ShortcutPill.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            ShortcutPill.SetResourceReference(Border.BackgroundProperty, "AccentSubtleBrush");
            RecordButton.Content = "Cancel";
        }
        else
        {
            ShortcutText.Text = GlobalHotkeyService.FormatHotkey(Modifiers, VirtualKey);
            ShortcutPill.SetResourceReference(Border.BorderBrushProperty, "GlassBorderStrongBrush");
            ShortcutPill.SetResourceReference(Border.BackgroundProperty, "GlassInputBrush");
            RecordButton.Content = "Change";
        }
    }

    private void RefreshMessage()
    {
        var msg = !string.IsNullOrWhiteSpace(_localValidationError) ? _localValidationError : ErrorMessage;
        if (string.IsNullOrWhiteSpace(msg))
        {
            InlineMessageText.Text = string.Empty;
            InlineMessageText.Visibility = Visibility.Collapsed;
        }
        else
        {
            InlineMessageText.Text = msg;
            InlineMessageText.Visibility = Visibility.Visible;
        }
    }
}
