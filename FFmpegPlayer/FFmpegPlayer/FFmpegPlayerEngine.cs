using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen;
using NAudio.Wave;
using NAudio.CoreAudioApi;
using NAudio.Wave.Alsa;

namespace FFmpegPlayer;

/// <summary>
/// A decoded picture that waits for its display time.
/// </summary>
public struct VideoFrame
{
    /// <summary>
    /// The pixels in BGRA format, 4 bytes per pixel, without padding between the rows.
    /// </summary>
    public byte[] Data;

    /// <summary>
    /// The time in the video, in seconds, when the picture must be shown.
    /// </summary>
    public double PresentationTimeSeconds;
}

/// <summary>
/// Plays a video file with FFmpeg (reading and decoding) and NAudio (sound).
/// </summary>
/// <remarks>
/// Two threads work together. A background task reads and decodes the file (<see cref="DecodingLoop"/>).
/// The UI thread shows the pictures at the right time (<see cref="UpdateSync"/>) and handles play, pause and seek.
/// The audio is the master clock; a file without audio uses a stopwatch.
/// Lock order: never wait for _ffmpegLock while holding _playbackLock.
/// </remarks>
public class FFmpegPlayerEngine : IDisposable
{
    static FFmpegPlayerEngine()
    {
        // Windows: load the FFmpeg libraries from the application folder.
        // Linux: an empty path makes the system find the installed libraries.
        ffmpeg.RootPath = OperatingSystem.IsLinux() ? "" : AppContext.BaseDirectory;
    }

    // Decoding stops when this many pictures wait for display. A decoded 1080p picture takes about 8 MB.
    private const int MaxVideoFrames = 10;
    // Reading continues until this much audio is buffered (about 2.3 seconds)
    private const int MinAudioBytes = 400000;
    // If the audio is this far behind the video in the file, the gap is filled with silence
    private const double MaxAudioGapSeconds = 3;
    // Silence after the end of the video. The device plays sound later than it takes it,
    // so without more sound the clock would stop shortly before the end.
    private const double EndSilenceSeconds = 1;
    // The time from choosing a picture until it is on the screen (measured: about 55 ms on Windows, 30 ms on Linux).
    // During playback, pictures are chosen this much earlier.
    private const double PictureDelaySeconds = 0.04;
    // The smooth clock removes this part of its difference to the sound position at each update.
    // A small part is enough to follow the sound, and the steps of the sound position stay invisible.
    private const double ClockCorrection = 0.05;
    // With a larger difference, for example after a sound dropout, the clock is set to the sound position
    private const double MaxClockErrorSeconds = 0.1;
    // Compensates rounding when a seek target is compared with the time of a frame
    private const double SeekToleranceSeconds = 0.001;

    // Protects all FFmpeg pointers below. FFmpeg contexts are not thread-safe,
    // and a seek on the UI thread must not run while the decoding thread uses them.
    private readonly object _ffmpegLock = new();
    // Protects the play/pause/seek state, which is used by the UI thread and the decoding thread
    private readonly object _playbackLock = new();
    private unsafe AVFormatContext* _pFormatContext = null;
    private unsafe AVCodecContext* _pVideoCodecContext = null;
    private unsafe AVCodecContext* _pAudioCodecContext = null;
    private unsafe SwsContext* _pSwsContext = null;
    private unsafe SwrContext* _pSwrContext = null;
    private int _videoStreamIndex = -1;
    private int _audioStreamIndex = -1;

    // Audio Output (NAudio)
    private IWavePlayer? _audioOutput;
    private BufferedWaveProvider? _bufferedWaveProvider;
    // Audio bytes given to NAudio since the last seek, and the video time in seconds where counting started.
    // Together with the bytes still waiting in the buffer and the delay of the sound device, they give the playback time.
    private long _totalBytesWritten;
    private double _audioClockOffset;

    // The smooth clock: its last time and the time since then (see SmoothSoundPosition)
    private double _smoothClockSeconds;
    private readonly Stopwatch _sinceLastClockUpdate = new();
    // Playback was started, so the smooth clock must begin at the current sound position
    private volatile bool _restartSmoothClock;

    // Video Output queue
    private readonly ConcurrentQueue<VideoFrame> _videoFrames = new();
    // Picture buffers that can be used again. A new buffer for each frame would fill the memory quickly.
    private readonly ConcurrentBag<byte[]> _freeFrameBuffers = new();

    // Compressed video packets that wait for decoding (AVPacket pointers, protected by _ffmpegLock)
    private readonly Queue<IntPtr> _videoPackets = new();
    // Time of the last video packet read from the file
    private double _lastVideoPacketSeconds;
    // Everything is read from the file
    private bool _endOfFile;
    // Everything is read and decoded; only the waiting frames are left to show
    private volatile bool _videoFinished;

    // Fallback clock for video-only files
    private readonly Stopwatch _stopwatch = new();

    // Threading & playback control
    private Task? _decodingTask;
    private CancellationTokenSource? _decodingTaskCancellation;
    private volatile bool _isPlaying;
    private string? _currentFilePath;
    private double _durationSeconds;
    private double _positionSeconds;
    // A file was opened and none of its pictures was shown yet
    private bool _isFirstPicture;

