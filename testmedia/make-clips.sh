#!/bin/sh
# Makes small synthetic test files with the installed FFmpeg.
#   testmedia/make-clips.sh <tools-folder> <out-folder>
set -eu
TOOLS="$1"
OUT="$2"
FF="$TOOLS/FFmpeg/ffmpeg"
case "$(uname -s)" in MINGW*|MSYS*|CYGWIN*) FF="$FF.exe";; esac
mkdir -p "$OUT"
cd "$OUT"

cat > chapters.ffmeta <<'META'
;FFMETADATA1
title=UpscaleForge test clip
[CHAPTER]
TIMEBASE=1/1000
START=0
END=2500
title=Opening
[CHAPTER]
TIMEBASE=1/1000
START=2500
END=5005
title=Part B
META

cat > subs.srt <<'SRT'
1
00:00:00,500 --> 00:00:02,000
First subtitle

2
00:00:02,500 --> 00:00:04,500
Second subtitle
SRT

Q="-hide_banner -loglevel error -y"
# 5 s, 23.976 fps, 320x180 H.264 + AAC stereo + SRT + 2 chapters (MKV).
"$FF" $Q -f lavfi -i "testsrc2=size=320x180:rate=24000/1001:duration=5.005" \
  -f lavfi -i "sine=frequency=440:sample_rate=48000:duration=5.005" -i subs.srt -f ffmetadata -i chapters.ffmeta \
  -map 0:v -map 1:a -map 2:s -map_metadata 3 -map_chapters 3 \
  -c:v libx264 -pix_fmt yuv420p -preset veryfast -c:a aac -ac 2 -c:s srt \
  -metadata:s:a:0 language=jpn -metadata:s:s:0 language=eng sd_clip.mkv
# 2 s, 30 fps, 256x144 MP4 with AAC (MOV/ProRes path).
"$FF" $Q -f lavfi -i "smptehdbars=size=256x144:rate=30:duration=2" -f lavfi -i "sine=frequency=880:duration=2" \
  -c:v libx264 -pix_fmt yuv420p -c:a aac short.mp4
# 3 s DVD-style MPEG-2: 720x480, interlaced top field first (real combing from 59.94p motion), 4:3 with 8:9 pixels.
"$FF" $Q -f lavfi -i "testsrc2=size=720x480:rate=60000/1001:duration=3" -f lavfi -i "sine=frequency=330:duration=3" \
  -vf "interlace=scan=tff,setsar=8/9" -c:v mpeg2video -flags +ildct+ilme -b:v 6M -maxrate 8M -bufsize 1835k -g 15 \
  -c:a mp2 -b:a 192k dvd.mpg
# 4 s hard-telecined film: 23.976p with 3:2 pulldown to 29.97i (top field first), as on NTSC DVDs of film and anime.
"$FF" $Q -f lavfi -i "testsrc2=size=720x480:rate=24000/1001:duration=4" -f lavfi -i "sine=frequency=550:duration=4" \
  -vf "telecine=first_field=top:pattern=23,setsar=8/9" -c:v mpeg2video -flags +ildct+ilme -b:v 8M -maxrate 9M -bufsize 1835k -g 15 \
  -c:a mp2 -b:a 192k telecine.mpg
# 3 s PAL DVD: 720x576, interlaced top field first, with a patch of false colours that reverse every 4 fields ("rainbows").
"$FF" $Q -f lavfi -i "testsrc2=size=720x576:rate=50:duration=3" -f lavfi -i "sine=frequency=660:duration=3" -f lavfi -i "color=gray:size=96x96:rate=50:duration=3" \
  -filter_complex "[2:v]format=yuv444p,geq=lum=128:cb='128+24*(1-2*mod(floor(X/4)+floor(N/4),2))':cr='128-24*(1-2*mod(floor(X/4)+floor(N/4),2))'[r];[0:v][r]overlay=x=560:y=32,interlace=scan=tff,setsar=16/15[v]" \
  -map "[v]" -map 1:a -c:v mpeg2video -pix_fmt yuv420p -flags +ildct+ilme -b:v 8M -maxrate 9M -bufsize 1835k -g 12 -c:a mp2 -b:a 192k pal.mpg
# Images: PNG with alpha, JPEG, TIFF (converted to PNG before the engine).
"$FF" $Q -f lavfi -i "testsrc2=size=200x150" -frames:v 1 -vf format=rgba,colorchannelmixer=aa=0.6 alpha.png
"$FF" $Q -f lavfi -i "mandelbrot=size=240x160" -frames:v 1 -q:v 2 photo.jpg
"$FF" $Q -f lavfi -i "rgbtestsrc=size=160x120" -frames:v 1 scan.tif
ls -l
