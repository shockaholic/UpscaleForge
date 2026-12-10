#!/bin/sh
# End-to-end upscale matrix against the synthetic clips from make-clips.sh.
#   testmedia/run-tests.sh [gpu|cpu|torchcpu|diffusion]
# gpu (default): every engine on the GPU. Run this on a real Mac or a PC with a GPU (Windows: Git Bash).
# cpu: Real-CUGAN, RealSR, RIFE and PyTorch on the CPU (GitHub's macOS runners have no usable GPU), still covering
#      the decode -> chunk -> encode -> mux pipeline, every output codec, resume and images.
# torchcpu: only the PyTorch engine on the CPU (GitHub Windows runners have no Vulkan driver for the ncnn engines).
cd "$(dirname "$0")/.."
MODE="${1:-gpu}"
# Windows: run with Git Bash. Native programs get Windows paths (pwd -W) and .exe names.
case "$(uname -s)" in MINGW*|MSYS*|CYGWIN*) WIN=1; E=.exe;; *) WIN=0; E=;; esac
X=./tests/UpscaleForge.Smoke/bin/Debug/net10.0/UpscaleForge.Smoke$E
C=testmedia/clips
if [ "$WIN" = 1 ]; then O="$(pwd -W)/testmedia/out"; else O="$(pwd)/testmedia/out"; fi
rm -rf "$O"; mkdir -p "$O"
if [ "$WIN" = 1 ]; then ROOT="${UPSCALEFORGE_ROOT:-$LOCALAPPDATA/UpscaleForge}"; else ROOT="${UPSCALEFORGE_ROOT:-$HOME/Library/Application Support/UpscaleForge}"; fi
FP="$ROOT/Tools/FFmpeg/ffprobe$E"
FF="$ROOT/Tools/FFmpeg/ffmpeg$E"

run() {
  name=$1; shift
  printf "%-24s " "$name"
  $X --upscale "$@" out="${OUTDIR:-$O}" 2>&1 | grep -E "^(DONE|FAILED|STOPPED)|Resuming after|(chunk|segment)\(s\) are kept|Unhandled|Exception" | sed 's/^ *//' | tr '\n' ' '
  echo
}

# expect <file> <width> <frames> <has-subs 0|1> <chapters>
expect() {
  f="${OUTDIR:-$O}/$1"; [ -f "$f" ] || f=""
  if [ -z "$f" ]; then echo "  CHECK FAILED $1: missing"; return; fi
  w=$("$FP" -v error -select_streams v:0 -show_entries stream=width -of csv=p=0 "$f")
  n=$("$FP" -v error -select_streams v:0 -count_frames -show_entries stream=nb_read_frames -of csv=p=0 "$f")
  a=$("$FP" -v error -select_streams a -show_entries stream=index -of csv=p=0 "$f" | wc -l | tr -d ' ')
  s=$("$FP" -v error -select_streams s -show_entries stream=index -of csv=p=0 "$f" | wc -l | tr -d ' ')
  c=$("$FP" -v error -show_entries chapter=id -of csv=p=0 "$f" | wc -l | tr -d ' ')
  if [ "$w" = "$2" ] && [ "$n" = "$3" ] && [ "$a" -ge 1 ] && [ "$s" = "$4" ] && [ "$c" = "$5" ]; then
    echo "  check ok   $(basename "$f"): width $w, $n frames, $a audio, $s subs, $c chapters"
  else
    echo "  CHECK FAILED $(basename "$f"): width $w (want $2), frames $n (want $3), audio $a, subs $s (want $4), chapters $c (want $5)"
  fi
}

$X --pngcheck | grep -E "^(PASS|FAIL)"