    // Seek / drag refinement states
    // True from the start of a seek until the target frame is found
    private volatile bool _isSeeking;
    private double _seekTargetSeconds;
    private volatile bool _isDragging;
    // Playback must continue after the seek (protected by _playbackLock)
    private bool _wasPlayingBeforeSeek;
    // The last decoded frame that is not after the seek target
    private unsafe AVFrame* _pSeekCandidate = null;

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
    /// Raised with the BGRA pixels of the next picture to show, on the UI thread or on the decoding thread.
    /// Give the buffer back with <see cref="ReturnFrameBuffer"/> after copying it.
    /// </summary>
    public event Action<byte[]>? VideoFrameDecoded;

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
    /// The width of the picture in pixels; 0 if no file is open.
    /// </summary>
    public unsafe int VideoWidth => _pVideoCodecContext != null ? _pVideoCodecContext->width : 0;

    /// <summary>
    /// The height of the picture in pixels; 0 if no file is open.
    /// </summary>
    public unsafe int VideoHeight => _pVideoCodecContext != null ? _pVideoCodecContext->height : 0;

    /// <summary>
    /// The decoded pictures that wait for their display time.
    /// </summary>
    public ConcurrentQueue<VideoFrame> VideoFrames => _videoFrames;

    /// <summary>
    /// True while the user drags the slider. Playback stays paused during that time.
    /// </summary>
    public bool IsDragging
    {
        get => _isDragging;
        set => _isDragging = value;
    }

    /// <summary>
    /// True if playback continues after the current seek.
    /// </summary>
    public bool WasPlayingBeforeSeek
    {
        get => _wasPlayingBeforeSeek;
        set => _wasPlayingBeforeSeek = value;
    }

    /// <summary>
    /// True while the target frame of a seek is being decoded.
    /// </summary>
    public bool IsSeeking => _isSeeking;

