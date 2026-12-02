#!/bin/sh
# End-to-end upscale matrix against the synthetic clips from make-clips.sh.
#   testmedia/run-tests.sh [gpu|cpu]
# gpu (default): every engine on the Mac's GPU. Run this on a real Mac.
# cpu: only Real-CUGAN on the CPU (GitHub's macOS runners have no usable GPU), still covering
#      the decode -> chunk -> encode -> mux pipeline, every output codec, resume and images.
cd "$(dirname "$0")/.."
MODE="${1:-gpu}"
X=./tests/UpscaleForge.Smoke/bin/Debug/net10.0/UpscaleForge.Smoke
C=testmedia/clips
O="$(pwd)/testmedia/out"
rm -rf "$O"; mkdir -p "$O"
ROOT="${UPSCALEFORGE_ROOT:-$HOME/Library/Application Support/UpscaleForge}"
FP="$ROOT/Tools/FFmpeg/ffprobe"
FF="$ROOT/Tools/FFmpeg/ffmpeg"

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
fi

# PyTorch (spandrel) engine: runs when Python + PyTorch is installed and the small Compact test model is in the
# Models folder (the harness downloads it from OpenModelDB with --getmodel). cpu mode runs it on the CPU.
TM=2x-DigitalFlim-SuperUltraCompact.pth
TORCH=0
[ -x "$ROOT/Tools/Python/bin/python3" ] && [ -f "$ROOT/Models/$TM" ] && TORCH=1
if [ "$TORCH" = 1 ]; then
  TG=""; [ "$MODE" = cpu ] && TG="gpu=cpu"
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

# Resume: stop part-way, start again, and check every frame lines up with the source.
# resume_test <label> <output file name> <fraction to stop at> <engine args...>  (segments of 30 frames)
resume_test() {
  rlabel=$1; rname=$2; rstop=$3; shift 3
  echo "resume test ($rlabel):"
  OUTDIR="$O/resume-$rlabel"; mkdir -p "$OUTDIR"
  run resume_stop  $C/sd_clip.mkv "$@" codec=ProRes422HQ chunk=30 stopat=$rstop
  run resume_rest  $C/sd_clip.mkv "$@" codec=ProRes422HQ chunk=30
  expect "$rname" 640 120 1 2
  f="$O/resume-$rlabel/$rname"
  unset OUTDIR
  # Frames 29/30/31 straddle a segment boundary; 60 and up were decoded after the resume seek.
  for k in 1 29 30 31 60 90 119; do
    prev=$(psnr "$f" $k $((k-1))); same=$(psnr "$f" $k $k); next=$(psnr "$f" $k $((k+1)))
    if awk -v p="$prev" -v s="$same" -v n="$next" 'BEGIN { exit !(s > p + 3 && (n == "" || s > n + 3)) }'; then
      echo "  aligned ok   frame $k: same $same dB, neighbours $prev / ${next:-none} dB"
    else
      echo "  ALIGNMENT FAILED frame $k: same $same dB, neighbours $prev / ${next:-none} dB"
    fi
  done
}

# Stop once 40% is done: two of four segments are finished, the third is in progress and must be redone.
G=""; [ "$MODE" = cpu ] && G="gpu=cpu"
resume_test ncnn sd_clip_realcugan-se-x2-n-1.mkv 0.4 engine=RealCugan scale=2 $G
[ "$TORCH" = 1 ] && resume_test torch sd_clip_2x-DigitalFlim-SuperUltraCompact.mkv 0.4 engine=PyTorch model=$TM $G

echo "outputs:"
ls -lR "$O" | grep -E "\.(mkv|mov|png|webp|jpg)$" | awk '{print "  " $5 "\t" $9, $10, $11}'