# diffusion: SeedVR2, FlashVSR+ and SUPIR on the GPU (slow, several GB of weights). Install them in the Tools tab
# (or: UpscaleForge.Smoke --install seedvr2 flashvsr supir) and fetch weights with --getdiffusion seedvr2/3b flashvsr/turbo supir/v0Q.
if [ "$MODE" = diffusion ]; then
  run seedvr2_3b_prores    $C/short.mp4 engine=SeedVR2 model=3b scale=2 codec=ProRes422HQ
  expect 'short_seedvr2-3b-x2.mkv' 512 60 0 0
  run seedvr2_img          $C/photo.jpg engine=SeedVR2 model=3b scale=2
  run flashvsr_turbo_ffv1  $C/short.mp4 engine=FlashVsr model=turbo scale=2 codec=FFV1
  expect 'short_flashvsr-turbo-x2.mkv' 512 60 0 0
  run supir_img            $C/photo.jpg engine=Supir model=v0Q scale=2 steps=10
  run supir_alpha          $C/alpha.png engine=Supir model=v0F scale=1 steps=10
  run flashvsr_image_skip  $C/photo.jpg engine=FlashVsr model=turbo scale=2
  for f in photo_seedvr2-3b-x2.png photo_supir-v0Q-x2.png alpha_supir-v0F-x1.png; do
    if [ -f "$O/$f" ]; then echo "  check ok   $f: $("$FP" -v error -show_entries stream=width,height,pix_fmt -of csv=p=0 "$O/$f")"
    else echo "  CHECK FAILED $f: missing"; fi
  done
  exit 0
fi

if [ "$MODE" = gpu ]; then
  run esrgan_av3_prores    $C/sd_clip.mkv engine=RealEsrgan scale=2 codec=ProRes422HQ chunk=40
  expect 'sd_clip_realesrgan-av3-x2.mkv' 640 120 1 2
  run cugan_se_ffv1        $C/sd_clip.mkv engine=RealCugan model=models-se scale=2 noise=1 codec=FFV1 chunk=50
  expect 'sd_clip_realcugan-se-x2-n1.mkv' 640 120 1 2
  run w2x_cunet_hevc       $C/sd_clip.mkv engine=Waifu2x model=models-cunet scale=2 noise=0 codec=HevcLossless
  expect 'sd_clip_waifu2x-cunet-x2-n0.mkv' 640 120 1 2
  run esrgan_x4plus_4444   $C/short.mp4 engine=RealEsrgan model=realesrgan-x4plus scale=4 codec=ProRes4444 container=Mov
  expect 'short_realesrgan-x4plus-x4.mov' 1024 60 0 0
  run cugan_pro_x3_mov     $C/sd_clip.mkv engine=RealCugan model=models-pro scale=3 noise=3 codec=ProRes422HQ container=Mov
  expect 'sd_clip_realcugan-pro-x3-n3.mov' 960 120 1 2
  run w2x_upconv_img       $C/photo.jpg engine=Waifu2x model=models-upconv_7_photo scale=2 noise=1 format=Webp
  run esrgan_anime_img     $C/alpha.png engine=RealEsrgan model=realesrgan-x4plus-anime scale=4
  run w2x_tif_img          $C/scan.tif engine=Waifu2x scale=4 noise=2 format=Jpg
  run realsr_prores        $C/short.mp4 engine=RealSr codec=ProRes422HQ
  expect 'short_realsr-DF2K_JPEG-x4.mkv' 1024 60 0 0
  run srmd_x3_ffv1         $C/short.mp4 engine=Srmd scale=3 noise=3 codec=FFV1
  expect 'short_srmd-x3-n3.mkv' 768 60 0 0
  run srmd_img             $C/photo.jpg engine=Srmd scale=2 noise=-1
  # Frame interpolation (after upscaling, per chunk)
  run cugan_rife2x         $C/sd_clip.mkv engine=RealCugan scale=2 interp=Rife chunk=50
  expect 'sd_clip_realcugan-se-x2-n-1_rife-v4.6-2x.mkv' 640 240 1 2
  run esrgan_rife3x_ffv1   $C/short.mp4 engine=RealEsrgan scale=2 interp=Rife mult=3 codec=FFV1
  expect 'short_realesrgan-av3-x2_rife-v4.6-3x.mkv' 512 180 0 0
  run cain_only_mov        $C/short.mp4 interp=Cain iskip=1 codec=ProRes4444 container=Mov
  expect 'short_cain-2x.mov' 256 120 0 0
  run dain_only            $C/short.mp4 interp=Dain iskip=1 chunk=25
  expect 'short_best-2x.mkv' 256 120 0 0