    /// <summary>
    /// Opens a video file and prepares the first pictures. The video stays paused until <see cref="Play"/>.
    /// </summary>
    /// <param name="filePath">The full path of the file.</param>
    /// <exception cref="Exception">The file is damaged, has no video or its format is not supported.</exception>
    public unsafe void Open(string filePath)
    {
        // Close any previously opened media file first
        Close();

        _currentFilePath = filePath;
        _durationSeconds = 0;
        _positionSeconds = 0;
        _isPlaying = false;
        _isFirstPicture = true;

        // Move the slider back to the start before the duration of the new file arrives.
        // Otherwise the slider keeps the position of the previous file.
        PositionChanged?.Invoke(0);

        // 1. Open the media file and read header information.
        // This allocates _pFormatContext and populates basic metadata.
        AVFormatContext* pFormatContext = null;
        if (ffmpeg.avformat_open_input(&pFormatContext, filePath, null, null) != 0)
        {
            throw new Exception("The file is damaged or its format is not supported.");
        }
        _pFormatContext = pFormatContext;

        // 2. Retrieve stream information from the format context.
        // Some formats (like MPEG) do not have header stream info, so we must analyze the packets.
        if (ffmpeg.avformat_find_stream_info(_pFormatContext, null) < 0)
        {
            throw new Exception("Could not find stream information.");
        }

        // 3. Find the best video and audio stream indices.
        for (int i = 0; i < _pFormatContext->nb_streams; i++)
        {
            if (_pFormatContext->streams[i]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
            {
                _videoStreamIndex = i;
            }
            else if (_pFormatContext->streams[i]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO)
            {
                _audioStreamIndex = i;
            }
        }

        if (_videoStreamIndex == -1)
        {
            throw new Exception("No video stream found in the media file.");
        }

        // 4. Initialize the Video Decoder:
        // Find the registered decoder for the video stream's codec ID.
        var pVideoCodec = ffmpeg.avcodec_find_decoder(_pFormatContext->streams[_videoStreamIndex]->codecpar->codec_id);
        if (pVideoCodec == null)
        {
            throw new Exception("Suitable video decoder not found.");
        }
        // Allocate the codec context and copy parameters from the stream configuration.
        _pVideoCodecContext = ffmpeg.avcodec_alloc_context3(pVideoCodec);
        ffmpeg.avcodec_parameters_to_context(_pVideoCodecContext, _pFormatContext->streams[_videoStreamIndex]->codecpar);
        // Open the codec context to begin decoding video frames.
        if (ffmpeg.avcodec_open2(_pVideoCodecContext, pVideoCodec, null) < 0)
        {
            throw new Exception("Could not open video codec.");
        }

        // 5. Configure SwsContext for color space and format conversion.
        // Converts native video format (e.g. YUV420P) to BGRA so it can be rendered by Avalonia WriteableBitmap.
        _pSwsContext = ffmpeg.sws_getContext(
            _pVideoCodecContext->width,
            _pVideoCodecContext->height,
            _pVideoCodecContext->pix_fmt,
            _pVideoCodecContext->width,
            _pVideoCodecContext->height,
            AVPixelFormat.AV_PIX_FMT_BGRA,
            2, // SWS_BILINEAR scaling algorithm
            null, null, null);
        SetColorConversion();

        // 6. Initialize the Audio Decoder if present:
        if (_audioStreamIndex != -1)
        {
            var pAudioCodec = ffmpeg.avcodec_find_decoder(_pFormatContext->streams[_audioStreamIndex]->codecpar->codec_id);
            if (pAudioCodec != null)
            {
                _pAudioCodecContext = ffmpeg.avcodec_alloc_context3(pAudioCodec);
                ffmpeg.avcodec_parameters_to_context(_pAudioCodecContext, _pFormatContext->streams[_audioStreamIndex]->codecpar);
                if (ffmpeg.avcodec_open2(_pAudioCodecContext, pAudioCodec, null) >= 0)
                {
                    // Configure SwrContext for audio resampling.
                    // Resamples any input format (e.g., AAC, MP3, multi-channel) to Stereo 16-bit PCM at 44.1kHz.
                    AVChannelLayout outChannelLayout;
                    ffmpeg.av_channel_layout_default(&outChannelLayout, 2); // 2 channels (Stereo)
                    AVChannelLayout inChannelLayout = _pAudioCodecContext->ch_layout;

                    SwrContext* pSwrContext = null;
                    ffmpeg.swr_alloc_set_opts2(
                        &pSwrContext,
                        &outChannelLayout,
                        AVSampleFormat.AV_SAMPLE_FMT_S16, // Signed 16-bit PCM
                        44100,                            // 44.1kHz sample rate
                        &inChannelLayout,
                        _pAudioCodecContext->sample_fmt,
                        _pAudioCodecContext->sample_rate,
                        0, null);

                    if (pSwrContext != null && ffmpeg.swr_init(pSwrContext) >= 0)
                    {
                        _pSwrContext = pSwrContext;

                        OpenAudioDevice();
                    }
                }
            }
        }

        // 7. Store video duration in seconds.
        if (_pFormatContext->duration != ffmpeg.AV_NOPTS_VALUE)
        {
            _durationSeconds = (double)_pFormatContext->duration / ffmpeg.AV_TIME_BASE;
            DurationChanged?.Invoke(_durationSeconds);
        }

        // 8. Start the background decoding task.
        _decodingTaskCancellation = new CancellationTokenSource();
        _decodingTask = Task.Run(() => DecodingLoop(_decodingTaskCancellation.Token));
    }

    /// <summary>
    /// Selects the colour standard for the conversion to BGRA. HD video uses other factors than SD video,
    /// but FFmpeg always converts with the SD factors if they are not set.
    /// </summary>
    private unsafe void SetColorConversion()
    {
        int* pInverseTable;
        int* pTable;
        int sourceRange, targetRange, brightness, contrast, saturation;
        if (ffmpeg.sws_getColorspaceDetails(_pSwsContext, &pInverseTable, &sourceRange, &pTable, &targetRange, &brightness, &contrast, &saturation) < 0)
        {
            return; // The video is not in a YUV format, so no factors are needed
        }

        var colorSpace = _pVideoCodecContext->colorspace;
        if (colorSpace == AVColorSpace.AVCOL_SPC_UNSPECIFIED)
        {
            // The file does not name its standard. Decide by the picture size, like other players do.
            bool isHd = _pVideoCodecContext->width >= 1280 || _pVideoCodecContext->height > 576;
            colorSpace = isHd ? AVColorSpace.AVCOL_SPC_BT709 : AVColorSpace.AVCOL_SPC_SMPTE170M;
        }

        // Full range uses the values 0-255 for the brightness, the usual limited range only 16-235
        if (_pVideoCodecContext->color_range == AVColorRange.AVCOL_RANGE_JPEG)
        {
            sourceRange = 1;
        }

        var factors = *(int_array4*)ffmpeg.sws_getCoefficients((int)colorSpace);
        var targetFactors = *(int_array4*)pTable;
        ffmpeg.sws_setColorspaceDetails(_pSwsContext, factors, sourceRange, targetFactors, targetRange, brightness, contrast, saturation);
    }

    /// <summary>
    /// Creates the sound output of the operating system: WASAPI on Windows, ALSA on Linux.
    /// </summary>
    /// <returns>The output for the default sound device.</returns>
    private static IWavePlayer CreateAudioOutput()
    {
        // Shared mode with a delay of 100 ms
        if (OperatingSystem.IsWindows()) return new WasapiOut(AudioClientShareMode.Shared, 100);
        if (OperatingSystem.IsLinux()) return new AlsaOut();
        throw new PlatformNotSupportedException("Sound output is supported only on Windows and Linux.");
    }

    /// <summary>
    /// Prepares the default sound device. Without one, the video plays silently.
    /// </summary>
    private void OpenAudioDevice()
    {
        try
        {
            _audioOutput = CreateAudioOutput();
            // Room for 6 seconds of sound (about 1 MB)
            _bufferedWaveProvider = new BufferedWaveProvider(new WaveFormat(44100, 16, 2), TimeSpan.FromSeconds(6))
            {
                DiscardOnBufferOverflow = true
            };
            _audioOutput.Init(_bufferedWaveProvider);
        }
        catch (Exception ex)
        {
            // For example, the computer has no sound device. Play the video without sound;
            // the stopwatch is the clock then.
            _audioOutput?.Dispose();
            _audioOutput = null;
            _bufferedWaveProvider = null;
            ErrorOccurred?.Invoke($"The video plays without sound. {ex.Message}");
        }
    }

    /// <summary>
    /// Starts or continues playback.
    /// </summary>
    public unsafe void Play()
    {
        lock (_playbackLock)
        {
            if (_pFormatContext == null) return;
            _wasPlayingBeforeSeek = false;
            if (!_isPlaying)
            {
                _restartSmoothClock = true;
                _isPlaying = true;
                if (_audioOutput != null)
                {
                    _audioOutput.Play();
                }
                else
                {
                    _stopwatch.Start();
                }
                PlayStateChanged?.Invoke(true);
            }
        }
    }

    /// <summary>
    /// Pauses the video at the current position.
    /// </summary>
    public void Pause()
    {
        lock (_playbackLock)
        {
            if (_isPlaying)
            {
                _isPlaying = false;
                if (_audioOutput != null)
                {
                    _audioOutput.Pause();
                }
                else
                {
                    _stopwatch.Stop();
                }
                PlayStateChanged?.Invoke(false);
            }
        }
    }

    /// <summary>
    /// Pauses for a seek and remembers whether playback must continue afterwards.
    /// </summary>
    /// <param name="isDragging">True if the user drags the slider. Playback then stays paused until <see cref="CompleteSeek"/>.</param>
    public unsafe void StartSeek(bool isDragging)
    {
        lock (_playbackLock)
        {
            if (_pFormatContext == null) return;

            // A new seek can start before the previous one has resumed playback.
            // The player is paused then, but it must still resume after the last seek.
            _wasPlayingBeforeSeek |= _isPlaying;
            _isDragging = isDragging;
            Pause();
        }
    }

    /// <summary>
    /// Ends dragging. Playback continues as soon as the target frame is shown.
    /// </summary>
    public void CompleteSeek()
    {
        _isDragging = false;
        ResumeAfterSeek();
    }

    /// <summary>
    /// Continues playback if the player was playing before the seek,
    /// the target frame is shown and the user is not dragging the slider.
    /// </summary>
    private void ResumeAfterSeek()
    {
        lock (_playbackLock)
        {
            if (_wasPlayingBeforeSeek && !_isSeeking && !_isDragging)
            {
                Play();
            }
        }
    }

    /// <summary>
    /// Jumps to a position. The decoding thread then finds and shows the exact frame.
    /// </summary>
    /// <param name="seekTimeSeconds">The new position in seconds.</param>
    public unsafe void Seek(double seekTimeSeconds)
    {
        if (_pFormatContext == null) return;

        // Ensure we are paused during seek
        Pause();

        lock (_ffmpegLock)
        {
            _isSeeking = true;
            _seekTargetSeconds = seekTimeSeconds;
            _isFirstPicture = false; // The seek shows its own picture

            // Clear queues & buffers
            ClearVideoQueues();
            if (_bufferedWaveProvider != null)
            {
                _bufferedWaveProvider.ClearBuffer();
            }
            _totalBytesWritten = 0;
            _audioClockOffset = seekTimeSeconds;
            _stopwatch.Reset();

            if (_pFormatContext != null)
            {
                // Perform FFmpeg demuxer seek to closest keyframe before seek position.
                // The time is rounded down, so the seek never lands on a frame after the target.
                var timeBase = _pFormatContext->streams[_videoStreamIndex]->time_base;
                long targetValue = (long)Math.Floor(seekTimeSeconds * timeBase.den / timeBase.num);
                ffmpeg.av_seek_frame(_pFormatContext, _videoStreamIndex, targetValue, ffmpeg.AVSEEK_FLAG_BACKWARD);

                // Flush decoder buffers to avoid artifacts from old packets
                if (_pVideoCodecContext != null) ffmpeg.avcodec_flush_buffers(_pVideoCodecContext);
                if (_pAudioCodecContext != null) ffmpeg.avcodec_flush_buffers(_pAudioCodecContext);
            }
        }

        // Update position to update slider UI
        _positionSeconds = seekTimeSeconds;
        PositionChanged?.Invoke(seekTimeSeconds);
    }

    /// <summary>
    /// Calculates the current playback clock position in seconds.
    /// If audio is playing, it is the time of the sound that is heard now.
    /// Otherwise, it falls back to a stopwatch elapsed time (useful for video-only files).
    /// </summary>
    /// <returns>The position in seconds, not more than the duration.</returns>
    public double GetPlaybackTime()
    {
        if (_audioStreamIndex != -1 && _bufferedWaveProvider != null && _audioOutput != null && _audioOutput.PlaybackState == PlaybackState.Playing)
        {
            // The sound that the device has taken from the buffer
            double time = _audioClockOffset + (double)(_totalBytesWritten - _bufferedWaveProvider.BufferedBytes) / _bufferedWaveProvider.WaveFormat.AverageBytesPerSecond;
            // The device plays it later. Without this delay, the picture would be shown before its sound.
            if (_audioOutput is IWaveLatency output) time -= output.CurrentLatency.TotalSeconds;
            // After a seek, the device can still play old sound. The clock waits at the start position until then.
            return Math.Min(Math.Max(SmoothSoundPosition(time), _audioClockOffset), _durationSeconds);
        }
        else
        {
            // Fallback stopwatch clock when audio is not actively playing or not present
            double elapsed = _stopwatch.Elapsed.TotalSeconds;
            double time = _audioClockOffset + elapsed;
            return Math.Min(time, _durationSeconds);
        }
    }

    /// <summary>
    /// Turns the sound position into a clock that runs evenly.
    /// </summary>
    /// <remarks>
    /// The sound device takes the audio in blocks, so the sound position moves in steps (23 ms with ALSA).
    /// A picture at 60 FPS is shown for 17 ms only, so many pictures would be skipped.
    /// This clock runs with the stopwatch between the steps and slowly follows the sound position.
    /// </remarks>
    /// <param name="soundPosition">The sound position in seconds.</param>
    /// <returns>The smooth position in seconds. It never goes back during playback.</returns>
    private double SmoothSoundPosition(double soundPosition)
    {
        double time = _smoothClockSeconds + _sinceLastClockUpdate.Elapsed.TotalSeconds;
        _sinceLastClockUpdate.Restart();
        double error = soundPosition - time;

        if (_restartSmoothClock)
        {
            _restartSmoothClock = false;
            time = soundPosition;
        }
        else if (Math.Abs(error) > MaxClockErrorSeconds)
        {
            // If the sound stopped, the clock waits for it
            time = Math.Max(soundPosition, _smoothClockSeconds);
        }
        else
        {
            time += error * ClockCorrection;
        }

        _smoothClockSeconds = time;
        return time;
    }

    /// <summary>
    /// Synchronizes video rendering with the current master audio clock.
    /// Called periodically by the UI dispatcher timer (approx. 15ms interval).
    /// </summary>
    public unsafe void UpdateSync()
    {
        if (_pFormatContext == null) return;

        double audioTime = GetPlaybackTime();
        
        // Notify the UI if the playback position has progressed
        if (_isPlaying && audioTime != _positionSeconds)
        {
            _positionSeconds = audioTime;
            PositionChanged?.Invoke(_positionSeconds);
        }

        // The time of the sound when the picture chosen now is on the screen.
        // A paused video must show the exact picture, so it uses the clock without this correction.
        double pictureTime = _isPlaying ? audioTime + PictureDelaySeconds : audioTime;

        // Process the queue of decoded video frames
        while (_videoFrames.TryPeek(out var frame))
        {
            // 1. Discard video frames that belong to the past (prior to the seek offset).
            // This prevents "fast time" catchup loops immediately after seeking.
            if (frame.PresentationTimeSeconds < _audioClockOffset - 0.05)
            {
                _videoFrames.TryDequeue(out _);
                ReturnFrameBuffer(frame.Data);
                continue;
            }

            // 2. Render frames whose presentation time is reached.
            // The first picture of a file is always shown. It can start later than 0, and the clock of a paused video
            // does not reach it, so the window would keep the picture of the previous file.
            if (_isFirstPicture || frame.PresentationTimeSeconds <= pictureTime)
            {
                _videoFrames.TryDequeue(out frame);

                // Frame-dropping mechanism:
                // If the NEXT frame in the queue is ALSO ready to render (its PTS <= pictureTime),
                // drop this current frame immediately and proceed to render the next frame.
                // This ensures the renderer catches up instantly if decoding fell behind.
                if (_videoFrames.TryPeek(out var nextFrame) && nextFrame.PresentationTimeSeconds <= pictureTime)
                {
                    ReturnFrameBuffer(frame.Data);
                    continue; 
                }

                // Fire event to copy frame data onto WriteableBitmap and render in UI
                _isFirstPicture = false;
                VideoFrameDecoded?.Invoke(frame.Data);
                break;
            }
            else
            {
                // Frame is in the future relative to the master clock; wait for the clock to catch up.
                break;
            }
        }

        // End of the video: pause and go back to the start
        if (_isPlaying && !_isSeeking && _videoFinished && _videoFrames.IsEmpty && audioTime >= _durationSeconds)
        {
            Pause();
            Seek(0);
        }
    }

    /// <summary>
    /// The background task. It keeps enough decoded pictures and audio ready until the file is closed.
    /// </summary>
    /// <param name="token">Stops the loop when the file is closed.</param>
    private unsafe void DecodingLoop(CancellationToken token)
    {
        // Allocate packet and frames for decoding and color conversion
        AVPacket* pPacket = ffmpeg.av_packet_alloc();
        AVFrame* pFrame = ffmpeg.av_frame_alloc();
        AVFrame* pConvertedFrame = ffmpeg.av_frame_alloc();
        _pSeekCandidate = ffmpeg.av_frame_alloc();

        // Configure the converted frame format to BGRA (matching Avalonia's rendering expectations)
        pConvertedFrame->format = (int)AVPixelFormat.AV_PIX_FMT_BGRA;
        pConvertedFrame->width = _pVideoCodecContext->width;
        pConvertedFrame->height = _pVideoCodecContext->height;
        ffmpeg.av_frame_get_buffer(pConvertedFrame, 32);

        byte[] audioResampleBuffer = new byte[192000]; // Buffer for resampled audio samples

        try
        {
            while (!token.IsCancellationRequested)
            {
                bool isIdle = false;

                // One step is done completely inside the lock. A seek can only happen between two steps,
                // so a packet read before the seek is never decoded after it.
                lock (_ffmpegLock)
                {
                    if (_pFormatContext == null) break;

                    bool needsVideo = _videoFrames.Count < MaxVideoFrames;
                    bool needsAudio = _bufferedWaveProvider != null && _bufferedWaveProvider.BufferedBytes < MinAudioBytes;

                    if (needsVideo && _videoPackets.TryDequeue(out var queuedPacket))
                    {
                        var pQueuedPacket = (AVPacket*)queuedPacket;
                        DecodeVideoPacket(pQueuedPacket, pFrame, pConvertedFrame);
                        ffmpeg.av_packet_free(&pQueuedPacket);
                    }
                    else if (needsVideo && _endOfFile && !_videoFinished)
                    {
                        // An empty packet makes the decoder return the last frames it still holds
                        DecodeVideoPacket(null, pFrame, pConvertedFrame);
                        if (_isSeeking)
                        {
                            // The seek target is after the last frame, so show the last frame
                            ShowSeekResult(pConvertedFrame);
                        }
                        _videoFinished = true;
                    }
                    else if (needsAudio && IsAudioMissing())
                    {
                        AddSilence();
                    }
                    else if (!_endOfFile && (needsVideo || needsAudio))
                    {
                        ReadPacket(pPacket, pFrame, ref audioResampleBuffer);
                    }
                    else
                    {
                        isIdle = true;
                    }
                }

                if (isIdle)
                {
                    // Enough data is prepared, or the end of the file is reached. Keep the thread alive for seeks.
                    Thread.Sleep(10);
                }
            }
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"The video cannot be decoded. {ex.Message}");
        }
        finally
        {
            ffmpeg.av_packet_free(&pPacket);
            ffmpeg.av_frame_free(&pFrame);
            ffmpeg.av_frame_free(&pConvertedFrame);
            lock (_ffmpegLock)
            {
                var pCandidate = _pSeekCandidate;
                ffmpeg.av_frame_free(&pCandidate);
                _pSeekCandidate = null;
            }
        }
    }

