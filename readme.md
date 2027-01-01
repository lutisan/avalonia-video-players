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

### 4. Run the Linux version on Windows (WSL)

[WSL 2](https://learn.microsoft.com/windows/wsl/install) shows Linux windows on the Windows desktop, so you can try the Linux version without another computer. All commands in this section are for PowerShell, in the folder of the solution.

Install Ubuntu 26.04 and start it. The first start asks for a new user name and password:

```powershell
wsl --install -d Ubuntu-26.04
wsl -d Ubuntu-26.04
```

`wsl --list --verbose` shows the installed systems and their exact names. In Ubuntu, install the libraries from [Linux](#linux) and the libraries of the Avalonia window. The .NET SDK is not needed there, because the next step builds on Windows. Type `exit` to go back to PowerShell.

Build a player for Linux, for example FFmpegPlayer. The build contains .NET:

```powershell
dotnet publish FFmpegPlayer/FFmpegPlayer -c Release -r linux-x64 --self-contained -o bin/linux/FFmpegPlayer
```

Start it in Ubuntu:

```powershell
wsl -d Ubuntu-26.04 -- ./bin/linux/FFmpegPlayer/FFmpegPlayer
```

For the other players, replace `FFmpegPlayer` everywhere with `GStreamerPlayer` or `MpvPlayer`. In the file dialog, the Windows drive `C:` is the folder `/mnt/c`. [TestVideos](TestVideos/) contains short videos for testing.

WSL sends the picture and the sound to Windows through a remote connection. This can add a delay, so check the smoothness and the synchronization on a real Linux computer.

`wsl --terminate Ubuntu-26.04` stops Ubuntu.

#### Start from Visual Studio

Each player has the launch profile `WSL Ubuntu 26.04` in `Properties/launchSettings.json`. It needs:

- The component **.NET Debugging with WSL** (Visual Studio Installer, tab **Individual components**)
- The .NET runtime in Ubuntu: `sudo apt install dotnet-runtime-10.0`

Then set the player as the startup project and select the profile in the list next to the start button. The next section describes the file.

### 5. Configure the start (launchSettings.json)

Each player has its own `Properties/launchSettings.json`. The file is only for development: it tells Visual Studio and `dotnet run` how to start the player. It is not part of the published application. This is the file of FFmpegPlayer:

```json
{
  "profiles": {
    "FFmpegPlayer": {
      "commandName": "Project"
    },
    "WSL Ubuntu 26.04": {
      "commandName": "WSL",
      "distributionName": "Ubuntu-26.04"
    }
  }
}
```

Each entry in `profiles` is one start profile. Its name is only the text in the list next to the start button, so you can change it.

| Profile | `commandName` | Starts the player |
| --- | --- | --- |
| `FFmpegPlayer` | `Project` | On the system where you build it: Windows in Visual Studio on Windows, Linux with `dotnet run` on a Linux computer |
| `WSL Ubuntu 26.04` | `WSL` | In Linux on the same Windows computer, only from Visual Studio |

**Windows:** select the profile with the name of the player. It needs no more settings.

**Linux (WSL):** select `WSL Ubuntu 26.04`. `distributionName` is the name of the Linux system from `wsl --list --verbose`. Change it to use another system. With an empty name (`""`), Visual Studio uses the default system of WSL.

You can add these settings to a profile:

| Setting | Purpose |
| --- | --- |
| `environmentVariables` | Environment variables for the player, for example `{ "GST_DEBUG": "3" }` for more log messages from GStreamer |
| `workingDirectory` | The folder where the player starts. In a WSL profile, this is a Linux path, for example `/mnt/c/Videos` |

[Microsoft's documentation](https://learn.microsoft.com/visualstudio/debugger/debug-dotnet-core-in-wsl-2) lists all settings of a WSL profile.

Visual Studio saves the selected profile for each project separately, in the `.csproj.user` file, which is not in Git. After you change the startup project, check the profile again. The title of a Linux window ends with the name of the system, for example `(Ubuntu-26.04)`.

`dotnet run` does not support WSL profiles. To start the Linux version without Visual Studio, use the commands from [section 4](#4-run-the-linux-version-on-windows-wsl).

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
