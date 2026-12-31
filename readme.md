# Avalonia Video Players

Three implementations of a video player for [Avalonia UI](https://avaloniaui.net/), each built on a different media backend. The applications have the same window and the same controls, so the backends can be compared side by side.

| Project | Backend | How video gets to the screen | Audio |
| --- | --- | --- | --- |
| [FFmpegPlayer](FFmpegPlayer/) | FFmpeg 8.1 through `FFmpeg.AutoGen` | Frames are decoded in our own loop, converted to BGRA and copied to a `WriteableBitmap` | NAudio (WASAPI on Windows, ALSA on Linux) |
| [GStreamerPlayer](GStreamerPlayer/) | GStreamer through `GstSharpBundle` | `playbin` delivers RGBA frames to an `appsink`, which are copied to a `WriteableBitmap` | GStreamer |
| [MpvPlayer](MpvPlayer/) | libmpv through `HanumanInstitute.LibMpv` | libmpv renders into the `MpvView` control; on Linux with software drawing | libmpv |

The common look (colours, sizes, icons and styles) is in one shared project, [PlayerStyles](PlayerStyles/).

All three players are proof-of-concept applications, not reusable controls or NuGet packages.

## Features

- Open a video file (`mp4`, `mkv`, `avi`, `mov`, `webm`)
- Play and pause
- Seek with the position slider, using the mouse or the arrow keys
- Show the current position and the duration
- Pause and go back to the start at the end of the video

FFmpegPlayer also updates the picture while the slider is being dragged. The other two seek when the slider is released.

## Known limitations

Files that cannot be played, for example a damaged video or another file type renamed to `.avi`, are not fully handled. All players show an error message below the video, but the rest is outside the scope of the proof of concept.

- FFmpegPlayer rejects such a file and shows the welcome screen.
- GStreamerPlayer and MpvPlayer treat it as an open video: the welcome screen disappears and the play button is enabled, but there is nothing to play.

## Requirements

- Windows x64, or Linux x64 (tested on Ubuntu 26.04 in WSL 2)
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- An IDE that supports `.slnx` solutions, for example a current Visual Studio or Rider (optional)

## Getting started

### 1. Install the native libraries

#### Windows

The native FFmpeg and libmpv libraries are not stored in this repository, because some of them are larger than GitHub's 100 MB file limit. Download them once after cloning, in PowerShell:

```powershell
./FFmpegPlayer/setup_native.ps1
./MpvPlayer/setup_native.ps1
```

| Project | Native libraries | Source |
| --- | --- | --- |
| FFmpegPlayer | FFmpeg 8.1.1 (`avcodec-62.dll` and others) | [GyanD/codexffmpeg](https://github.com/GyanD/codexffmpeg/releases), fixed version |
| MpvPlayer | libmpv 0.42.0 (`libmpv-2.dll`) | [mpv-player/mpv](https://github.com/mpv-player/mpv/releases), fixed version |
| GStreamerPlayer | GStreamer 1.24 | Restored from NuGet, no setup needed |

The solution builds without these files, but FFmpegPlayer cannot open a video and MpvPlayer does not start.

#### Linux

The players use the libraries of the system, so the PowerShell scripts are not needed. On Ubuntu 26.04, install the .NET SDK and the libraries of the players that you want to run:

```bash
sudo apt update
sudo apt install dotnet-sdk-10.0

# FFmpegPlayer
sudo apt install libavcodec62 libavformat62 libavutil60 libswscale9 libswresample6 libasound2t64 libasound2-plugins

# GStreamerPlayer
sudo apt install gstreamer1.0-plugins-base gstreamer1.0-plugins-good gstreamer1.0-plugins-bad gstreamer1.0-libav gstreamer1.0-pulseaudio gstreamer1.0-alsa libgstreamer-plugins-bad1.0-0 libgstrtspserver-1.0-0 libges-1.0-0

# MpvPlayer
sudo apt install libmpv2
```

A minimal system without a desktop, for example WSL, can also need the libraries of the Avalonia window:

```bash
sudo apt install libx11-6 libice6 libsm6 libfontconfig1 fonts-dejavu-core
```

Other distributions need these versions:

| Project | Needed version | Too old, for example |
| --- | --- | --- |
| FFmpegPlayer | FFmpeg 8 (`libavcodec.so.62`) | Ubuntu 24.04, Debian 13 |
| GStreamerPlayer | Tested only with GStreamer 1.28 | Ubuntu 22.04 (GStreamer 1.20) |
| MpvPlayer | libmpv 0.40 or newer | Ubuntu 24.04 |

FFmpegPlayer plays to the default ALSA device. If it shows `The video plays without sound`, connect this device to PulseAudio or PipeWire, and start the player again:

```bash
sudo cp /etc/alsa/conf.d/99-pulseaudio-default.conf.example /etc/alsa/conf.d/99-pulseaudio-default.conf
```

### 2. Build

The commands are the same on Windows and Linux:

```bash
dotnet build AvaloniaVideoPlayers.slnx
```

### 3. Run

```bash
dotnet run --project FFmpegPlayer/FFmpegPlayer
dotnet run --project GStreamerPlayer/GStreamerPlayer
dotnet run --project MpvPlayer/MpvPlayer
```

The first start of GStreamerPlayer takes longer, because GStreamer scans its plugins. It can also print the warning `External plugin loader failed`; the application still starts.

## Project structure

Each application has the same main files:

| File | Purpose |
| --- | --- |
| `*PlayerEngine.cs` | Wraps the media backend: open, play, pause, seek, position and duration events |
| `MainWindowViewModel.cs` | Player state and commands for the UI |
| `MainWindow.axaml` | Video area and controls |

All three applications reference `PlayerStyles`. A change there applies to every player:

| File | Purpose |
| --- | --- |
| `Values.axaml` | Colours, font sizes, element sizes, margins, padding, spacing and rounded corners |
| `Icons.axaml` | Icon shapes for `PathIcon` |
| `Styles.axaml` | Style classes built from the values and icons, for example `Classes="primary"` for the play button |

Each application loads it in `App.axaml`, after `FluentTheme`:

```xml
<StyleInclude Source="avares://PlayerStyles/Styles.axaml" />
```

The design of the FFmpeg player (audio/video synchronization, seeking, threading) is described in [FFmpegPlayer/README.md](FFmpegPlayer/README.md).

## Third-party licenses

The native libraries have their own licenses. The FFmpeg and libmpv builds that the setup scripts download are GPL builds; check their terms before you distribute an application together with them.
