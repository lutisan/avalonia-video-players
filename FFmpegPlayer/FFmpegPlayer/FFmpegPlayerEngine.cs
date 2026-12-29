using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen;
using NAudio.Wave;
using NAudio.CoreAudioApi;

namespace FFmpegPlayer;

public struct VideoFrame
{
    public byte[] Data;
    public double PresentationTimeSeconds;
}

public class FFmpegPlayerEngine : IDisposable
{
    static FFmpegPlayerEngine()
    {
        // Dynamically locate and load native FFmpeg libraries from application folder
        ffmpeg.RootPath = AppContext.BaseDirectory;
    }

    private readonly object _ffmpegLock = new();
    private unsafe AVFormatContext* _pFormatContext = null;
    private unsafe AVCodecContext* _pVideoCodecContext = null;
    private unsafe AVCodecContext* _pAudioCodecContext = null;
    private unsafe SwsContext* _pSwsContext = null;
    private unsafe SwrContext* _pSwrContext = null;
    private int _videoStreamIndex = -1;
    private int _audioStreamIndex = -1;

    // Audio Output (NAudio)
    private WasapiOut? _wasapiOut;
    private BufferedWaveProvider? _bufferedWaveProvider;
    private long _totalBytesWritten;
    private double _audioClockOffset;

    // Video Output queue
    private readonly ConcurrentQueue<VideoFrame> _videoFrames = new();

    // Fallback clock for video-only files
    private readonly Stopwatch _stopwatch = new();

    // Threading & playback control
    private Task? _decodingTask;
    private CancellationTokenSource? _decodingTaskCancellation;
    private bool _isPlaying;
    private string? _currentFilePath;
    private double _durationSeconds;
    private double _positionSeconds;

    // Seek / drag refinement states
    private bool _isSeeking;
    private double _seekTargetSeconds;
    private bool _isDragging;
    private bool _wasPlayingBeforeSeek;

    public event Action<double>? PositionChanged;
    public event Action<double>? DurationChanged;
    public event Action<bool>? PlayStateChanged;
    public event Action<byte[]>? VideoFrameDecoded;

    public bool IsPlaying => _isPlaying;
    public double DurationSeconds => _durationSeconds;
    public double PositionSeconds => _positionSeconds;
    public string? CurrentFilePath => _currentFilePath;
    public unsafe int VideoWidth => _pVideoCodecContext != null ? _pVideoCodecContext->width : 0;
    public unsafe int VideoHeight => _pVideoCodecContext != null ? _pVideoCodecContext->height : 0;
    public ConcurrentQueue<VideoFrame> VideoFrames => _videoFrames;

    public bool IsDragging
    {
        get => _isDragging;
        set => _isDragging = value;
    }

    public bool WasPlayingBeforeSeek
    {
        get => _wasPlayingBeforeSeek;
        set => _wasPlayingBeforeSeek = value;
    }

    public bool IsSeeking => _isSeeking;

