using System;
using HanumanInstitute.LibMpv;
using HanumanInstitute.LibMpv.Core;

namespace MpvPlayer;

/// <summary>
/// Plays a video file with libmpv.
/// </summary>
/// <remarks>
/// mpv reads, decodes, synchronizes and draws the video itself. This class only sends commands
/// and reads the state. The mpv instance is created by the video control in the window,
/// so nothing works before <see cref="SetContext"/> was called.
/// </remarks>
public class MpvPlayerEngine : IDisposable
{
    private MpvContext? _mpv;
    private double _durationSeconds;
    private double _positionSeconds;
    private bool _isPlaying;
    // True if the video was paused because it ended, not by the user
    private bool _pausedAtEnd;
    private string? _currentFilePath;

    /// <summary>
    /// Raised with the new playback position in seconds.
    /// </summary>
    public event Action<double>? PositionChanged;

    /// <summary>
    /// Raised with the length of the video in seconds when it is known.
    /// </summary>
    public event Action<double>? DurationChanged;

    /// <summary>
    /// Raised with true when playback starts and with false when it pauses.
    /// </summary>
    public event Action<bool>? PlayStateChanged;

    /// <summary>
    /// Raised with a message for the user when a file cannot be played correctly.
    /// </summary>
    public event Action<string>? ErrorOccurred;

    /// <summary>
    /// The mpv player instance; null until the video control has created it.
    /// </summary>
    public MpvContext? Context => _mpv;

    /// <summary>
    /// True while the video is playing.
    /// </summary>
    public bool IsPlaying => _isPlaying;

    /// <summary>
    /// The length of the video in seconds; 0 if it is not known yet.
    /// </summary>
    public double DurationSeconds => _durationSeconds;

    /// <summary>
    /// The last known playback position in seconds.
    /// </summary>
    public double PositionSeconds => _positionSeconds;

    /// <summary>
    /// The full path of the open file; null if no file was opened.
    /// </summary>
    public string? CurrentFilePath => _currentFilePath;

    /// <summary>
    /// Creates the engine. It needs a context before it can open a file.
    /// </summary>
    public MpvPlayerEngine()
    {
    }

    /// <summary>
    /// Connects the engine with the mpv instance of the video control.
    /// </summary>
    /// <param name="context">The mpv player instance.</param>
    public void SetContext(MpvContext context)
    {
        _mpv = context;

        // Without this option, mpv unloads the file at the end and it cannot be played again.
        // It is set by name, because MpvContext.KeepOpen.Set has no effect in LibMpv 0.10.1.
        _mpv.SetPropertyString("keep-open", "yes");

        if (OperatingSystem.IsLinux())
        {
            // mpv opens the sound output again for each file and tries PipeWire first. If PipeWire is not running,
            // mpv 0.41 sometimes hangs while it closes that attempt, and the window freezes with it.
            // PulseAudio first avoids this. Computers with PipeWire usually provide PulseAudio too.
            _mpv.SetPropertyString("ao", "pulse,pipewire,alsa");
        }

        _mpv.EndFile += OnEndFile;
    }

    /// <summary>
    /// mpv stopped a file. Report it only if the reason was an error.
    /// This runs on a background thread of the library.
    /// </summary>
    private void OnEndFile(object? sender, MpvEndFileEventArgs e)
    {
        if (e.Reason == MpvEndFileReason.Error)
        {
            ErrorOccurred?.Invoke("The file cannot be played. It is damaged or its format is not supported.");
        }
    }

    /// <summary>
    /// Opens a video file. mpv starts to play it immediately, unless the user paused the previous file.
    /// </summary>
    /// <remarks>
    /// A damaged file is not detected here, because mpv opens it in the background.
    /// The error arrives later as <see cref="ErrorOccurred"/>.
    /// </remarks>
    /// <param name="filePath">The full path of the file.</param>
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

    /// <summary>
    /// Starts or continues playback.
    /// </summary>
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

    /// <summary>
    /// Pauses the video at the current position.
    /// </summary>
    public void Pause()
    {
        if (_mpv != null)
        {
            _mpv.Pause.Set(true);
            _isPlaying = false;
            PlayStateChanged?.Invoke(false);
        }
    }

    /// <summary>
    /// Jumps to an exact position. mpv does the seek in the background.
    /// </summary>
    /// <param name="positionSeconds">The new position in seconds.</param>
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

    /// <summary>
    /// Reads the play state, the duration and the position from mpv.
    /// The view model calls it with a timer, on the UI thread.
    /// </summary>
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

    /// <summary>
    /// Compares the state of mpv with the last known state and raises events for the changes.
    /// </summary>
    /// <param name="mpv">The mpv player instance.</param>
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

    /// <summary>
    /// Releases the mpv instance.
    /// </summary>
    public void Dispose()
    {
        if (_mpv != null)
        {
            _mpv.Dispose();
            _mpv = null;
        }
    }
}
