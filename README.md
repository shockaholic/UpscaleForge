# UpscaleForge

AI image and video upscaler for Apple Silicon Macs (M-series), modeled on
[Waifu2x-Extension-GUI](https://github.com/AaronFeng753/Waifu2x-Extension-GUI). C# / .NET 10 + Avalonia,
same structure and CI as [Vidz](https://github.com/shockaholic/Vidz).

> Status: **step 2 of 4**. Image and video upscaling with Real-ESRGAN, Real-CUGAN, waifu2x and any OpenModelDB
> model through PyTorch on the Apple GPU; output to ProRes / FFV1 / lossless HEVC with audio, subtitles and
> chapters copied. See the roadmap below.

## Download

Releases carry `UpscaleForge-x.y.z-macos-arm64.zip`. The app is ad-hoc signed (no Apple Developer ID): on first
launch open **System Settings → Privacy & Security** and click **Open Anyway**.

On first start the **Tools** tab opens. Click **Install / update all**: it downloads FFmpeg (Apple Silicon build
from ffmpeg.martin-riedl.de), the engines from their GitHub releases, and a private Python
([python-build-standalone](https://github.com/astral-sh/python-build-standalone)) with PyTorch and spandrel
(about 1 GB) into `~/Library/Application Support/UpscaleForge/Tools`. Versions are never hard-coded; each check
reads the newest release. Nothing is installed into the system Python or Homebrew.

## Using it

The **Upscale** tab follows Waifu2x-Extension-GUI's layout:

- **Files**: drop images, videos or whole folders (or use *Add files… / Add folder…*). Each file shows its type,
  resolution / frame rate / tracks, status and progress.
- **Engine**: engine, model, scale, denoise, device, tile size, TTA. Only combinations the engine ships model
  files for are offered.
- **Output**: output folder (default: next to the source), image format (PNG / WebP / JPEG), video codec and container.
- **Progress and log**: current file and stage with fps and ETA, file and queue progress, full log
  (also saved to `~/Library/Application Support/UpscaleForge/Logs`).

The **Models** tab is a browser for [OpenModelDB](https://openmodeldb.info): search, filter by scale,
architecture and tag, read the details, and **Download**. Files are checked against the catalog's SHA-256 and then
loaded once by spandrel to read the architecture and scale. **Use for upscaling** selects the model on the Upscale
tab. *Add files…* takes `.pth` / `.safetensors` files you already have. Models only offered on Mega, OneDrive,
Mediafire etc. are marked *Browser only*: open the download page, then add the file.

**Stop** keeps finished video chunks: pressing **Start** again resumes from the next chunk.
**Send to Vidz** opens a finished video in Vidz (if `/Applications/Vidz.app` exists) for the x265 / AV1 encode.

### Engines

| Engine | Models | Scales | Denoise | Device |
|---|---|---|---|---|
| Real-ESRGAN (ncnn-vulkan) | realesr-animevideov3, realesrgan-x4plus, realesrgan-x4plus-anime | 2-4 / 4 / 4 | – | GPU |
| Real-CUGAN (ncnn-vulkan) | se, pro, nose | 2-4 / 2-3 / 2 | conservative, none, 1x-3x | GPU or CPU |
| waifu2x (ncnn-vulkan) | cunet, upconv_7 anime, upconv_7 photo | 1-8 / 2-8 / 2-8 | none, 0-3 | GPU |
| PyTorch ([spandrel](https://github.com/chaiNNer-org/spandrel)) | any RGB model from OpenModelDB or your own files | the model's own | built into the model | GPU (MPS) or CPU |

The ncnn engines are universal macOS builds; Vulkan runs on Metal through MoltenVK, so they use the Apple GPU.
The current waifu2x macOS build exits without output in CPU mode, so CPU is only offered for Real-CUGAN and PyTorch.

**PyTorch engine.** spandrel detects the architecture from the weights, so ESRGAN, Compact, SPAN, DAT, HAT,
SwinIR, OmniSR, (Real)PLKSR, ATD, DRCT, RGT, MoSR, DITN, CRAFT, Real-CUGAN and more all load. 619 of the 672
OpenModelDB models run; the rest are video-interpolation models (step 3), non-RGB models, or architectures spandrel
only has in its non-commercial extras (SRFormer...). Half precision (fp16) is used when the architecture supports it.
Tile size 0 runs whole frames and switches to tiles by itself when the GPU runs out of memory.
`.safetensors` is preferred when a model has both; `.pth` files are read with spandrel's restricted unpickler, which
only accepts tensors and plain data, so a model file cannot run code.

Speed varies a lot by architecture. 1080p → 4K on an M6 (32 GB), fp16: Compact ≈ 12 fps, SPAN ≈ 3.5 fps,
OmniSR ≈ 0.1 fps. Pick Compact / SPAN for long videos and the transformers (DAT, HAT, OmniSR...) for images.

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

- **PyTorch** needs no frame files: one FFmpeg decoder pipes 16-bit RGB into one long-running worker, whose output
  goes straight into the FFmpeg encoder of the current segment. A new segment starts every ~10 seconds of video,
  which is the resume granularity. The lossless RGB codecs store PyTorch output as 10-bit RGB.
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
HDR sources are processed as SDR RGB (8-bit for the ncnn engines); the log warns about it.

Images through PyTorch are decoded, upscaled and encoded in memory too. Transparency is kept: the alpha channel is
upscaled with Lanczos and merged back. 16-bit PNG sources give 16-bit PNG output.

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
tests/UpscaleForge.Smoke/bin/Debug/net10.0/UpscaleForge.Smoke --getmodel 2x-DigitalFlim-SuperUltraCompact
sh testmedia/make-clips.sh "$HOME/Library/Application Support/UpscaleForge/Tools" testmedia/clips
sh testmedia/run-tests.sh gpu     # every engine on the Mac's GPU
sh testmedia/run-tests.sh cpu     # what CI runs: Real-CUGAN and PyTorch on the CPU
```

`run-tests.sh` checks each output's resolution, frame count, audio, subtitles and chapters, and runs a
stop-and-resume job for each pipeline (ncnn chunks and PyTorch streaming), then checks that frames on both sides
of a segment boundary and after the resume point line up with the source frame for frame.
Other harness commands: `--omdb` (catalog summary), `--models` (inspect the Models folder), `--probe <file>`.

GitHub's macOS runners have no usable GPU, so CI (`.github/workflows/macos.yml`) runs the CPU matrix, builds the
app bundle, smoke-launches it and attaches the zip to tagged releases. Run the GPU matrix on a real Mac.

## Roadmap

1. ✅ App, Tools tab, CI. Real-ESRGAN, Real-CUGAN, waifu2x for images and video; ProRes / FFV1 / lossless HEVC with audio copied.
2. ✅ PyTorch backend on the Mac GPU (MPS) with spandrel, private Python from python-build-standalone,
   OpenModelDB model browser, in-memory streaming video pipeline.
3. RIFE / CAIN / DAIN interpolation, RealSR, SRMD, Anime4KCPP, persistent batch queue, presets by unified memory size.
4. SeedVR2, FlashVSR and SUPIR in the app's own Python (no ComfyUI); large variants offered only with enough memory.
