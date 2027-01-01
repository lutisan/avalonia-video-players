using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace FFmpegPlayer;

/// <summary>
/// The state and the commands of the player window.
/// It connects the controls with <see cref="FFmpegPlayerEngine"/>.
/// </summary>
/// <remarks>
/// The engine can raise its events on a background thread,
/// so every event handler moves its work to the UI thread first.
/// </remarks>
public partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly FFmpegPlayerEngine _engine;
    private readonly DispatcherTimer _timer;
    // The time since the window was drawn. The timer does nothing while the window is drawn regularly.
    private readonly Stopwatch _sinceWindowDrawn = Stopwatch.StartNew();
    // Three bitmaps are used in turn: VideoSource is shown, and the next picture is copied to this one
    private WriteableBitmap? _nextBitmap;
    // The bitmap that was shown before VideoSource. Avalonia draws in another thread and can still use it.
    private WriteableBitmap? _previousBitmap;
    // True while the engine changes Position. Without it, each position update during playback
    // would look like a slider movement by the user and start a seek.
    private bool _isUpdatingPositionFromEngine;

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
    /// The picture that is shown in the window.
    /// </summary>
    [ObservableProperty]
    private WriteableBitmap? _videoSource;

    /// <summary>
    /// The engine that plays the video.
    /// </summary>
    public FFmpegPlayerEngine Engine => _engine;

    /// <summary>
    /// Creates the engine and the timer that updates the window during playback.
    /// </summary>
    public MainWindowViewModel()
    {
        _engine = new FFmpegPlayerEngine();
        _engine.PositionChanged += OnEnginePositionChanged;
        _engine.DurationChanged += OnEngineDurationChanged;
        _engine.PlayStateChanged += OnPlayStateChanged;
        _engine.ErrorOccurred += OnErrorOccurred;
        _engine.VideoFrameDecoded += OnVideoFrameDecoded;

        // Timer for position updates and pictures while the window is not drawn regularly,
        // for example when the video is paused or the window is minimized
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(15)
        };
        _timer.Tick += (s, e) =>
        {
            if (_sinceWindowDrawn.ElapsedMilliseconds > 100)
            {
                _engine.UpdateSync();
            }
        };
    }

    /// <summary>
    /// Shows the next picture if it is due. The window calls it each time before it is drawn.
    /// </summary>
    /// <remarks>
    /// The timer alone is not enough for 60 FPS. It does not run in step with the screen,
    /// so sometimes two pictures would arrive before the window is drawn and one would be lost.
    /// </remarks>
    public void UpdateBeforeDrawing()
    {
        if (!IsVideoLoaded) return;
        _sinceWindowDrawn.Restart();
        _engine.UpdateSync();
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

    private void OnVideoFrameDecoded(byte[] frameData)
    {
        Dispatcher.UIThread.Post(() =>
        {
            int width = _engine.VideoWidth;
            int height = _engine.VideoHeight;

            if (width <= 0 || height <= 0) return;

            // Skip a late frame of the previous file. Its size does not match the new bitmap,
            // so copying it would write outside the bitmap memory.
            if (frameData.Length != width * height * 4) return;

            // Initialize or recreate WriteableBitmap if dimensions mismatch
            if (_nextBitmap == null || _nextBitmap.Size.Width != width || _nextBitmap.Size.Height != height)
            {
                _nextBitmap?.Dispose();
                _nextBitmap = new WriteableBitmap(
                    new PixelSize(width, height),
                    new Vector(96, 96),
                    PixelFormat.Bgra8888,
                    AlphaFormat.Premul);
            }

            using (var locked = _nextBitmap.Lock())
            {
                Marshal.Copy(frameData, 0, locked.Address, frameData.Length);
            }
            // The engine fills the buffer with a later frame, so do not use it after this line
            _engine.ReturnFrameBuffer(frameData);

            // Show the new bitmap. The next picture must not go to the bitmap that was shown until now:
            // Avalonia could still draw it, and the window would show the pictures in the wrong order.
            (VideoSource, _previousBitmap, _nextBitmap) = (_nextBitmap, VideoSource, _previousBitmap);
        });
    }

    partial void OnPositionChanged(double value)
    {
        UpdateTimeLabel();

        if (!_isUpdatingPositionFromEngine && IsVideoLoaded)
        {
            // The user moved the slider. While dragging, StartSeek was already called on mouse press.
            if (!_engine.IsDragging)
            {
                _engine.StartSeek(false);
                _engine.Seek(value);
            }
            else
            {
                _engine.Seek(value);
            }
        }
    }

    partial void OnDurationChanged(double value)
    {
        UpdateTimeLabel();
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

    /// <summary>
    /// Pauses the video, because the user starts to move the slider.
    /// </summary>
    /// <param name="isDragging">True if the slider is dragged with the mouse. Playback then stays paused until <see cref="CompleteSeek"/>.</param>
    public void StartSeeking(bool isDragging)
    {
        if (!IsVideoLoaded) return;
        _engine.StartSeek(isDragging);
    }

    /// <summary>
    /// Ends the slider movement. Playback continues if the video was playing before.
    /// </summary>
    public void CompleteSeek()
    {
        if (!IsVideoLoaded) return;
        _engine.CompleteSeek();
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
            _engine.Open(path);
            CurrentFilePath = Path.GetFileName(path);
            IsVideoLoaded = true;
            _timer.Start();
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Cannot open {Path.GetFileName(path)}. {ex.Message}";
            CloseFile();
        }
    }

    /// <summary>
    /// Closes the file and shows the welcome screen again.
    /// </summary>
    private void CloseFile()
    {
        _timer.Stop();
        _engine.Close();
        IsVideoLoaded = false;
        CurrentFilePath = null;
        Duration = 0;

        var oldPicture = VideoSource;
        VideoSource = null;
        oldPicture?.Dispose();
        _nextBitmap?.Dispose();
        _nextBitmap = null;
        _previousBitmap?.Dispose();
        _previousBitmap = null;
    }

    /// <summary>
    /// Stops the timer and releases the engine.
    /// </summary>
    public void Dispose()
    {
        _timer.Stop();
        _engine.Dispose();
        VideoSource?.Dispose();
        _nextBitmap?.Dispose();
        _nextBitmap = null;
        _previousBitmap?.Dispose();
        _previousBitmap = null;
    }
}