    public unsafe void Open(string filePath)
    {
        // Close any previously opened media file first
        Close();

        _currentFilePath = filePath;
        _durationSeconds = 0;
        _positionSeconds = 0;
        _isPlaying = false;

        // Move the slider back to the start before the duration of the new file arrives.
        // Otherwise the slider keeps the position of the previous file.
        PositionChanged?.Invoke(0);

        // 1. Open the media file and read header information.
        // This allocates _pFormatContext and populates basic metadata.
        AVFormatContext* pFormatContext = null;
        if (ffmpeg.avformat_open_input(&pFormatContext, filePath, null, null) != 0)
        {
            throw new Exception($"Could not open input file: {filePath}");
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

                        // Initialize NAudio WasapiOut Device in shared mode for low latency
                        _wasapiOut = new WasapiOut(AudioClientShareMode.Shared, 100);
                        _bufferedWaveProvider = new BufferedWaveProvider(new WaveFormat(44100, 16, 2))
                        {
                            BufferLength = 1024 * 1024,
                            DiscardOnBufferOverflow = true
                        };
                        _wasapiOut.Init(_bufferedWaveProvider);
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

    public unsafe void Play()
    {
        if (_pFormatContext == null) return;
        if (!_isPlaying)
        {
            _isPlaying = true;
            if (_wasapiOut != null)
            {
                _wasapiOut.Play();
            }
            else
            {
                _stopwatch.Start();
            }
            PlayStateChanged?.Invoke(true);
        }
    }

    public void Pause()
    {
        if (_isPlaying)
        {
            _isPlaying = false;
            if (_wasapiOut != null)
            {
                _wasapiOut.Pause();
            }
            else
            {
                _stopwatch.Stop();
            }
            PlayStateChanged?.Invoke(false);
        }
    }

    public unsafe void StartSeek(bool isDragging)
    {
        if (_pFormatContext == null) return;
        _wasPlayingBeforeSeek = _isPlaying;
        _isDragging = isDragging;
        Pause();
    }

    public unsafe void CompleteSeek()
    {
        if (_pFormatContext == null) return;
        _isDragging = false;
        if (!_isSeeking && _wasPlayingBeforeSeek)
        {
            Play();
        }
    }

    public unsafe void Seek(double seekTimeSeconds)
    {
        if (_pFormatContext == null) return;

        // Ensure we are paused during seek
        Pause();

        lock (_ffmpegLock)
        {
            _isSeeking = true;
            _seekTargetSeconds = seekTimeSeconds;

            // Clear queues & buffers
            while (_videoFrames.TryDequeue(out _)) { }
            if (_bufferedWaveProvider != null)
            {
                _bufferedWaveProvider.ClearBuffer();
            }
            _totalBytesWritten = 0;
            _audioClockOffset = seekTimeSeconds;
            _stopwatch.Reset();

            if (_pFormatContext != null)
            {
                // Perform FFmpeg demuxer seek to closest keyframe before seek position
                long targetValue = (long)(seekTimeSeconds * ffmpeg.AV_TIME_BASE);
                ffmpeg.av_seek_frame(_pFormatContext, -1, targetValue, ffmpeg.AVSEEK_FLAG_BACKWARD);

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
    /// If audio is playing, it derives the clock from NAudio's written vs buffered bytes.
    /// Otherwise, it falls back to a stopwatch elapsed time (useful for video-only files).
    /// </summary>
    public double GetPlaybackTime()
    {
        if (_audioStreamIndex != -1 && _bufferedWaveProvider != null && _wasapiOut != null && _wasapiOut.PlaybackState == PlaybackState.Playing)
        {
            // Calculate playback time based on total bytes written to the wave provider minus the buffered bytes remaining
            double time = _audioClockOffset + (double)(_totalBytesWritten - _bufferedWaveProvider.BufferedBytes) / _bufferedWaveProvider.WaveFormat.AverageBytesPerSecond;
            return Math.Min(time, _durationSeconds);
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

        // Process the queue of decoded video frames
        while (_videoFrames.TryPeek(out var frame))
        {
            // 1. Discard video frames that belong to the past (prior to the seek offset).
            // This prevents "fast time" catchup loops immediately after seeking.
            if (frame.PresentationTimeSeconds < _audioClockOffset - 0.05)
            {
                _videoFrames.TryDequeue(out _);
                continue;
            }

            // 2. Render frames whose presentation time is less than or equal to the master clock
            if (frame.PresentationTimeSeconds <= audioTime)
            {
                _videoFrames.TryDequeue(out frame);

                // Frame-dropping mechanism:
                // If the NEXT frame in the queue is ALSO ready to render (its PTS <= current audioTime),
                // drop this current frame immediately and proceed to render the next frame.
                // This ensures the renderer catches up instantly if decoding fell behind.
                if (_videoFrames.TryPeek(out var nextFrame) && nextFrame.PresentationTimeSeconds <= audioTime)
                {
                    continue; 
                }

                // Fire event to copy frame data onto WriteableBitmap and render in UI
                VideoFrameDecoded?.Invoke(frame.Data);
                break;
            }
            else
            {
                // Frame is in the future relative to the master clock; wait for the clock to catch up.
                break;
            }
        }
    }

    private unsafe void DecodingLoop(CancellationToken token)
    {
        // Allocate packet and frames for decoding and color conversion
        AVPacket* pPacket = ffmpeg.av_packet_alloc();
        AVFrame* pFrame = ffmpeg.av_frame_alloc();
        AVFrame* pConvertedFrame = ffmpeg.av_frame_alloc();

        // Configure the converted frame format to BGRA (matching Avalonia's rendering expectations)
        pConvertedFrame->format = (int)AVPixelFormat.AV_PIX_FMT_BGRA;
        pConvertedFrame->width = _pVideoCodecContext->width;
        pConvertedFrame->height = _pVideoCodecContext->height;
        ffmpeg.av_frame_get_buffer(pConvertedFrame, 32);

        int videoWidth = _pVideoCodecContext->width;
        int videoHeight = _pVideoCodecContext->height;
        int videoBufferSize = videoWidth * videoHeight * 4; // BGRA format uses 4 bytes per pixel

        byte[] audioResampleBuffer = new byte[192000]; // Buffer for resampled audio samples

        try
        {
            while (!token.IsCancellationRequested)
            {
                // Backpressure: pause decoding when the buffers are sufficiently filled.
                // This prevents memory bloat while preserving smooth playback.
                if (_videoFrames.Count > 30 && (_bufferedWaveProvider == null || _bufferedWaveProvider.BufferedBytes > 400000))
                {
                    Thread.Sleep(10);
                    continue;
                }

                int readResult = 0;
                bool isVideoPacket = false;
                bool isAudioPacket = false;

                // Read the next frame/packet of the stream.
                // Wrapped in _ffmpegLock to prevent race conditions with seeking and disposal.
                lock (_ffmpegLock)
                {
                    if (_pFormatContext == null) break;

                    readResult = ffmpeg.av_read_frame(_pFormatContext, pPacket);
                    if (readResult >= 0)
                    {
                        if (pPacket->stream_index == _videoStreamIndex && _pVideoCodecContext != null)
                        {
                            isVideoPacket = true;
                        }
                        else if (pPacket->stream_index == _audioStreamIndex && _pAudioCodecContext != null && _pSwrContext != null && _bufferedWaveProvider != null)
                        {
                            isAudioPacket = true;
                        }
                    }
                }

                if (readResult < 0)
                {
                    // End of file or read error. Sleep briefly to keep thread alive for seeks.
                    Thread.Sleep(50);
                    continue;
                }

                if (isVideoPacket)
                {
                    lock (_ffmpegLock)
                    {
                        if (_pVideoCodecContext == null || _pSwsContext == null)
                        {
                            ffmpeg.av_packet_unref(pPacket);
                            continue;
                        }

                        // Send the video packet to the decoder.
                        if (ffmpeg.avcodec_send_packet(_pVideoCodecContext, pPacket) >= 0)
                        {
                            // Receive decoded frame(s) from the decoder.
                            while (ffmpeg.avcodec_receive_frame(_pVideoCodecContext, pFrame) >= 0)
                            {
                                // Convert video frame from native decoder format (e.g. YUV) to BGRA format.
                                ffmpeg.sws_scale(
                                    _pSwsContext,
                                    pFrame->data,
                                    pFrame->linesize,
                                    0,
                                    videoHeight,
                                    pConvertedFrame->data,
                                    pConvertedFrame->linesize);

                                byte[] frameData = new byte[videoBufferSize];
                                // FFmpeg pads each row to a 32-byte boundary, so rows can be longer than width * 4.
                                // Copy row by row to drop the padding; otherwise the picture is skewed.
                                int rowSize = videoWidth * 4;
                                int sourceStride = pConvertedFrame->linesize[0];
                                for (int row = 0; row < videoHeight; row++)
                                {
                                    Marshal.Copy((IntPtr)(pConvertedFrame->data[0] + row * sourceStride), frameData, row * rowSize, rowSize);
                                }

                                // Calculate the frame's Presentation Time Stamp (PTS) in seconds.
                                double pts = 0;
                                if (pFrame->best_effort_timestamp != ffmpeg.AV_NOPTS_VALUE)
                                {
                                    var tb = _pFormatContext->streams[_videoStreamIndex]->time_base;
                                    pts = pFrame->best_effort_timestamp * (double)tb.num / tb.den;
                                }

                                // Handle seeking states:
                                if (_isSeeking)
                                {
                                    // Skip video frames before the seek target to catch up quickly.
                                    if (pts < _seekTargetSeconds - 0.08)
                                    {
                                        continue;
                                    }

                                    // Render target frame immediately so the UI updates during dragging/seeks.
                                    _isSeeking = false;
                                    VideoFrameDecoded?.Invoke(frameData);

                                    // Resume playback if the player was playing before the seek and the user is not actively dragging.
                                    if (_wasPlayingBeforeSeek && !_isDragging)
                                    {
                                        Task.Run(() => Play());
                                    }

                                    continue;
                                }

                                // Enqueue the decoded frame for sync playback.
                                _videoFrames.Enqueue(new VideoFrame
                                {
                                    Data = frameData,
                                    PresentationTimeSeconds = pts
                                });
                            }
                        }
                    }
                }
                else if (isAudioPacket)
                {
                    lock (_ffmpegLock)
                    {
                        if (_pAudioCodecContext == null || _pSwrContext == null)
                        {
                            ffmpeg.av_packet_unref(pPacket);
                            continue;
                        }

                        // Send the audio packet to the decoder.
                        if (ffmpeg.avcodec_send_packet(_pAudioCodecContext, pPacket) >= 0)
                        {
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
                                            int bytesWritten = converted * 2 * 2;
                                            _bufferedWaveProvider?.AddSamples(audioResampleBuffer, 0, bytesWritten);
                                            Interlocked.Add(ref _totalBytesWritten, bytesWritten);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                lock (_ffmpegLock)
                {
                    ffmpeg.av_packet_unref(pPacket);
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Decoding loop error: {ex.Message}");
        }
        finally
        {
            ffmpeg.av_packet_free(&pPacket);
            ffmpeg.av_frame_free(&pFrame);
            ffmpeg.av_frame_free(&pConvertedFrame);
        }
    }

    public unsafe void Close()
    {
        Pause();

        // Stop background thread
        _isPlaying = false;
        _decodingTaskCancellation?.Cancel();
        try
        {
            _decodingTask?.Wait();
        }
        catch { }
        _decodingTaskCancellation?.Dispose();
        _decodingTaskCancellation = null;
        _decodingTask = null;

        // Clean queues
        while (_videoFrames.TryDequeue(out _)) { }

        // Clean NAudio
        if (_wasapiOut != null)
        {
            _wasapiOut.Stop();
            _wasapiOut.Dispose();
            _wasapiOut = null;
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

    public void Dispose()
    {
        Close();
    }
}
