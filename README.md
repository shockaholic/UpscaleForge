# UpscaleForge

AI image and video upscaler for Apple Silicon Macs (M-series), modeled on
[Waifu2x-Extension-GUI](https://github.com/AaronFeng753/Waifu2x-Extension-GUI). C# / .NET 10 + Avalonia,
same structure and CI as [Vidz](https://github.com/shockaholic/Vidz).

> Status: **step 1 of 4**. Image and video upscaling with Real-ESRGAN, Real-CUGAN and waifu2x, output to
> ProRes / FFV1 / lossless HEVC with audio, subtitles and chapters copied. See the roadmap below.

## Download

Releases carry `UpscaleForge-x.y.z-macos-arm64.zip`. The app is ad-hoc signed (no Apple Developer ID): on first
launch open **System Settings → Privacy & Security** and click **Open Anyway**.

On first start the **Tools** tab opens. Click **Install / update all**: it downloads FFmpeg (Apple Silicon build
from ffmpeg.martin-riedl.de) and the engines from their GitHub releases into
`~/Library/Application Support/UpscaleForge/Tools`. Versions are never hard-coded; each check reads the newest release.

## Using it

The **Upscale** tab follows Waifu2x-Extension-GUI's layout:

- **Files**: drop images, videos or whole folders (or use *Add files… / Add folder…*). Each file shows its type,
  resolution / frame rate / tracks, status and progress.
- **Engine**: engine, model, scale, denoise, device, tile size, TTA. Only combinations the engine ships model
  files for are offered.
- **Output**: output folder (default: next to the source), image format (PNG / WebP / JPEG), video codec and container.
- **Progress and log**: current file and stage with fps and ETA, file and queue progress, full log
  (also saved to `~/Library/Application Support/UpscaleForge/Logs`).

**Stop** keeps finished video chunks: pressing **Start** again resumes from the next chunk.
**Send to Vidz** opens a finished video in Vidz (if `/Applications/Vidz.app` exists) for the x265 / AV1 encode.

### Engines (step 1)

| Engine | Models | Scales | Denoise | Device |
|---|---|---|---|---|
| Real-ESRGAN (ncnn-vulkan) | realesr-animevideov3, realesrgan-x4plus, realesrgan-x4plus-anime | 2-4 / 4 / 4 | – | GPU |
| Real-CUGAN (ncnn-vulkan) | se, pro, nose | 2-4 / 2-3 / 2 | conservative, none, 1x-3x | GPU or CPU |
| waifu2x (ncnn-vulkan) | cunet, upconv_7 anime, upconv_7 photo | 1-8 / 2-8 / 2-8 | none, 0-3 | GPU |

The ncnn engines are universal macOS builds; Vulkan runs on Metal through MoltenVK, so they use the Apple GPU.
The current waifu2x macOS build exits without output in CPU mode, so CPU is only offered for Real-CUGAN.

### Video pipeline

```
FFmpeg decode ──raw RGB in memory──▶ uncompressed PNG frames (chunk N+1)
                                      │
                          engine upscales chunk N (whole folder, one run, GPU)
                                      │
                FFmpeg encodes chunk N-1 to a ProRes / FFV1 / HEVC segment
                                      │
   segments joined + audio, subtitles, chapters, attachments, metadata copied from the source
```

- The ncnn engines only read image files, so frames go through chunk folders. The three stages overlap, and at
  most two chunks of frames are on disk (about 2 GB each by default; *Chunk frames* overrides it).
- Each finished segment is recorded in `state.json` in the work folder, so a stopped, crashed or failed job
  resumes at the next chunk. The work folder is deleted after a successful mux.
- Frame-exact: constant frame rate output at the source's rate; colour matrix taken from the source
  (untagged SD = BT.601), output tagged BT.709 (BT.2020 sources stay BT.2020).

| Codec | Pixel format | Container |
|---|---|---|
| ProRes 422 HQ | 10-bit 4:2:2 | MKV or MOV |
| ProRes 4444 | 10-bit 4:4:4 | MKV or MOV |
| FFV1 (level 3) | RGB, lossless | MKV |
| HEVC lossless (x265) | RGB, lossless | MKV |

MKV keeps every audio, subtitle (including PGS/VobSub) and font attachment. MOV converts text subtitles to
mov_text and leaves out bitmap subtitles; audio that MOV cannot hold is stored as 24-bit PCM.
HDR sources are processed as 8-bit SDR RGB by these engines; the log warns about it.

## Building

```bash
dotnet build UpscaleForge.sln
sh build/macos/make-app.sh 0.1.0 out      # UpscaleForge.app + zip
```

### Tests

```bash
dotnet build tests/UpscaleForge.Smoke
tests/UpscaleForge.Smoke/bin/Debug/net10.0/UpscaleForge.Smoke --selftest
tests/UpscaleForge.Smoke/bin/Debug/net10.0/UpscaleForge.Smoke --install
sh testmedia/make-clips.sh "$HOME/Library/Application Support/UpscaleForge/Tools" testmedia/clips
sh testmedia/run-tests.sh gpu     # every engine on the Mac's GPU
sh testmedia/run-tests.sh cpu     # what CI runs: Real-CUGAN on the CPU
```

`run-tests.sh` checks each output's resolution, frame count, audio, subtitles and chapters, and runs a
stop-and-resume job, then checks that frames on both sides of a chunk boundary and after the resume point
line up with the source frame for frame.

GitHub's macOS runners have no usable GPU, so CI (`.github/workflows/macos.yml`) runs the CPU matrix, builds the
app bundle, smoke-launches it and attaches the zip to tagged releases. Run the GPU matrix on a real Mac.

## Roadmap

1. ✅ App, Tools tab, CI. Real-ESRGAN, Real-CUGAN, waifu2x for images and video; ProRes / FFV1 / lossless HEVC with audio copied.
2. PyTorch backend on the Mac GPU (MPS) with [spandrel](https://github.com/chaiNNer-org/spandrel), private Python from
   python-build-standalone, and an OpenModelDB model browser.
3. RIFE / CAIN / DAIN interpolation, RealSR, SRMD, Anime4KCPP, persistent batch queue, presets by unified memory size.
4. SeedVR2, FlashVSR and SUPIR in the app's own Python (no ComfyUI); large variants offered only with enough memory.
