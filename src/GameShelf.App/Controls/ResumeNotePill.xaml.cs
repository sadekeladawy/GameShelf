using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GameShelf.App.Services;
using GameShelf.App.ViewModels;
using GameShelf.Core.Services;

namespace GameShelf.App.Controls;

public partial class ResumeNotePill : UserControl
{
    private const int AutoDismissSeconds = 25;

    private MainViewModel? _boundMainVm;
    private DispatcherTimer? _inactivityTimer;
    private bool _isShown;

    public ResumeNotePill()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        Unhook();
        _boundMainVm = e.NewValue as MainViewModel;
        if (_boundMainVm is not null)
        {
            _boundMainVm.ResumeNotePrompt.PropertyChanged += OnPromptPropertyChanged;
            _boundMainVm.ResumeNotePrompt.UserActivityDetected += OnPromptUserActivity;
            SyncVisibility(_boundMainVm.ResumeNotePrompt.IsVisible, animate: false);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        StopInactivityTimer();
        Unhook();
    }

    private void Unhook()
    {
        if (_boundMainVm is not null)
        {
            _boundMainVm.ResumeNotePrompt.PropertyChanged -= OnPromptPropertyChanged;
            _boundMainVm.ResumeNotePrompt.UserActivityDetected -= OnPromptUserActivity;
        }
    }

    private void OnPromptPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ResumeNotePromptViewModel.IsVisible) && _boundMainVm is not null)
        {
            SyncVisibility(_boundMainVm.ResumeNotePrompt.IsVisible, animate: true);
        }
    }

    private void OnPromptUserActivity(object? sender, EventArgs e)
    {
        ResetInactivityTimer();
    }

    private void SyncVisibility(bool show, bool animate)
    {
        if (show == _isShown) return;
        _isShown = show;

        int ms = AnimationHelper.GetDurationMs("AnimToastMs", 220);

        if (show)
        {
            Visibility = Visibility.Visible;
            ResetInactivityTimer();

            if (animate && AnimationHelper.ShouldAnimate)
            {
                AnimationHelper.AnimateDouble(PillRoot, OpacityProperty, 1.0, ms, fromValue: 0.0);
                AnimationHelper.AnimateDouble(PillSlide, TranslateTransform.YProperty, 0.0, ms, fromValue: 18.0);
            }
            else
            {
                PillRoot.BeginAnimation(OpacityProperty, null);
                PillSlide.BeginAnimation(TranslateTransform.YProperty, null);
                PillRoot.Opacity = 1.0;
                PillSlide.Y = 0.0;
            }
        }
        else
        {
            StopInactivityTimer();

            if (animate && AnimationHelper.ShouldAnimate)
            {
                AnimationHelper.AnimateDouble(PillSlide, TranslateTransform.YProperty, 14.0, Math.Max(120, ms - 40));
                AnimationHelper.AnimateDouble(PillRoot, OpacityProperty, 0.0, Math.Max(120, ms - 40), completed: (_, _) =>
                {
                    if (!_isShown) Visibility = Visibility.Collapsed;
                });
            }
            else
            {
                PillRoot.BeginAnimation(OpacityProperty, null);
                PillSlide.BeginAnimation(TranslateTransform.YProperty, null);
                PillRoot.Opacity = 0.0;
                PillSlide.Y = 18.0;
                Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ResetInactivityTimer()
    {
        if (!_isShown) return;

        if (_inactivityTimer is null)
        {
            _inactivityTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(AutoDismissSeconds) };
            _inactivityTimer.Tick += OnInactivityTick;
        }
        else
        {
            _inactivityTimer.Stop();
        }

        _inactivityTimer.Start();
    }

    private void StopInactivityTimer()
    {
        if (_inactivityTimer is not null)
        {
            _inactivityTimer.Stop();
            _inactivityTimer.Tick -= OnInactivityTick;
            _inactivityTimer = null;
        }
    }

    private async void OnInactivityTick(object? sender, EventArgs e)
    {
        StopInactivityTimer();
        if (_boundMainVm is not null && _boundMainVm.ResumeNotePrompt.IsVisible)
        {
            await _boundMainVm.AutoDismissResumeNoteAsync();
        }
    }

    private void OnPillUserActivity(object sender, MouseEventArgs e) => ResetInactivityTimer();
    private void OnInputTextChanged(object sender, TextChangedEventArgs e) => ResetInactivityTimer();

    private void OnPillPreviewKeyDown(object sender, KeyEventArgs e)
    {
        ResetInactivityTimer();
        if (e.Key == Key.Escape && _boundMainVm is not null)
        {
            _ = _boundMainVm.SkipResumeNoteCommand.ExecuteAsync(null);
            e.Handled = true;
        }
    }

    private void OnInputPreviewKeyDown(object sender, KeyEventArgs e)
    {
        ResetInactivityTimer();
        if (_boundMainVm is null) return;

        if (e.Key == Key.Enter)
        {
            _ = _boundMainVm.SaveResumeNoteCommand.ExecuteAsync(null);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            _ = _boundMainVm.SkipResumeNoteCommand.ExecuteAsync(null);
            e.Handled = true;
            return;
        }

        // Ctrl+V: paste image from clipboard when clipboard holds an image or image file drop
        if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (TryAttachFromClipboard(_boundMainVm.ResumeNotePrompt))
            {
                e.Handled = true;
            }
        }
    }

    public static bool TryAttachFromClipboard(ResumeNotePromptViewModel target)
    {
        try
        {
            if (Clipboard.ContainsImage())
            {
                var img = Clipboard.GetImage();
                if (img is not null)
                {
                    var pngBytes = EncodeBitmapSourceToPng(img);
                    if (pngBytes is { Length: > 0 })
                    {
                        if (img.CanFreeze) img.Freeze();
                        target.AttachPastedImage(pngBytes, img);
                        return true;
                    }
                }
            }

            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList();
                foreach (var f in files)
                {
                    if (!string.IsNullOrWhiteSpace(f) && GameNotesService.IsSupportedImagePath(f) && File.Exists(f))
                    {
                        target.AttachFile(f);
                        return true;
                    }
                }
            }
        }
        catch { }

        return false;
    }

    public static byte[]? EncodeBitmapSourceToPng(BitmapSource source)
    {
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private void OnPillDragOver(object sender, DragEventArgs e)
    {
        ResetInactivityTimer();
        if (GetFirstSupportedImageFile(e.Data) is not null)
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnPillDrop(object sender, DragEventArgs e)
    {
        ResetInactivityTimer();
        var file = GetFirstSupportedImageFile(e.Data);
        if (file is not null && _boundMainVm is not null)
        {
            _boundMainVm.ResumeNotePrompt.AttachFile(file);
            e.Handled = true;
        }
    }

    private static string? GetFirstSupportedImageFile(IDataObject data)
    {
        if (!data.GetDataPresent(DataFormats.FileDrop)) return null;
        if (data.GetData(DataFormats.FileDrop) is not string[] files) return null;
        return files.FirstOrDefault(static f => GameNotesService.IsSupportedImagePath(f) && File.Exists(f));
    }
}
