# Test videos

These files are used to test the players on Windows and Linux. They are all generated: test pictures, tones and random bytes, without any recorded material.

| File | Content | Used to test |
| --- | --- | --- |
| `test720.mp4` | 720p, 30 FPS, 30 s, H.264, AAC tone of 440 Hz | Play, pause, seek, end of video, picture rate |
| `test1080.mkv` | 1080p, 60 FPS, 30 s, H.264, AAC tone of 880 Hz | Picture rate and memory at 1080p60 |
| `quiet720.mp4` | `test720.mp4` with very quiet sound | The same, on a computer that somebody is using |
| `quiet1080.mkv` | `test1080.mkv` with very quiet sound (Vorbis) | The same, on a computer that somebody is using |
| `sync.mp4` | 720p, 60 FPS, 60 s. At every full second, the picture is white and a 1 kHz tone sounds, both for 0.1 s | Time between picture and sound |
| `frames.mp4` | 720p, 60 FPS, 30 s, silent audio track. Ten vertical bars show the number of the picture in binary, lowest bit on the left, white is 1; after 1023 it starts again at 0 | Skipped pictures and pictures in the wrong order |
| `silent.mp4` | `test1080.mkv` without an audio track | Playback with the stopwatch as the clock |
| `UPPER.MP4` | Copy of `test720.mp4` | Uppercase extension in the file dialog on Linux |
| `broken.mp4` | 200,000 random bytes, not a video | Error message for a damaged file |

## Create the files again

The files were made on Ubuntu 26.04 with FFmpeg 8.0.1:

```bash
ffmpeg -f lavfi -i testsrc=size=1280x720:rate=30:duration=30 -f lavfi -i sine=frequency=440:duration=30:sample_rate=48000 -c:v libx264 -pix_fmt yuv420p -c:a aac -ac 2 test720.mp4
ffmpeg -f lavfi -i testsrc=size=1920x1080:rate=60:duration=30 -f lavfi -i sine=frequency=880:duration=30:sample_rate=44100 -c:v libx264 -pix_fmt yuv420p -c:a aac -ac 2 test1080.mkv
ffmpeg -i test720.mp4 -c:v copy -af volume=0.03 quiet720.mp4
ffmpeg -i test1080.mkv -c:v copy -af volume=0.03 quiet1080.mkv
ffmpeg -i test1080.mkv -an -c:v copy silent.mp4
cp test720.mp4 UPPER.MP4
head -c 200000 /dev/urandom > broken.mp4

ffmpeg -f lavfi -i "color=black:size=1280x720:rate=60:duration=60,format=yuv420p,drawbox=color=white:thickness=fill:enable='lt(mod(n,60),6)'" \
  -f lavfi -i "aevalsrc='0.05*sin(2*PI*1000*t)*lt(mod(n,48000),4800)':sample_rate=48000:duration=60" \
  -c:v libx264 -pix_fmt yuv420p -c:a aac -b:a 128k -ac 2 sync.mp4

bars="format=yuv420p"
for b in 0 1 2 3 4 5 6 7 8 9; do
  bars="$bars,drawbox=x=$((b*128)):y=0:w=128:h=720:color=white:thickness=fill:enable='mod(floor(n/$((1<<b))),2)'"
done
ffmpeg -f lavfi -i "color=black:size=1280x720:rate=60:duration=30,$bars" -f lavfi -i "anullsrc=sample_rate=48000:channel_layout=stereo:duration=30" \
  -c:v libx264 -pix_fmt yuv420p -c:a aac frames.mp4
```