elif [ "$MODE" = torchcpu ]; then
  : # no Vulkan driver (GitHub Windows runners): only the PyTorch engine below, on the CPU
else
  run cugan_cpu_prores     $C/sd_clip.mkv engine=RealCugan gpu=cpu scale=2 codec=ProRes422HQ chunk=40
  expect 'sd_clip_realcugan-se-x2-n-1.mkv' 640 120 1 2
  run cugan_cpu_ffv1_mov   $C/short.mp4 engine=RealCugan gpu=cpu scale=2 codec=FFV1 container=Mov
  expect 'short_realcugan-se-x2-n-1.mkv' 512 60 0 0
  run cugan_cpu_hevc       $C/short.mp4 engine=RealCugan model=models-nose gpu=cpu scale=2 codec=HevcLossless chunk=25
  expect 'short_realcugan-nose-x2-n0.mkv' 512 60 0 0
  run cugan_cpu_4444_mov   $C/short.mp4 engine=RealCugan model=models-pro gpu=cpu scale=2 noise=3 codec=ProRes4444 container=Mov
  expect 'short_realcugan-pro-x2-n3.mov' 512 60 0 0
  run cugan_cpu_img        $C/photo.jpg engine=RealCugan gpu=cpu scale=2 format=Webp
  run cugan_cpu_alpha      $C/alpha.png engine=RealCugan gpu=cpu scale=2
  run cugan_cpu_tif        $C/scan.tif engine=RealCugan gpu=cpu scale=2 format=Jpg
  run realsr_cpu_img       $C/photo.jpg engine=RealSr model=models-DF2K gpu=cpu
  run cugan_rife_cpu       $C/short.mp4 engine=RealCugan gpu=cpu scale=2 interp=Rife igpu=cpu chunk=25
  expect 'short_realcugan-se-x2-n-1_rife-v4.6-2x.mkv' 512 120 0 0
  run rife_cpu_3x_mov      $C/short.mp4 interp=Rife igpu=cpu iskip=1 mult=3 codec=ProRes4444 container=Mov
  expect 'short_rife-v4.6-3x.mov' 256 180 0 0
fi

# PyTorch (spandrel) engine: runs when Python + PyTorch is installed and the small Compact test model is in the
# Models folder (the harness downloads it from OpenModelDB with --getmodel). cpu mode runs it on the CPU.
TM=2x-DigitalFlim-SuperUltraCompact.pth
TORCH=0
PY="$ROOT/Tools/Python/bin/python3"; [ "$WIN" = 1 ] && PY="$ROOT/Tools/Python/python.exe"
[ -x "$PY" ] && [ -f "$ROOT/Models/$TM" ] && TORCH=1
if [ "$TORCH" = 1 ]; then
  TG=""; { [ "$MODE" = cpu ] || [ "$MODE" = torchcpu ]; } && TG="gpu=cpu"
  run torch_compact_prores $C/sd_clip.mkv engine=PyTorch model=$TM codec=ProRes422HQ $TG
  expect 'sd_clip_2x-DigitalFlim-SuperUltraCompact.mkv' 640 120 1 2
  run torch_compact_hevc   $C/short.mp4 engine=PyTorch model=$TM codec=HevcLossless chunk=25 $TG
  expect 'short_2x-DigitalFlim-SuperUltraCompact.mkv' 512 60 0 0
  run torch_compact_4444   $C/short.mp4 engine=PyTorch model=$TM codec=ProRes4444 container=Mov fp16=0 $TG
  expect 'short_2x-DigitalFlim-SuperUltraCompact.mov' 512 60 0 0
  run torch_alpha_img      $C/alpha.png engine=PyTorch model=$TM format=Webp $TG
  run torch_tif_img        $C/scan.tif engine=PyTorch model=$TM format=Jpg $TG
  run torch_photo_tiled    $C/photo.jpg engine=PyTorch model=$TM tile=64 $TG
