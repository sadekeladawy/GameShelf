using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using GameShelf.Core.Interfaces;
using GameShelf.Core.Models;

namespace GameShelf.App.Services;

/// <summary>
/// Optional per-game theme audio engine for Living Shelf (Feature 8).
/// Strictly lazy: zero MediaPlayer allocated when disabled or idle; single shared player
/// with smooth fade-in up to ThemeAudioMaxVolumePercent, and immediate Stop+Close on game launch,
/// window focus loss, mute toggle, or Deep Tray Hibernation.
/// </summary>
public sealed class ThemeAudioService : IThemeAudioService
{
    private readonly IAudioPlaybackBackend _backend;
    private readonly bool _useDispatcherTimer;
    private DispatcherTimer? _fadeTimer;
    private double _targetVolume = 0.25;
    private double _currentVolume;
    private bool _disposed;

    public string ParticipantName => "ThemeAudioService";
    public bool IsPlaying { get; private set; }
    public bool IsMuted { get; private set; }
    public string? CurrentTrackPath { get; private set; }

    public ThemeAudioService(IAudioPlaybackBackend? backend = null, bool useDispatcherTimer = true)
    {
        _backend = backend ?? new WpfMediaPlayerBackend();
        _useDispatcherTimer = useDispatcherTimer;
        _backend.MediaEnded += OnBackendMediaEnded;
    }

    public void PlayForGame(string? audioFilePath, AppSettings settings)
    {
        if (_disposed || settings is null) return;

        if (!settings.EnableThemeAudio || IsMuted || string.IsNullOrWhiteSpace(audioFilePath) || !File.Exists(audioFilePath))
        {
            StopAndClose();
            return;
        }

        _targetVolume = Math.Clamp(settings.ThemeAudioMaxVolumePercent, 0, 100) / 100.0;
        if (_targetVolume <= 0.001)
        {
            StopAndClose();
            return;
        }

        if (IsPlaying && string.Equals(CurrentTrackPath, audioFilePath, StringComparison.OrdinalIgnoreCase))
        {
            _backend.SetVolume(_targetVolume);
            return;
        }

        StopAndClose();

        try
        {
            CurrentTrackPath = audioFilePath;
            _currentVolume = 0.0;
            _backend.OpenAndPlay(audioFilePath, initialVolume: _useDispatcherTimer ? 0.0 : _targetVolume);
            IsPlaying = true;

            if (_useDispatcherTimer && Application.Current?.Dispatcher is not null)
            {
                StartFadeInTimer();
            }
            else
            {
                _currentVolume = _targetVolume;
            }
        }
        catch
        {
            StopAndClose();
        }
    }

    public void StopAndClose()
    {
        StopFadeTimer();
        IsPlaying = false;
        CurrentTrackPath = null;
        _currentVolume = 0.0;
        try { _backend.StopAndClose(); } catch { }
    }

    public void SetMuted(bool muted)
    {
        IsMuted = muted;
        if (muted)
        {
            StopAndClose();
        }
    }

    public void UpdateSettings(AppSettings settings)
    {
        if (settings is null) return;
        if (!settings.EnableThemeAudio)
        {
            StopAndClose();
            return;
        }

        _targetVolume = Math.Clamp(settings.ThemeAudioMaxVolumePercent, 0, 100) / 100.0;
        if (IsPlaying)
        {
            if (_targetVolume <= 0.001) StopAndClose();
            else _backend.SetVolume(_targetVolume);
        }
    }

    public void OnEnterTrayHibernation() => StopAndClose();

    public void OnExitTrayHibernation()
    {
        // Never auto-resume background audio on wake; plays only when user opens a game with theme audio
    }

    private void StartFadeInTimer()
    {
        StopFadeTimer();
        _fadeTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(40)
        };
        _fadeTimer.Tick += OnFadeTimerTick;
        _fadeTimer.Start();
    }

    private void OnFadeTimerTick(object? sender, EventArgs e)
    {
        if (!IsPlaying || _disposed)
        {
            StopFadeTimer();
            return;
        }

        _currentVolume += Math.Max(0.01, _targetVolume / 15.0);
        if (_currentVolume >= _targetVolume)
        {
            _currentVolume = _targetVolume;
            _backend.SetVolume(_currentVolume);
            StopFadeTimer();
            return;
        }

        _backend.SetVolume(_currentVolume);
    }

    private void StopFadeTimer()
    {
        if (_fadeTimer is not null)
        {
            _fadeTimer.Stop();
            _fadeTimer.Tick -= OnFadeTimerTick;
            _fadeTimer = null;
        }
    }

    private void OnBackendMediaEnded(object? sender, EventArgs e)
    {
        if (IsPlaying && !IsMuted && !_disposed)
        {
            try { _backend.RestartLoop(); } catch { StopAndClose(); }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _backend.MediaEnded -= OnBackendMediaEnded;
        StopAndClose();
        _backend.Dispose();
    }
}

public interface IAudioPlaybackBackend : IDisposable
{
    event EventHandler? MediaEnded;
    void OpenAndPlay(string filePath, double initialVolume);
    void SetVolume(double volume);
    void RestartLoop();
    void StopAndClose();
}

internal sealed class WpfMediaPlayerBackend : IAudioPlaybackBackend
{
    private MediaPlayer? _player;

    public event EventHandler? MediaEnded;

    public void OpenAndPlay(string filePath, double initialVolume)
    {
        StopAndClose();
        _player = new MediaPlayer();
        _player.MediaEnded += OnEnded;
        _player.Volume = Math.Clamp(initialVolume, 0.0, 1.0);
        _player.Open(new Uri(filePath, UriKind.Absolute));
        _player.Play();
    }

    public void SetVolume(double volume)
    {
        if (_player is not null) _player.Volume = Math.Clamp(volume, 0.0, 1.0);
    }

    public void RestartLoop()
    {
        if (_player is null) return;
        _player.Position = TimeSpan.Zero;
        _player.Play();
    }

    public void StopAndClose()
    {
        if (_player is null) return;
        try
        {
            _player.MediaEnded -= OnEnded;
            _player.Stop();
            _player.Close();
        }
        catch { }
        _player = null;
    }

    private void OnEnded(object? sender, EventArgs e) => MediaEnded?.Invoke(this, EventArgs.Empty);

    public void Dispose() => StopAndClose();
}