    /// <summary>
    /// Reads the next packet of the file. Audio is decoded immediately, video waits in the packet queue.
    /// </summary>
    private unsafe void ReadPacket(AVPacket* pPacket, AVFrame* pFrame, ref byte[] audioResampleBuffer)
    {
        if (ffmpeg.av_read_frame(_pFormatContext, pPacket) < 0)
        {
            // End of file or read error
            _endOfFile = true;
            return;
        }

        if (pPacket->stream_index == _videoStreamIndex)
        {
            _videoPackets.Enqueue((IntPtr)ffmpeg.av_packet_clone(pPacket));
            if (pPacket->dts != ffmpeg.AV_NOPTS_VALUE)
            {
                var tb = _pFormatContext->streams[_videoStreamIndex]->time_base;
                _lastVideoPacketSeconds = pPacket->dts * (double)tb.num / tb.den;
            }
        }
        else if (pPacket->stream_index == _audioStreamIndex && _pAudioCodecContext != null && _pSwrContext != null && _bufferedWaveProvider != null)
        {
            DecodeAudioPacket(pPacket, pFrame, ref audioResampleBuffer);
        }

        ffmpeg.av_packet_unref(pPacket);
    }

    /// <summary>
    /// Decodes a video packet. During a seek it looks for the target frame, otherwise it adds the frames to the queue.
    /// </summary>
    /// <param name="pPacket">The packet, or null to get the last frames out of the decoder at the end of the file.</param>
    /// <param name="pFrame">Memory for the decoded frame.</param>
    /// <param name="pConvertedFrame">Memory for the frame in BGRA format.</param>
    private unsafe void DecodeVideoPacket(AVPacket* pPacket, AVFrame* pFrame, AVFrame* pConvertedFrame)
    {
        // Send the video packet to the decoder.
        if (ffmpeg.avcodec_send_packet(_pVideoCodecContext, pPacket) < 0) return;

        // Receive decoded frame(s) from the decoder.
        while (ffmpeg.avcodec_receive_frame(_pVideoCodecContext, pFrame) >= 0)
        {
            // Calculate the frame's Presentation Time Stamp (PTS) in seconds.
            double pts = 0;
            if (pFrame->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE)
            {
                var tb = _pFormatContext->streams[_videoStreamIndex]->time_base;
                pts = pFrame->best_effort_timestamp * (double)tb.num / tb.den;
            }

            if (_isSeeking)
            {
                // The picture at the seek target is the last frame that starts at or before the target.
                // It is known only when the first later frame arrives, so keep each frame until then.
                bool isAfterTarget = pts > _seekTargetSeconds + SeekToleranceSeconds;
                if (!isAfterTarget || _pSeekCandidate->buf[0] == null)
                {
                    ffmpeg.av_frame_unref(_pSeekCandidate);
                    ffmpeg.av_frame_ref(_pSeekCandidate, pFrame);
                }
                if (!isAfterTarget) continue;

                // Render target frame immediately so the UI updates during dragging/seeks.
                ShowSeekResult(pConvertedFrame);
            }

            // Enqueue the decoded frame for sync playback.
            _videoFrames.Enqueue(new VideoFrame
            {
                Data = ConvertFrame(pFrame, pConvertedFrame),
                PresentationTimeSeconds = pts
            });
        }
    }

