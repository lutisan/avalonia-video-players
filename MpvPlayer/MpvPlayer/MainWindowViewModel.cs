using System;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Threading;
using HanumanInstitute.LibMpv;

namespace MpvPlayer;

public partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly MpvPlayerEngine _engine;
    private readonly DispatcherTimer _timer;
    private bool _isUpdatingPositionFromEngine;
    private bool _isDragging;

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

    public MpvPlayerEngine Engine => _engine;
    
    private MpvContext? _mpvContext;
    public MpvContext? MpvContext
    {
        get => _mpvContext;
        set
        {
            if (SetProperty(ref _mpvContext, value))
            {
                if (value != null)
                {
                    _engine.SetContext(value);
                }
            }
        }
    }

    public MainWindowViewModel()
    {
        _engine = new MpvPlayerEngine();
        _engine.PositionChanged += OnEnginePositionChanged;
        _engine.DurationChanged += OnEngineDurationChanged;
        _engine.PlayStateChanged += OnPlayStateChanged;

        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _timer.Tick += (s, e) => _engine.UpdatePosition();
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

    private bool _wasPlayingBeforeSeek;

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

    public void Seek(double seconds)
    {
        if (!IsVideoLoaded) return;
        _engine.Seek(seconds);
    }

    public void OpenFile(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

        try
        {
            _engine.Open(path);
            CurrentFilePath = Path.GetFileName(path);
            IsVideoLoaded = true;
            _timer.Start(); // Keep timer running to poll position/duration updates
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
    }
}