else
  echo "PyTorch tests skipped (install Python + PyTorch and run: UpscaleForge.Smoke --getmodel 2x-DigitalFlim-SuperUltraCompact)"
fi

# PSNR of output frame $2 (scaled back down) of file $1 against source frame $3.
psnr() {
  "$FF" -hide_banner -i "$1" -i $C/sd_clip.mkv -filter_complex \
    "[0:v]select=eq(n\,$2),scale=320:180:flags=area,setpts=0[a];[1:v]select=eq(n\,$3),setpts=0[b];[a][b]psnr" \
    -f null - 2>&1 | sed -n 's/.*average:\([0-9.]*\).*/\1/p'
}

# psnr_of <source> <w:h> <processed> <processed frame> <source frame>: PSNR of the processed frame scaled to the source size.
psnr_of() {
  "$FF" -hide_banner -i "$1" -i "$3" -filter_complex \
    "[0:v]select=eq(n\,$5),setpts=0,format=rgb24[a];[1:v]select=eq(n\,$4),scale=$2:flags=area,setpts=0,format=rgb24[b];[a][b]psnr" \
    -f null - 2>&1 | sed -n 's/.*average:\([0-9.]*\).*/\1/p'
}

# Resume: stop part-way, start again, and check every frame lines up with the source.
# resume_test <label> <output file> <fraction to stop at> <width> <frame multiplier> <engine args...>  (segments of 30 frames)
resume_test() {
  rlabel=$1; rname=$2; rstop=$3; rwidth=$4; rmult=$5; shift 5
  echo "resume test ($rlabel):"
  OUTDIR="$O/resume-$rlabel"; mkdir -p "$OUTDIR"
  run resume_stop  $C/sd_clip.mkv "$@" codec=ProRes422HQ chunk=30 stopat=$rstop
  run resume_rest  $C/sd_clip.mkv "$@" codec=ProRes422HQ chunk=30
  expect "$rname" $rwidth $((120 * rmult)) 1 2
  f="$O/resume-$rlabel/$rname"
  unset OUTDIR
  # Source frames 29/30/31 straddle a segment boundary; 60 and up were decoded after the resume seek.
  # Output frame k x multiplier must be source frame k (interpolated frames sit in between).
  for k in 1 29 30 31 60 90 119; do
    o=$((k * rmult))
    prev=$(psnr "$f" $o $((k-1))); same=$(psnr "$f" $o $k); next=$(psnr "$f" $o $((k+1)))
    if awk -v p="$prev" -v s="$same" -v n="$next" 'BEGIN { exit !(s > p + 3 && (n == "" || s > n + 3)) }'; then
      echo "  aligned ok   frame $k (out $o): same $same dB, neighbours $prev / ${next:-none} dB"
    else
      echo "  ALIGNMENT FAILED frame $k (out $o): same $same dB, neighbours $prev / ${next:-none} dB"
    fi
  done
}

# Stop once 40% is done: two of four segments are finished, the third is in progress and must be redone.
G=""; IG=""; { [ "$MODE" = cpu ] || [ "$MODE" = torchcpu ]; } && { G="gpu=cpu"; IG="igpu=cpu"; }
[ "$MODE" != torchcpu ] && resume_test ncnn sd_clip_realcugan-se-x2-n-1.mkv 0.4 640 1 engine=RealCugan scale=2 $G
[ "$TORCH" = 1 ] && resume_test torch sd_clip_2x-DigitalFlim-SuperUltraCompact.mkv 0.4 640 1 engine=PyTorch model=$TM $G
[ "$MODE" != torchcpu ] && resume_test rife sd_clip_rife-v4.6-2x.mkv 0.4 320 2 interp=Rife iskip=1 $IG