    /// <summary>
    /// Shows the frame found by the seek and resumes playback if needed.
    /// </summary>
    private unsafe void ShowSeekResult(AVFrame* pConvertedFrame)
    {
        if (_pSeekCandidate->buf[0] != null)
        {
            VideoFrameDecoded?.Invoke(ConvertFrame(_pSeekCandidate, pConvertedFrame));
            ffmpeg.av_frame_unref(_pSeekCandidate);
        }

        _isSeeking = false;
        Task.Run(ResumeAfterSeek);
    }

    /// <summary>
    /// Converts a video frame from the native decoder format (e.g. YUV) to BGRA.
    /// </summary>
    private unsafe byte[] ConvertFrame(AVFrame* pFrame, AVFrame* pConvertedFrame)
    {
        int width = pConvertedFrame->width;
        int height = pConvertedFrame->height;

        ffmpeg.sws_scale(
            _pSwsContext,
            pFrame->data,
            pFrame->linesize,
            0,
            height,
            pConvertedFrame->data,
            pConvertedFrame->linesize);

        // FFmpeg pads each row to a 32-byte boundary, so rows can be longer than width * 4.
        // Copy row by row to drop the padding; otherwise the picture is skewed.
        int rowSize = width * 4; // BGRA format uses 4 bytes per pixel
        int sourceStride = pConvertedFrame->linesize[0];
        if (!_freeFrameBuffers.TryTake(out var frameData) || frameData.Length != rowSize * height)
        {
            frameData = new byte[rowSize * height];
        }
        for (int row = 0; row < height; row++)
        {
            Marshal.Copy((IntPtr)(pConvertedFrame->data[0] + row * sourceStride), frameData, row * rowSize, rowSize);
        }
        return frameData;
    }

