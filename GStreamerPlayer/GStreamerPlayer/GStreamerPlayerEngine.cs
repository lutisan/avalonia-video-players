using System;
using System.IO;
using System.Runtime.InteropServices;
using Gst;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using System.Collections.Generic;
using Avalonia.Threading;

namespace GStreamerPlayer;

/// <summary>
/// Plays a video file with GStreamer.
/// </summary>
/// <remarks>
/// GStreamer reads, decodes and synchronizes the file itself (playbin element). It gives each picture
/// to this class through an appsink element, on its own streaming thread. The picture is copied to a bitmap,
/// which Avalonia shows. <see cref="UpdatePosition"/> must be called regularly, because GStreamer messages
/// are only read there.
/// </remarks>
public class GStreamerPlayerEngine : IDisposable
{
    // Releases a GStreamer object. Needed because Dispose does not do it for samples in GstSharpBundle
    // 1.24.3-preview6, so every picture would stay in memory (8 MB each at 1080p).
    // Check this again after an update of the package: releasing a sample twice crashes the application.
    [DllImport("gstreamer-1.0-0.dll")]
    private static extern void gst_mini_object_unref(IntPtr miniObject);

    // Windows only: ask for a finer system timer and give it back. Every begin needs one end with the same value.
    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint milliseconds);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint milliseconds);

    // The sound output of GStreamer on Windows (wasapi2sink) has a buffer of 200 ms, but reports no delay.
    // Without a correction, the sound is heard about 180 ms after its picture (measured with GStreamer 1.24.3).
    // Measure this again after an update of the package.
    private const long WindowsSoundDelayNanoseconds = 180_000_000;

    private static bool _isInitialized;

    /// <summary>
    /// Makes the binding load the GStreamer libraries that are installed on Linux.
    /// </summary>
    /// <remarks>
    /// The binding asks for Windows file names, for example "gstreamer-1.0-0.dll".
    /// Linux calls the same library "libgstreamer-1.0.so.0".
    /// </remarks>
    private static void UseSystemLibraries()
    {
        NativeLibrary.SetDllImportResolver(typeof(Gst.Application).Assembly, Resolve);
        // This class has its own import, gst_mini_object_unref
        NativeLibrary.SetDllImportResolver(typeof(GStreamerPlayerEngine).Assembly, Resolve);

        static IntPtr Resolve(string name, System.Reflection.Assembly assembly, DllImportSearchPath? path)
        {
            const string suffix = "-0.dll";
            // Zero means: use the normal search
            if (!name.EndsWith(suffix)) return IntPtr.Zero;
            return NativeLibrary.Load($"lib{name[..^suffix.Length]}.so.0");
        }
    }
    
    /// <summary>
    /// Loads GStreamer. This is needed only once in the application.
    /// </summary>
    private static void InitializeGStreamer()
    {
        if (_isInitialized) return;

        // Windows: use the GStreamer files of the NuGet package. Linux: use the installed GStreamer.
        if (OperatingSystem.IsLinux()) UseSystemLibraries();
        else GstSharpBundle.GStreamerBundle.Initialize();

        // Perform the GStreamer framework initialization (gst_init)
        Gst.Application.Init();

        _isInitialized = true;
    }

    private Gst.Pipeline? _pipeline;
    // The element that delivers the pictures of the open file
    private Gst.App.AppSink? _appsink;
    private WriteableBitmap? _bitmap;
    // The pixels of the last picture (protected by _bitmapLock). The same buffer is used for all pictures,
    // because a new one for each picture means about 250 MB per second at 1080p.
    private byte[] _frameData = [];
    // Protects _bitmap: the streaming thread writes to it while the UI thread can replace or dispose it
    private readonly object _bitmapLock = new object();
    private bool _isPlaying;
    private bool _isFineTimerOn;
    private double _durationSeconds;
    private double _positionSeconds;
    private string? _currentFilePath;

    /// <summary>
    /// Raised when a new picture was copied to the bitmap, on the streaming thread or on the UI thread.
    /// </summary>
    public event Action<WriteableBitmap>? FrameReady;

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
    /// The bitmap with the current picture; null until the first picture of a file arrives.
    /// The engine disposes it when another file is opened.
    /// </summary>
    public WriteableBitmap? Bitmap
    {
        get
        {
            lock (_bitmapLock)
            {
                return _bitmap;
            }
        }
    }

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
    /// Creates the engine and loads GStreamer.
    /// </summary>
    public GStreamerPlayerEngine()
    {
        InitializeGStreamer();
    }

    /// <summary>
    /// Opens a video file and shows its first picture. The video stays paused until <see cref="Play"/>.
    /// </summary>
    /// <remarks>
    /// A damaged file is not detected here, because GStreamer opens it in the background.
    /// The error arrives later as <see cref="ErrorOccurred"/>.
    /// </remarks>
    /// <param name="filePath">The full path of the file.</param>
    public void Open(string filePath)
    {
        lock (_bitmapLock)
        {
            _bitmap?.Dispose();
            _bitmap = null;
        }

        if (_pipeline != null)
        {
            // The Null state stops the streaming thread, so no more pictures of the old file arrive
            _pipeline.SetState(Gst.State.Null);
            _pipeline.Dispose();
            _pipeline = null;
            _appsink = null;
        }

        _currentFilePath = filePath;
        _durationSeconds = 0;
        _positionSeconds = 0;
        _isPlaying = false;
        UseFineTimer(false);

        // Move the slider back to the start before the duration of the new file arrives.
        // Otherwise the slider keeps the position of the previous file.
        PositionChanged?.Invoke(0);
        PlayStateChanged?.Invoke(false);

        // Build playbin pipeline
        _pipeline = Gst.ElementFactory.Make("playbin", "playbin") as Gst.Pipeline;
        if (_pipeline == null)
        {
            throw new InvalidOperationException("Failed to create playbin element. Verify GStreamer installation.");
        }

        // Set URI: playbin expects a URI, so if we have a local path we convert it
        var uri = new System.Uri(filePath).AbsoluteUri;
        _pipeline.SetProperty("uri", new GLib.Value(uri));

        // Custom video sink bin (videoconvert ! appsink)
        var bin = new Gst.Bin("video_sink_bin");
        var convert = Gst.ElementFactory.Make("videoconvert", "convert");
        var sink = Gst.ElementFactory.Make("appsink", "video_sink") as Gst.App.AppSink;
        if (sink == null)
        {
            sink = new Gst.App.AppSink("video_sink");
        }

        sink.EmitSignals = true;
        sink.NewSample += OnNewSample;
        sink.NewPreroll += OnNewPreroll;
        
        // Set caps on appsink to force RGBA
        var caps = Gst.Caps.FromString("video/x-raw,format=RGBA");
        sink.SetProperty("caps", new GLib.Value(caps));

        bin.Add(convert, sink);
        convert.Link(sink);

        // Expose sink pad from convert to playbin
        var pad = convert.GetStaticPad("sink");
        var ghostPad = new Gst.GhostPad("sink", pad);
        ghostPad.SetActive(true);
        bin.AddPad(ghostPad);

        _pipeline.SetProperty("video-sink", new GLib.Value(bin));

        // A positive value shows the pictures later. Linux uses another sound output, which reports its delay.
        if (OperatingSystem.IsWindows())
        {
            _pipeline.SetProperty("av-offset", new GLib.Value(WindowsSoundDelayNanoseconds));
        }

        _appsink = sink;

        // Start in Paused state (preroll)
        _pipeline.SetState(Gst.State.Paused);
    }

    /// <summary>
    /// Starts or continues playback.
    /// </summary>
    public void Play()
    {
        if (_pipeline != null)
        {
            _pipeline.SetState(Gst.State.Playing);
            _isPlaying = true;
            UseFineTimer(true);
            PlayStateChanged?.Invoke(true);
        }
    }

    /// <summary>
    /// Pauses the video at the current position.
    /// </summary>
    public void Pause()
    {
        if (_pipeline != null)
        {
            _pipeline.SetState(Gst.State.Paused);
            _isPlaying = false;
            UseFineTimer(false);
            PlayStateChanged?.Invoke(false);
        }
    }

    /// <summary>
    /// Asks Windows for a timer of 1 ms, or gives it back. Does nothing on Linux.
    /// </summary>
    /// <remarks>
    /// GStreamer waits until it is time for the next picture. Without this, Windows ends a wait only about
    /// every 16 ms, so two pictures of a 60 FPS video often arrive together and only the second one is seen.
    /// The finer timer needs a little more power, so it is used only during playback.
    /// </remarks>
    /// <param name="on">True during playback.</param>
    private void UseFineTimer(bool on)
    {
        if (!OperatingSystem.IsWindows() || on == _isFineTimerOn) return;

        if (on) timeBeginPeriod(1);
        else timeEndPeriod(1);
        _isFineTimerOn = on;
    }

    /// <summary>
    /// Jumps to an exact position. GStreamer does the seek in the background.
    /// </summary>
    /// <param name="positionSeconds">The new position in seconds.</param>
    public void Seek(double positionSeconds)
    {
        if (_pipeline != null)
        {
            long targetNs = (long)(positionSeconds * 1_000_000_000.0);
            // Seek using accurate and flushing flags
            bool success = _pipeline.Seek(
                1.0, 
                Gst.Format.Time, 
                Gst.SeekFlags.Flush | Gst.SeekFlags.Accurate, 
                Gst.SeekType.Set, 
                targetNs, 
                Gst.SeekType.None, 
                0);
            
            if (success)
            {
                _positionSeconds = positionSeconds;
                PositionChanged?.Invoke(positionSeconds);
            }
        }
    }

    /// <summary>
    /// Reads GStreamer messages and updates the position and the duration.
    /// The view model calls it with a timer, on the UI thread.
    /// </summary>
    public void UpdatePosition()
    {
        PollBus();
        QueryDurationAndPosition();
    }

    // While playing, GStreamer delivers each picture as a sample, on the streaming thread
    private void OnNewSample(object sender, Gst.App.NewSampleArgs args)
    {
        var sink = (Gst.App.AppSink)sender;
        ShowSample(sink, sink.PullSample());
    }

    // While paused, GStreamer delivers the frame as a preroll instead of a sample.
    // This happens after opening a file and after seeking in a paused video.
    private void OnNewPreroll(object sender, Gst.App.NewPrerollArgs args)
    {
        var sink = (Gst.App.AppSink)sender;
        ShowSample(sink, sink.PullPreroll());
    }

    /// <summary>
    /// Reads the size and the pixels from a GStreamer sample and copies them to the bitmap.
    /// </summary>
    /// <param name="sink">The element that delivered the sample.</param>
    /// <param name="sample">The picture; null at the end of the video.</param>
    private void ShowSample(Gst.App.AppSink sink, Gst.Sample? sample)
    {
        if (sample == null) return;

        try
        {
            using (var buffer = sample.Buffer)
            {
                if (buffer == null) return;
                
                var caps = sample.Caps;
                if (caps == null || caps.IsEmpty) return;
                
                var s = caps.GetStructure(0);
                if (!s.HasField("width") || !s.HasField("height")) return;
                
                int width = (int)s.GetValue("width");
                int height = (int)s.GetValue("height");
                if (width <= 0 || height <= 0) return;
                
                Gst.MapInfo map;
                if (buffer.Map(out map, Gst.MapFlags.Read))
                {
                    try
                    {
                        // Use the pointer. The Data property would create a new array for each picture.
                        UpdateBitmapBuffer(sink, map.DataPtr, (int)map.Size, width, height);
                    }
                    finally
                    {
                        buffer.Unmap(map);
                    }
                }
            }
        }
        finally
        {
            gst_mini_object_unref(sample.Handle);
            sample.Dispose();
        }
    }

    /// <summary>
    /// Copies a picture to the bitmap. A new bitmap is created if there is none or the size is different.
    /// </summary>
    /// <param name="sink">The element that delivered the picture. It shows whether the picture still belongs to the open file.</param>
    /// <param name="srcData">The pixels in RGBA format. The memory belongs to GStreamer and is valid only during this call.</param>
    /// <param name="srcSize">The number of bytes in <paramref name="srcData"/>.</param>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    private void UpdateBitmapBuffer(Gst.App.AppSink sink, IntPtr srcData, int srcSize, int width, int height)
    {
        lock (_bitmapLock)
        {
            if (_frameData.Length != srcSize)
            {
                _frameData = new byte[srcSize];
            }
            Marshal.Copy(srcData, _frameData, 0, srcSize);

            if (_bitmap == null || _bitmap.PixelSize.Width != width || _bitmap.PixelSize.Height != height)
            {
                // Must create WriteableBitmap on the UI thread or Dispatcher
                Dispatcher.UIThread.Post(() =>
                {
                    lock (_bitmapLock)
                    {
                        // Another file was opened in the meantime, so this frame is outdated
                        if (sink != _appsink) return;
                        // A picture with another size arrived in the meantime and is shown instead
                        if (_frameData.Length != srcSize) return;

                        if (_bitmap == null || _bitmap.PixelSize.Width != width || _bitmap.PixelSize.Height != height)
                        {
                            _bitmap?.Dispose();
                            _bitmap = new WriteableBitmap(
                                new PixelSize(width, height),
                                new Vector(96, 96),
                                PixelFormat.Rgba8888,
                                AlphaFormat.Premul);
                        }
                        CopyFrame(_bitmap, _frameData);
                    }

                    FrameReady?.Invoke(this.Bitmap!);
                });
                return; // The frame is shown once the bitmap is created
            }
            
            CopyFrame(_bitmap, _frameData);
        }

        FrameReady?.Invoke(this.Bitmap!);
    }

    /// <summary>
    /// Copies the pixels to the bitmap, but never more than the bitmap can hold.
    /// </summary>
    /// <param name="bitmap">The target.</param>
    /// <param name="srcData">The pixels in RGBA format.</param>
    private static void CopyFrame(WriteableBitmap bitmap, byte[] srcData)
    {
        using (var locked = bitmap.Lock())
        {
            int length = Math.Min(srcData.Length, locked.RowBytes * bitmap.PixelSize.Height);
            System.Runtime.InteropServices.Marshal.Copy(srcData, 0, locked.Address, length);
        }
    }

    /// <summary>
    /// Handles all waiting GStreamer messages: end of the video, errors, and changes of state or duration.
    /// </summary>
    public void PollBus()
    {
        if (_pipeline == null) return;

        var bus = _pipeline.Bus;
        Gst.Message msg;
        while ((msg = bus.Pop()) != null)
        {
            try
            {
                switch (msg.Type)
                {
                    case Gst.MessageType.Eos:
                        Pause();
                        // End of the video: go back to the start
                        Seek(0);
                        break;
                        
                    case Gst.MessageType.Error:
                        msg.ParseError(out GLib.GException err, out _);
                        ErrorOccurred?.Invoke($"The file cannot be played. {err.Message}");
                        break;
                        
                    case Gst.MessageType.StateChanged:
                        if (msg.Src == _pipeline)
                        {
                            msg.ParseStateChanged(out Gst.State oldState, out Gst.State newState, out Gst.State pending);
                            bool playing = (newState == Gst.State.Playing);
                            if (_isPlaying != playing)
                            {
                                _isPlaying = playing;
                                UseFineTimer(playing);
                                PlayStateChanged?.Invoke(_isPlaying);
                            }
                            
                            // Query immediately when state transitions to Paused or Playing (preroll completed)
                            if (newState == Gst.State.Paused || newState == Gst.State.Playing)
                            {
                                QueryDurationAndPosition();
                            }
                        }
                        break;
                        
                    case Gst.MessageType.DurationChanged:
                        QueryDurationAndPosition();
                        break;
                }
            }
            finally
            {
                msg.Dispose();
            }
        }
    }

    /// <summary>
    /// Asks GStreamer for the duration and the position and raises events if they changed.
    /// </summary>
    private void QueryDurationAndPosition()
    {
        if (_pipeline == null) return;

        // Query duration
        if (_pipeline.QueryDuration(Gst.Format.Time, out long durNs))
        {
            double duration = durNs / 1_000_000_000.0;
            if (duration != _durationSeconds && duration > 0)
            {
                _durationSeconds = duration;
                DurationChanged?.Invoke(_durationSeconds);
            }
        }

        // Query position
        if (_pipeline.QueryPosition(Gst.Format.Time, out long posNs))
        {
            double position = posNs / 1_000_000_000.0;
            if (position != _positionSeconds)
            {
                _positionSeconds = position;
                PositionChanged?.Invoke(_positionSeconds);
            }
        }
    }

    /// <summary>
    /// Stops playback and releases the pipeline and the bitmap.
    /// </summary>
    public void Dispose()
    {
        UseFineTimer(false);

        if (_pipeline != null)
        {
            _pipeline.SetState(Gst.State.Null);
            _pipeline.Dispose();
            _pipeline = null;
            _appsink = null;
        }
        lock (_bitmapLock)
        {
            _bitmap?.Dispose();
            _bitmap = null;
        }
    }
}