# Fields: the scan type is detected from the frames; Auto deinterlaces interlaced video to double rate and inverse
# telecines telecined film. A job stopped part-way must resume on exactly the same frames as one that ran through.
psnr2() {
  "$FF" -hide_banner -i "$1" -i "$2" -filter_complex "[0:v]select=eq(n\,$3),setpts=0[a];[1:v]select=eq(n\,$4),setpts=0[b];[a][b]psnr" \
    -f null - 2>&1 | sed -n 's/.*average:\([0-9.a-z]*\).*/\1/p' | sed 's/inf/200/'
}
scan_check() {
  line=$($X --scan "$1" | grep "^SCAN")
  case "$line" in "SCAN $2 $3 $4 "*) echo "  check ok   scan $(basename "$1"): $2 $3 -> $4";;
                  *) echo "  CHECK FAILED scan $(basename "$1"): '$line' (want $2 $3 $4)";; esac
}
# fields_test <label> <clip> <output file> <width> <frames> <engine args...>
fields_test() {
  flabel=$1; fclip=$2; fname=$3; fwidth=$4; fframes=$5; shift 5
  OUTDIR="$O/fields-$flabel"; mkdir -p "$OUTDIR"
  run "fields_$flabel" $C/$fclip "$@" codec=FFV1 chunk=30
  expect "$fname" $fwidth $fframes 0 0
  OUTDIR="$O/fields-$flabel-resume"; mkdir -p "$OUTDIR"
  run "fields_${flabel}_stop" $C/$fclip "$@" codec=FFV1 chunk=30 stopat=0.4
  run "fields_${flabel}_rest" $C/$fclip "$@" codec=FFV1 chunk=30
  unset OUTDIR
  a="$O/fields-$flabel/$fname"; b="$O/fields-$flabel-resume/$fname"
  for k in 29 30 31 59 60 61; do
    same=$(psnr2 "$a" "$b" $k $k); next=$(psnr2 "$a" "$b" $k $((k + 1)))
    if awk -v s="$same" -v n="$next" 'BEGIN { exit !(s >= 60 && s > n + 20) }'; then
      echo "  aligned ok   resumed frame $k: $same dB, next frame $next dB"
    else
      echo "  ALIGNMENT FAILED resumed frame $k: $same dB, next frame $next dB"
    fi
  done
}
echo "fields:"
scan_check $C/dvd.mpg Interlaced tff DeinterlaceDouble
scan_check $C/telecine.mpg Telecined tff InverseTelecine
scan_check $C/sd_clip.mkv Progressive tff Off
# On the GPU through an ncnn engine (chunk folders); on the CPU through the small PyTorch model (streamed), which is quicker there.
FE=""
if [ "$MODE" = gpu ]; then FE="engine=RealCugan scale=2"; FN="realcugan-se-x2-n-1"
elif [ "$TORCH" = 1 ]; then FE="engine=PyTorch model=$TM $G"; FN="2x-DigitalFlim-SuperUltraCompact"; fi
if [ -n "$FE" ]; then
  fields_test deint dvd.mpg "dvd_$FN.mkv" 1440 180 $FE            # 3 s at 29.97i -> 59.94p
  fields_test ivtc telecine.mpg "telecine_$FN.mkv" 1440 96 $FE    # 4 s at 29.97 telecined -> 23.976p
  # Rainbow removal: the patch of false colours that reverse every 4 fields gets calm, and a resumed job gives the same frames.
  fields_test rainbows pal.mpg "pal_$FN.mkv" 1440 150 $FE rainbows=1
  OUTDIR="$O/fields-rainbows-off"; mkdir -p "$OUTDIR"
  run fields_rainbows_off $C/pal.mpg $FE codec=FFV1 chunk=30
  unset OUTDIR
  # How alike the patch is in frames 40 and 44 (opposite colours in the source).
  calm() {
    "$FF" -hide_banner -i "$1" -filter_complex "[0:v]crop=128:128:1152:96,split[p][q];[p]select=eq(n\,40),setpts=0[a];[q]select=eq(n\,44),setpts=0[b];[a][b]psnr" \
      -f null - 2>&1 | sed -n 's/.*average:\([0-9.a-z]*\).*/\1/p' | sed 's/inf/200/'
  }
  on=$(calm "$O/fields-rainbows/pal_$FN.mkv"); off=$(calm "$O/fields-rainbows-off/pal_$FN.mkv")
  if awk -v a="$on" -v b="$off" 'BEGIN { exit !(a > b + 10) }'; then echo "  check ok   rainbows cancelled: $on dB, without the filter $off dB"
  else echo "  CHECK FAILED rainbows: $on dB, without the filter $off dB"; fi
