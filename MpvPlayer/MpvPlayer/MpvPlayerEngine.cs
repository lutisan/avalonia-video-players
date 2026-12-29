using System;
using HanumanInstitute.LibMpv;

namespace MpvPlayer;

public class MpvPlayerEngine : IDisposable
{
    private MpvContext? _mpv;
    private double _durationSeconds;
    private double _positionSeconds;
    private bool _isPlaying;
    private bool _pausedAtEnd;
    private string? _currentFilePath;

    public event Action<double>? PositionChanged;
    public event Action<double>? DurationChanged;
    public event Action<bool>? PlayStateChanged;

    public MpvContext? Context => _mpv;
    public bool IsPlaying => _isPlaying;
    public double DurationSeconds => _durationSeconds;
    public double PositionSeconds => _positionSeconds;
    public string? CurrentFilePath => _currentFilePath;

    public MpvPlayerEngine()
    {
    }

    public void SetContext(MpvContext context)
    {
        _mpv = context;

        // Without this option, mpv unloads the file at the end and it cannot be played again.
        // It is set by name, because MpvContext.KeepOpen.Set has no effect in LibMpv 0.10.1.
        _mpv.SetPropertyString("keep-open", "yes");
    }

    public void Open(string filePath)
    {
        if (_mpv == null) return;

        _currentFilePath = filePath;
        _durationSeconds = 0;
        _positionSeconds = 0;
        _isPlaying = false;

        // Move the slider back to the start before the duration of the new file arrives.
        // Otherwise the slider keeps the position of the previous file.
        PositionChanged?.Invoke(0);

        // A new file starts playing, unless the user paused the previous one
        if (_pausedAtEnd)
        {
            _pausedAtEnd = false;
            _mpv.Pause.Set(false);
        }

        // Load the file
        _mpv.LoadFile(filePath).Invoke();
    }

    public void Play()
    {
        if (_mpv != null)
        {
            _mpv.Pause.Set(false);
            _isPlaying = true;
            _pausedAtEnd = false;
            PlayStateChanged?.Invoke(true);
        }
    }

    public void Pause()
    {
        if (_mpv != null)
        {
            _mpv.Pause.Set(true);
            _isPlaying = false;
            PlayStateChanged?.Invoke(false);
        }
    }

    public void Seek(double positionSeconds)
    {
        if (_mpv != null)
        {
            // Use accurate and absolute seek
            _mpv.Seek(positionSeconds, SeekOption.Absolute | SeekOption.Exact).Invoke();
            _positionSeconds = positionSeconds;
            PositionChanged?.Invoke(positionSeconds);
        }
    }

    public void UpdatePosition()
    {
        if (_mpv == null) return;

        try
        {
            ReadPlaybackState(_mpv);
        }
        catch (MpvException)
        {
            // mpv has no position or duration while it loads a file and after the end of a file.
            // Without this catch, the exception would stop the timer that calls this method.
        }
    }

    private void ReadPlaybackState(MpvContext mpv)
    {
        // End of the video: pause and go back to the start
        if (_isPlaying && mpv.EofReached.Get() == true)
        {
            Pause();
            Seek(0);
            _pausedAtEnd = true;
            return;
        }

        // Update play state
        bool paused = mpv.Pause.Get() ?? true;
        bool playing = !paused;
        if (_isPlaying != playing)
        {
            _isPlaying = playing;
            PlayStateChanged?.Invoke(_isPlaying);
        }

        // Update duration
        double duration = mpv.Duration.Get() ?? 0.0;
        if (duration != _durationSeconds && duration > 0)
        {
            _durationSeconds = duration;
            DurationChanged?.Invoke(_durationSeconds);
        }

        // Update position
        double position = mpv.TimePos.Get() ?? 0.0;
        if (position != _positionSeconds)
        {
            _positionSeconds = position;
            PositionChanged?.Invoke(_positionSeconds);
        }
    }

    public void Dispose()
    {
        if (_mpv != null)
        {
            _mpv.Dispose();
            _mpv = null;
        }
    }
}