    /// <summary>
    /// Gives a picture buffer from <see cref="VideoFrameDecoded"/> back after its content was copied.
    /// The engine fills it with a later frame, so the caller must not use it any more.
    /// </summary>
    /// <param name="frameData">The buffer from the event.</param>
    public void ReturnFrameBuffer(byte[] frameData)
    {
        _freeFrameBuffers.Add(frameData);
    }

    /// <summary>
    /// Decodes an audio packet, converts it to 16-bit stereo at 44.1 kHz and gives it to NAudio.
    /// </summary>
    /// <param name="pPacket">The packet.</param>
    /// <param name="pFrame">Memory for the decoded audio.</param>
    /// <param name="audioResampleBuffer">Memory for the converted audio. It grows if needed.</param>
    private unsafe void DecodeAudioPacket(AVPacket* pPacket, AVFrame* pFrame, ref byte[] audioResampleBuffer)
    {
        // Send the audio packet to the decoder.
        if (ffmpeg.avcodec_send_packet(_pAudioCodecContext, pPacket) < 0) return;

        // Receive decoded audio frame(s) from the decoder.
        while (ffmpeg.avcodec_receive_frame(_pAudioCodecContext, pFrame) >= 0)
        {
            // Calculate the audio frame's PTS.
            double pts = 0;
            if (pFrame->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE)
            {
                var tb = _pFormatContext->streams[_audioStreamIndex]->time_base;
                pts = pFrame->best_effort_timestamp * (double)tb.num / tb.den;
            }

            // Discard audio before the seek target to prevent out-of-sync audio bleed.
            if (_isSeeking && pts < _seekTargetSeconds)
            {
                continue;
            }

            long delay = ffmpeg.swr_get_delay(_pSwrContext, pFrame->sample_rate);
            int outSamples = (int)ffmpeg.av_rescale_rnd(
                delay + pFrame->nb_samples,
                44100,
                pFrame->sample_rate,
                AVRounding.AV_ROUND_UP);

            int bufferSizeNeeded = outSamples * 2 * 2;
            if (audioResampleBuffer.Length < bufferSizeNeeded)
            {
                Array.Resize(ref audioResampleBuffer, bufferSizeNeeded);
            }

            fixed (byte* pOut = audioResampleBuffer)
            {
                byte*[] outPtrs = new byte*[] { pOut };
                fixed (byte** ppOut = outPtrs)
                {
                    byte** ppIn = (byte**)pFrame->extended_data;
                    int converted = ffmpeg.swr_convert(
                        _pSwrContext,
                        ppOut,
                        outSamples,
                        ppIn,
                        pFrame->nb_samples);

                    if (converted > 0)
                    {
                        AddAudio(audioResampleBuffer, converted * 2 * 2);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Gives audio to NAudio and counts it for the master clock.
    /// </summary>
    /// <param name="data">16-bit stereo samples at 44.1 kHz.</param>
    /// <param name="length">The number of bytes to use from <paramref name="data"/>.</param>
    private void AddAudio(byte[] data, int length)
    {
        _bufferedWaveProvider?.AddSamples(data, 0, length);
        Interlocked.Add(ref _totalBytesWritten, length);
    }

    /// <summary>
    /// Checks if the file has no more audio for the current position, for example because the audio track
    /// is shorter than the video. The audio is the master clock, so the video would stop without it.
    /// </summary>
    private bool IsAudioMissing()
    {
        double audioEnd = _audioClockOffset + (double)_totalBytesWritten / _bufferedWaveProvider!.WaveFormat.AverageBytesPerSecond;
        if (_endOfFile) return audioEnd < _durationSeconds + EndSilenceSeconds;
        return _lastVideoPacketSeconds > audioEnd + MaxAudioGapSeconds;
    }

    /// <summary>
    /// Adds 0.1 seconds of silence, so the master clock keeps running.
    /// </summary>
    private void AddSilence()
    {
        // 0.1 seconds of 16-bit stereo at 44.1 kHz
        AddAudio(new byte[17640], 17640);
    }

    /// <summary>
    /// Removes all waiting video packets and frames. The caller must hold _ffmpegLock.
    /// </summary>
    private unsafe void ClearVideoQueues()
    {
        while (_videoPackets.TryDequeue(out var queuedPacket))
        {
            var pQueuedPacket = (AVPacket*)queuedPacket;
            ffmpeg.av_packet_free(&pQueuedPacket);
        }
        while (_videoFrames.TryDequeue(out var frame))
        {
            ReturnFrameBuffer(frame.Data);
        }

        if (_pSeekCandidate != null) ffmpeg.av_frame_unref(_pSeekCandidate);
        _lastVideoPacketSeconds = 0;
        _endOfFile = false;
        _videoFinished = false;
    }

    /// <summary>
    /// Stops playback and releases everything that belongs to the open file.
    /// </summary>
    /// <remarks>
    /// The order is important: the decoding task must end before the FFmpeg memory is released,
    /// because it would otherwise use released memory and crash the application.
    /// </remarks>
    public unsafe void Close()
    {
        lock (_playbackLock)
        {
            Pause();
            _wasPlayingBeforeSeek = false;
            _isDragging = false;
        }

        // Stop background thread
        _decodingTaskCancellation?.Cancel();
        try
        {
            // The task only raises events that are posted to the UI thread, so waiting here cannot block forever
            _decodingTask?.Wait();
        }
        catch { }
        _decodingTaskCancellation?.Dispose();
        _decodingTaskCancellation = null;
        _decodingTask = null;

        // Clean queues
        ClearVideoQueues();
        _freeFrameBuffers.Clear();
        _isSeeking = false;

        // Clean NAudio
        if (_audioOutput != null)
        {
            _audioOutput.Stop();
            _audioOutput.Dispose();
            _audioOutput = null;
        }
        _bufferedWaveProvider = null;
        _totalBytesWritten = 0;
        _audioClockOffset = 0;
        _stopwatch.Reset();

        // Clean FFmpeg
        if (_pFormatContext != null)
        {
            fixed (AVFormatContext** ppFormatContext = &_pFormatContext)
            {
                ffmpeg.avformat_close_input(ppFormatContext);
            }
            _pFormatContext = null;
        }

        if (_pVideoCodecContext != null)
        {
            var pContext = _pVideoCodecContext;
            ffmpeg.avcodec_free_context(&pContext);
            _pVideoCodecContext = null;
        }

        if (_pAudioCodecContext != null)
        {
            var pContext = _pAudioCodecContext;
            ffmpeg.avcodec_free_context(&pContext);
            _pAudioCodecContext = null;
        }

        if (_pSwsContext != null)
        {
            ffmpeg.sws_freeContext(_pSwsContext);
            _pSwsContext = null;
        }

        if (_pSwrContext != null)
        {
            var pContext = _pSwrContext;
            ffmpeg.swr_free(&pContext);
            _pSwrContext = null;
        }

        _videoStreamIndex = -1;
        _audioStreamIndex = -1;
        _currentFilePath = null;
        _durationSeconds = 0;
        _positionSeconds = 0;
    }

    /// <summary>
    /// Closes the file and releases the engine.
    /// </summary>
    public void Dispose()
    {
        Close();
    }
}