fi

# Output size: the engine scale is picked per file, FFmpeg resizes; fixed sizes get square pixels.
# size <file> <width>x<height> <sar>
size() {
  f="${OUTDIR:-$O}/$1"
  got=$("$FP" -v error -select_streams v:0 -show_entries stream=width,height,sample_aspect_ratio -of csv=p=0:s=x "$f" 2>/dev/null)
  [ "$got" = "$2x$3" ] && echo "  check ok   $1: $got" || echo "  CHECK FAILED $1: '$got' (want $2x$3)"
}
if [ "$MODE" != torchcpu ]; then
echo "output size:"
run size_dvd_480p_fit    $C/dvd.mpg engine=RealCugan $G res=640x480 codec=FFV1
size 'dvd_realcugan-se-x2-n-1_640x480.mkv' 640x480 1:1
run size_clip_720p_crop  $C/sd_clip.mkv engine=RealCugan $G res=1280x720 fit=Crop chunk=40
size 'sd_clip_realcugan-se-x4-n-1_1280x720.mkv' 1280x720 1:1
run size_clip_original   $C/sd_clip.mkv engine=RealCugan $G noise=1 res=original
size 'sd_clip_realcugan-se-x2-n1_320x180.mkv' 320x180 1:1
run size_alpha_pad       $C/alpha.png engine=RealCugan $G res=custom cw=500 ch=500 fit=Pad
size 'alpha_realcugan-se-x3-n-1_500x500.png' 500x500 1:1
fi

# Film grain: "grain only" on a clip needs no engine, so this runs everywhere.
# grain_rms <plain> <grained> <x of a 64 px wide strip>: the standard deviation of the difference in 8-bit levels (RMS from PSNR).
grain_rms() {
  "$FF" -hide_banner -i "$1" -i "$2" -filter_complex "[0:v]crop=64:ih:$3:0[a];[1:v]crop=64:ih:$3:0[b];[a][b]psnr" -f null - 2>&1 |
    sed -n 's/.*average:\([0-9.a-z]*\).*/\1/p' | awk '{ if ($1 == "inf") print 0; else printf "%.2f", 255 / exp($1 / 20 * log(10)) }'
}
rms_check() {
  got=$(grain_rms "$1" "$2" "$3")
  if awk -v g="$got" -v w="$4" 'BEGIN { d = g - w; if (d < 0) d = -d; exit !(d <= 0.12 + w * 0.06) }'; then echo "  check ok   grain $5: $got levels"
  else echo "  CHECK FAILED grain $5: $got levels (want $4)"; fi
}
echo "film grain:"
# Four flat strips: black, shadow (16), midtone (90), highlight (200); 70 frames, so three segments of 30.
"$FF" -hide_banner -loglevel error -y -f lavfi -i "color=black:s=256x192:r=24000/1001,format=gbrp,drawbox=64:0:64:192:0x101010:fill,drawbox=128:0:64:192:0x5a5a5a:fill,drawbox=192:0:64:192:0xc8c8c8:fill" \
  -f lavfi -i sine -t 2.92 -frames:v 70 -c:v ffv1 -c:a flac "$O/strips.mkv"
