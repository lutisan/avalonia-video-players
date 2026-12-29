using System;
using System.IO;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace FFmpegPlayer;

public partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly FFmpegPlayerEngine _engine;
    private readonly DispatcherTimer _timer;
    private bool _isUpdatingPositionFromEngine;

    [ObservableProperty]
    private string? _currentFilePath;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TogglePlayPauseCommand))]
    private bool _isVideoLoaded;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private double _position;

    [ObservableProperty]
    private double _duration;

    [ObservableProperty]
    private string _timeLabel = "00:00 / 00:00";

    [ObservableProperty]
    private WriteableBitmap? _videoSource;

    public FFmpegPlayerEngine Engine => _engine;

    public MainWindowViewModel()
    {
        _engine = new FFmpegPlayerEngine();
        _engine.PositionChanged += OnEnginePositionChanged;
        _engine.DurationChanged += OnEngineDurationChanged;
        _engine.PlayStateChanged += OnPlayStateChanged;
        _engine.VideoFrameDecoded += OnVideoFrameDecoded;

        // Timer for position updates and frame rendering synchronization (approx 60 FPS)
        _timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(15)
        };
        _timer.Tick += (s, e) =>
        {
            _engine.UpdateSync();
        };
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
            if (VideoSource == null || VideoSource.Size.Width != width || VideoSource.Size.Height != height)
            {
                VideoSource?.Dispose();
                VideoSource = new WriteableBitmap(
                    new PixelSize(width, height),
                    new Vector(96, 96),
                    PixelFormat.Bgra8888,
                    AlphaFormat.Premul);
            }

            using (var locked = VideoSource.Lock())
            {
                Marshal.Copy(frameData, 0, locked.Address, frameData.Length);
            }
            _engine.ReturnFrameBuffer(frameData);

            // Trigger UI update
            var temp = VideoSource;
            VideoSource = null;
            VideoSource = temp;
        });
    }

    partial void OnPositionChanged(double value)
    {
        UpdateTimeLabel();

        if (!_isUpdatingPositionFromEngine && IsVideoLoaded)
        {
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

    public void StartSeeking(bool isDragging)
    {
        if (!IsVideoLoaded) return;
        _engine.StartSeek(isDragging);
    }

    public void CompleteSeek()
    {
        if (!IsVideoLoaded) return;
        _engine.CompleteSeek();
    }

    public void OpenFile(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

        try
        {
            _engine.Open(path);
            CurrentFilePath = Path.GetFileName(path);
            IsVideoLoaded = true;
            _timer.Start();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Error opening video: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        _engine.Dispose();
        VideoSource?.Dispose();
    }
}
