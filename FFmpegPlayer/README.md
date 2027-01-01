# MoveStudy - FFmpeg & NAudio Video Player PoC

This folder contains the isolated Proof-of-Concept (PoC) video player implemented using **FFmpeg** (`FFmpeg.AutoGen`) for demuxing/decoding and **NAudio** for audio playback, hosted within an Avalonia UI application.

The goal of this PoC is to achieve smooth, frame-accurate seeking and reliable Audio/Video synchronization using direct low-level APIs without relying on any high-level wrapper libraries.

---

## Architecture & Implementation Details

### 1. Audio Playback
- **Device Backend (Windows)**: Utilizes `NAudio.Wave.WasapiOut` in shared mode (`AudioClientShareMode.Shared`) with a low latency buffer (100ms). WASAPI provides a much more stable and predictable playback clock compared to legacy `WaveOutEvent`.
- **Device Backend (Linux)**: Utilizes `AlsaOut` from `NAudio.Alsa` with the default ALSA device.
- **Audio Resampler**: Uses FFmpeg's `SwrContext` (`swr_convert`) to convert raw decoded audio samples of any format to standard **16-bit PCM Stereo at 44.1kHz**, which is then fed into NAudio's `BufferedWaveProvider`.

### 2. Video Rendering
- **Surface**: Renders directly inside the main Avalonia visual tree via an `Image` control bound to a `WriteableBitmap`.
- **Color Conversion**: Uses FFmpeg's `SwsContext` (`sws_scale`) to convert decoded video frames (YUV420p, NV12, etc.) to **BGRA** format. The colour standard comes from the file; without this information, HD video uses BT.709 and smaller video BT.601.
- **UI Thread Update**: When a video frame is decoded, the raw BGRA buffer is copied directly to the `WriteableBitmap` surface via `Marshal.Copy` in a `WriteableBitmap.Lock()` block, marshaled safely to the UI thread using `Dispatcher.UIThread.Post`. Three bitmaps are used in turn: the one that is shown, the one shown before it, and one for the next frame. Avalonia draws in another thread and can still use the previous bitmap. With only two, some frames of a 60 FPS video were shown in the wrong order.

### 3. Audio/Video Synchronization
- **Master Clock**: Audio acts as the master clock. Playback time is computed as:
  $$PlaybackTime = AudioClockOffset + \frac{TotalBytesWritten - BufferedBytes}{AverageBytesPerSecond} - DeviceDelay$$
- **Device Delay**: The sound device plays the audio about 0.1 seconds after it takes it. NAudio reports this delay (`IWaveLatency.CurrentLatency`) on Windows and Linux. After the end of the file, one second of silence is added, so the clock reaches the end of the video.
- **Picture Delay**: A frame is on the screen about 30 to 55 ms after it is chosen. During playback, frames are therefore chosen 40 ms earlier (`PictureDelaySeconds`).
- **Smooth Clock**: The sound device takes the audio in blocks, so this time moves in steps (23 ms with ALSA). A stopwatch fills the gaps between the steps and slowly follows the audio. Without it, many pictures of a 60 FPS video would be skipped.
- **No Sound Device**: The video plays without sound and uses a stopwatch as the clock, like a file without audio.
- **Video Sync Logic**:
  - During playback, `UpdateSync()` is called each time before Avalonia draws the window (`RequestAnimationFrame`). A `DispatcherTimer` with a 15ms interval calls it while the window is not drawn regularly, for example when the video is paused or the window is minimized.
  - It checks the thread-safe `ConcurrentQueue` of video frames.
  - Video frames whose Presentation Time Stamp (PTS) is reached by the master clock are popped and rendered.
  - **Frame Dropping**: If multiple frames are ready in the queue, late frames are automatically discarded to keep up with the master clock, preventing video drift.

### 4. Backpressure & Queue Control
- Decoded pictures are large (about 8 MB at 1080p), so only 10 of them wait for display. Their buffers are used again for later frames.
- Reading continues until about 2.3 seconds of audio (400 KB) are buffered. Video packets read in the meantime wait in their compressed form, which needs little memory.
- When both are filled, the decoding loop sleeps (`Thread.Sleep(10)`).
- If the audio track is shorter than the video, the rest is filled with silence, because the audio is the master clock.

### 5. Concurrency & Thread Safety
- Direct FFmpeg context calls are not thread-safe. A dedicated lock object (`_ffmpegLock`) synchronizes access to demuxing, decoding, and seeking operations between the background decoding task thread and the UI thread (which handles seeking and disposal).

### 6. Refined Seeking & Dragging State Machine
To avoid desynchronization or fast-forward catchup after seeking, the player implements a custom seeking state machine:
- **Immediate Pause**: Initiating a seek (via slider drag, track click, or keyboard arrows) immediately pauses playback and halts the stopwatch/audio device.
- **Media Discarding**:
  - **Audio**: All decoded audio samples with a PTS older than the seek target are discarded to prevent pre-seek audio bleed.
  - **Video**: FFmpeg's backward seek (`av_seek_frame`) goes to a keyframe before the target. The frames from there are decoded, but not converted or shown.
- **Pre-roll Render**: The last video frame that starts at or before the seek target is rendered immediately to the UI. This provides real-time frame updating under the cursor during active slider dragging.
- **Auto-resume**: Once the seek target frame is rendered, playback automatically resumes *only* if the player was playing before the seek and the user is not actively dragging the slider.
- **End of Video**: The player pauses and goes back to the start.

---

## Setup & Running

### Prerequisites
- .NET 10.0 SDK

### Run Instructions
1. **Windows**: Run the native setup script in PowerShell to download and place the required unmanaged FFmpeg DLLs:
   ```powershell
   ./setup_native.ps1
   ```
   **Linux**: Install FFmpeg 8 and the ALSA libraries from the packages of the system, see [Linux setup](../readme.md#linux).
2. Build the solution:
   ```bash
   dotnet build FFmpegPlayer/FFmpegPlayer.csproj
   ```
3. Run the application:
   ```bash
   dotnet run --project FFmpegPlayer/FFmpegPlayer.csproj
   ```