run grain_only           "$O/strips.mkv" grain=4/3/2 gsize=1 gonly=1 codec=FFV1 chunk=30
expect 'strips_grain-4-3-2.mkv' 256 70 0 0
G1="$O/strips_grain-4-3-2.mkv"
# bgr0 (FFV1 without a fourth channel) has a green tint in VLC 3.
pf=$("$FP" -v error -select_streams v:0 -show_entries stream=pix_fmt -of default=nw=1:nk=1 "$G1" | tr -d '\r')
[ "$pf" = bgra ] && echo "  check ok   8-bit FFV1 is bgra" || echo "  CHECK FAILED 8-bit FFV1 is '$pf' (want bgra)"
rms_check "$O/strips.mkv" "$G1" 0 0 "in black (stays clean)"
rms_check "$O/strips.mkv" "$G1" 64 4 "in shadows"
rms_check "$O/strips.mkv" "$G1" 128 3 "in midtones"
rms_check "$O/strips.mkv" "$G1" 192 2 "in highlights"
OUTDIR="$O/grain-resume"; mkdir -p "$OUTDIR"
run grain_only_stop      "$O/strips.mkv" grain=4/3/2 gsize=1 gonly=1 codec=FFV1 chunk=30 stopat=0.6
run grain_only_rest      "$O/strips.mkv" grain=4/3/2 gsize=1 gonly=1 codec=FFV1 chunk=30
unset OUTDIR
rms_check "$G1" "$O/grain-resume/strips_grain-4-3-2.mkv" 128 0 "after a resume = without one"
run grain_only_whole     "$O/strips.mkv" grain=4/3/2 gsize=1 gonly=1 codec=FFV1 chunk=60
rms_check "$G1" "$O/strips_grain-4-3-2 (2).mkv" 128 0 "does not depend on segments"
# Subtitles 35 s apart: the audio must still be stored next to its picture (FFmpeg can write it far ahead).
printf '1\n00:00:01,000 --> 00:00:02,000\nA\n\n2\n00:00:36,000 --> 00:00:37,000\nB\n' > "$O/gap.srt"
"$FF" -hide_banner -loglevel error -y -f lavfi -i testsrc2=s=320x180:r=24:d=40 -f lavfi -i sine=d=40 -i "$O/gap.srt" -map 0 -map 1 -map 2 -c:v libx264 -preset ultrafast -c:a ac3 -c:s srt "$O/gap.mkv"
for c in Mkv Mov; do
  run "grain_sub_gap_$c"   "$O/gap.mkv" grain=35mm gonly=1 container=$c
  f="$O/gap_grain-35mm.$(echo $c | tr MOKV mokv)"
  ahead=$("$FP" -v error -show_entries packet=codec_type,pts_time -of csv=p=0 "$f" | tr -d '\r' |
    awk -F, '$1 == "video" { v = $2 } $1 == "audio" { n++; if ($2 - v > m) m = $2 - v } END { if (n) printf "%.2f", m; else print 999 }')
  subs=$("$FP" -v error -select_streams s -show_entries packet=size -of csv=p=0 "$f" | grep -c .)
  if [ "$subs" -ge 2 ] && awk -v a="$ahead" 'BEGIN { exit !(a < 1.5) }'; then echo "  check ok   audio is stored at most $ahead s ahead of the picture"
  else echo "  CHECK FAILED $f: audio stored $ahead s ahead of the picture, $subs subtitles"; fi
