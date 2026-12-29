using System;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace GStreamerPlayer;

/// <summary>
/// The state and the commands of the player window.
/// It connects the controls with <see cref="GStreamerPlayerEngine"/>.
/// </summary>
/// <remarks>
/// The engine can raise its events on a background thread,
/// so every event handler moves its work to the UI thread first.
/// </remarks>
public partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly GStreamerPlayerEngine _engine;
    private readonly DispatcherTimer _timer;
    // True while the engine changes Position. Without it, each position update during playback
    // would look like a slider movement by the user and start a seek.
    private bool _isUpdatingPositionFromEngine;
    // True while the mouse button is pressed on the slider
    private bool _isDragging;

    /// <summary>
    /// The name of the open file, without its folder; null if no file is open.
    /// </summary>
    [ObservableProperty]
    private string? _currentFilePath;

    /// <summary>
    /// True when a file is open. The welcome screen is hidden and the controls are enabled then.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TogglePlayPauseCommand))]
    private bool _isVideoLoaded;

    /// <summary>
    /// True while the video is playing, false while it is paused.
    /// </summary>
    [ObservableProperty]
    private bool _isPlaying;

    /// <summary>
    /// The last error, shown below the video; null if there is none.
    /// </summary>
    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>
    /// The playback position in seconds. The slider is bound to it in both directions.
    /// </summary>
    [ObservableProperty]
    private double _position;

    /// <summary>
    /// The length of the video in seconds.
    /// </summary>
    [ObservableProperty]
    private double _duration;

    /// <summary>
    /// The position and the length as text, for example "01:05 / 03:20".
    /// </summary>
    [ObservableProperty]
    private string _timeLabel = "00:00 / 00:00";

    /// <summary>
    /// The picture that is shown in the window. It belongs to the engine.
    /// </summary>
    [ObservableProperty]
    private WriteableBitmap? _videoBitmap;

    /// <summary>
    /// The engine that plays the video.
    /// </summary>
    public GStreamerPlayerEngine Engine => _engine;

    /// <summary>
    /// Creates the engine and the timer that updates the window during playback.
    /// </summary>
    public MainWindowViewModel()
    {
        _engine = new GStreamerPlayerEngine();
        _engine.FrameReady += OnFrameReady;
        _engine.PositionChanged += OnEnginePositionChanged;
        _engine.DurationChanged += OnEngineDurationChanged;
        _engine.PlayStateChanged += OnPlayStateChanged;
        _engine.ErrorOccurred += OnErrorOccurred;

        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _timer.Tick += (s, e) => _engine.UpdatePosition();
    }

    private void OnFrameReady(WriteableBitmap bitmap)
    {
        Dispatcher.UIThread.Post(() =>
        {
            // Use the current bitmap. The one from the event may belong to a file that is already closed.
            VideoBitmap = _engine.Bitmap;
        });
    }

    private void OnEnginePositionChanged(double seconds)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _isUpdatingPositionFromEngine = true;
            Position = seconds;
            _isUpdatingPositionFromEngine = false;
        });
    }

    private void OnEngineDurationChanged(double seconds)
    {
        Dispatcher.UIThread.Post(() =>
        {
            Duration = seconds;
        });
    }

    partial void OnPositionChanged(double value)
    {
        UpdateTimeLabel();

        // The user moved the slider with the keyboard. With the mouse, the seek happens on release.
        if (!_isUpdatingPositionFromEngine && !_isDragging)
        {
            Seek(value);
        }
    }

    partial void OnDurationChanged(double value)
    {
        UpdateTimeLabel();
    }

    private void OnPlayStateChanged(bool playing)
    {
        Dispatcher.UIThread.Post(() =>
        {
            IsPlaying = playing;
        });
    }

    private void OnErrorOccurred(string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            // Keep the first error, because later ones are often only its consequences
            ErrorMessage ??= message;
        });
    }

    private void UpdateTimeLabel()
    {
        TimeLabel = $"{FormatTime(Position)} / {FormatTime(Duration)}";
    }

    private string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
            return "00:00";

        var time = TimeSpan.FromSeconds(seconds);
        return $"{(int)time.TotalMinutes:D2}:{time.Seconds:D2}";
    }

    /// <summary>
    /// Pauses the video if it is playing, otherwise starts it.
    /// </summary>
    [RelayCommand(CanExecute = nameof(IsVideoLoaded))]
    public void TogglePlayPause()
    {
        if (!IsVideoLoaded) return;

        if (IsPlaying)
        {
            _engine.Pause();
        }
        else
        {
            _engine.Play();
        }
    }

    private bool _wasPlayingBeforeSeek;

    /// <summary>
    /// Pauses the video, because the user starts to move the slider.
    /// </summary>
    /// <remarks>
    /// The timer stops too. Otherwise it would move the slider back to the playback position.
    /// </remarks>
    public void StartSeeking()
    {
        if (!IsVideoLoaded) return;
        _isDragging = true;
        _timer.Stop();
        _wasPlayingBeforeSeek = IsPlaying;
        if (IsPlaying)
        {
            _engine.Pause();
        }
    }

    /// <summary>
    /// Seeks to the position where the slider was released.
    /// Playback continues if the video was playing before.
    /// </summary>
    /// <param name="seconds">The new position in seconds.</param>
    public void CompleteSeek(double seconds)
    {
        if (!IsVideoLoaded) return;
        _isDragging = false;
        _engine.Seek(seconds);
        _timer.Start();
        if (_wasPlayingBeforeSeek)
        {
            _engine.Play();
        }
    }

    /// <summary>
    /// Seeks to a position without changing the play state.
    /// </summary>
    /// <param name="seconds">The new position in seconds.</param>
    public void Seek(double seconds)
    {
        if (!IsVideoLoaded) return;
        _engine.Seek(seconds);
    }

    /// <summary>
    /// Opens a video file. If this fails, <see cref="ErrorMessage"/> contains the reason.
    /// </summary>
    /// <param name="path">The full path of the file.</param>
    public void OpenFile(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

        ErrorMessage = null;

        try
        {
            // Remove the old picture from the window first, because Open disposes it
            VideoBitmap = null;
            _engine.Open(path);
            CurrentFilePath = Path.GetFileName(path);
            IsVideoLoaded = true;
            _timer.Start(); // Keep timer running to poll bus/duration/position updates
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Cannot open {Path.GetFileName(path)}. {ex.Message}";
        }
    }

    /// <summary>
    /// Stops the timer and releases the engine.
    /// </summary>
    public void Dispose()
    {
        _timer.Stop();
        _engine.Dispose();
    }
}