done
run grain_color_mov      $C/sd_clip.mkv grain=vintage gonly=1 container=Mov
expect 'sd_clip_grain-vintage.mov' 320 120 1 2
run grain_img_alpha      $C/alpha.png grain=16mm gonly=1
a=$("$FF" -hide_banner -i $C/alpha.png -i "$O/alpha_grain-16mm.png" -filter_complex "[0:v]format=rgba,alphaextract[a];[1:v]format=rgba,alphaextract[b];[a][b]psnr" -f null - 2>&1 | sed -n 's/.*average:\([0-9.a-z]*\).*/\1/p')
[ "$a" = inf ] && echo "  check ok   grain leaves transparency alone" || echo "  CHECK FAILED grain changed the alpha plane ($a dB)"
# Colour tags: SDR output says BT.709; an HDR file that only gets grain stays HDR.
tags() {
  got=$("$FP" -v error -select_streams v:0 -show_entries stream=color_transfer,color_primaries -of csv=p=0 "$O/$1" | tr -d '')
  [ "$got" = "$2" ] && echo "  check ok   tags $1: $got" || echo "  CHECK FAILED tags $1: '$got' (want $2)"
}
tags sd_clip_grain-vintage.mov bt709,bt709
"$FF" -hide_banner -loglevel error -y -f lavfi -i testsrc2=s=320x180:r=24:d=1 -vf scale=out_color_matrix=bt2020,format=yuv420p10le,setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc -c:v ffv1 "$O/hdr.mkv"
run grain_hdr            "$O/hdr.mkv" grain=35mm gonly=1
tags hdr_grain-35mm.mkv smpte2084,bt2020
run grain_img_jpg        $C/photo.jpg grain=35mm gonly=1 format=Jpg
if [ -n "$FE" ]; then
  run grain_upscaled     $C/short.mp4 $FE grain=35mm codec=FFV1 chunk=25
  tags "short_${FN}_grain-35mm.mkv" bt709,bt709
  expect "short_${FN}_grain-35mm.mkv" 512 60 0 0
  # A second preview that differs only in the grain reuses the upscaled frames of the first.
  for look in subtle 16mm; do
    $X --upscale $C/short.mp4 $FE codec=FFV1 preview=0 plen=1 grain=$look > "$O/preview-$look.log" 2>&1
    grep -E "^(DONE|FAILED)" "$O/preview-$look.log"
  done
  if grep -q "reusing the upscaled frames" "$O/preview-16mm.log" && grep -q "^DONE .*_grain-16mm.mkv" "$O/preview-16mm.log"
  then echo "  check ok   second grain preview reuses the first one's frames"; else echo "  CHECK FAILED grain preview reuse"; fi
fi
if [ "$MODE" != torchcpu ]; then
  run grain_rife         $C/short.mp4 interp=Rife iskip=1 $IG grain=35mm chunk=25
  expect 'short_rife-v4.6-2x_grain-35mm.mkv' 256 120 0 0
fi

# Player: frame-exact seeks (MPEG-PS with open GOPs, MKV) and a preview encode that starts on the chosen frame.
echo "player:"
$X --grab $C/dvd.mpg 0 1 14 15 44 45 88 | grep -E "^(PASS|FAIL)" | sed 's/^/  /'
$X --grab $C/sd_clip.mkv 0 29 30 119 | grep -E "^(PASS|FAIL)" | sed 's/^/  /'
if [ "$MODE" != torchcpu ]; then
printf "%-24s " preview_dvd
pv=$($X --upscale $C/dvd.mpg engine=RealCugan scale=2 $G codec=FFV1 fields=Off preview=1.4348 plen=1 2>&1 | sed -n 's/^DONE \(.*\) in [0-9.]*s$/\1/p')
if [ -f "$pv" ]; then
  echo "DONE $pv"
  n=$("$FP" -v error -select_streams v:0 -count_frames -show_entries stream=nb_read_frames -of csv=p=0 "$pv")
  a=$("$FP" -v error -select_streams a -show_entries stream=index -of csv=p=0 "$pv" | wc -l | tr -d ' ')
  [ "$n" = 30 ] && [ "$a" = 1 ] && echo "  check ok   preview: 30 frames, audio" || echo "  CHECK FAILED preview: $n frames (want 30), $a audio"
  # Preview frame k must be source frame 43 + k.
  for k in 0 15 29; do
    p0=$(psnr_of $C/dvd.mpg 720:480 "$pv" $k $((42 + k))); p1=$(psnr_of $C/dvd.mpg 720:480 "$pv" $k $((43 + k))); p2=$(psnr_of $C/dvd.mpg 720:480 "$pv" $k $((44 + k)))
    if awk -v p="$p0" -v s="$p1" -v n="$p2" 'BEGIN { exit !(s > p + 3 && s > n + 3) }'; then
      echo "  aligned ok   preview frame $k = source $((43 + k)): $p1 dB, neighbours $p0 / $p2 dB"
    else
      echo "  ALIGNMENT FAILED preview frame $k: source $((43 + k)) $p1 dB, neighbours $p0 / $p2 dB"
    fi
  done
else
  echo "FAILED (no preview file)"
fi
fi

echo "outputs:"
ls -lR "$O" | grep -E "\.(mkv|mov|png|webp|jpg)$" | awk '{print "  " $5 "\t" $9, $10, $11}'
