# UpscaleForge

AI image and video upscaler for Apple Silicon Macs (M-series), Windows x64 PCs and Windows on Arm (NVIDIA RTX Spark),
modeled on
[Waifu2x-Extension-GUI](https://github.com/AaronFeng753/Waifu2x-Extension-GUI). C# / .NET 10 + Avalonia,
same structure and CI as [Vidz](https://github.com/shockaholic/Vidz). On a Mac the AI models run on the Apple GPU
(Metal / MPS); on Windows the PyTorch and diffusion engines run on NVIDIA GPUs through CUDA, and the ncnn engines
on any Vulkan GPU (NVIDIA, AMD, Intel). The Windows on Arm build is native ARM64 and uses NVIDIA's CUDA PyTorch for
the GB10, so an RTX Spark with 128 GB of unified memory runs the largest models, like a 128 GB Mac.

> Status: **step 3 of 4**. Image and video upscaling with Real-ESRGAN, Real-CUGAN, waifu2x, RealSR, SRMD and any
> OpenModelDB model through PyTorch on the Apple GPU; RIFE / CAIN / DAIN frame interpolation; presets, a batch
> queue that survives quitting; output to ProRes / FFV1 / lossless HEVC with audio, subtitles and chapters copied.
> See the roadmap below.

## Download

Releases carry `UpscaleForge-x.y.z-macos-arm64.zip`, `UpscaleForge-x.y.z-windows-x64.zip` and
`UpscaleForge-x.y.z-windows-arm64.zip` (Windows on Arm: RTX Spark, Snapdragon).

- **macOS**: the app is ad-hoc signed (no Apple Developer ID): on first launch open **System Settings → Privacy &
  Security** and click **Open Anyway**. Data folder: `~/Library/Application Support/UpscaleForge`.
- **Windows**: unzip the `UpscaleForge` folder anywhere with room for models and run `UpscaleForge.exe` (portable,
  self-contained: no .NET install). SmartScreen may warn because the exe is not code-signed: *More info → Run
  anyway*. Tools, Models, Settings, Logs and Temp are created next to the exe, like Vidz (if that folder is not
  writable, e.g. Program Files, `%LOCALAPPDATA%\UpscaleForge` is used).
- **Windows on Arm**: the same, from the `windows-arm64` zip. The app, FFmpeg (BtbN's winarm64 build), Python and
  PyTorch are native ARM64. With an NVIDIA GPU (RTX Spark / GB10) PyTorch is NVIDIA's CUDA build for Windows on Arm
  from pypi.nvidia.com, which bundles the CUDA runtime and cuDNN (only the NVIDIA driver is needed); without one it
  is the CPU build from download.pytorch.org (PyPI has no ARM64 Windows torch). The ncnn engines (Real-ESRGAN,
  Real-CUGAN, waifu2x, RealSR, SRMD, RIFE, CAIN, DAIN) exist only as x64 builds: Windows runs them through its x64
  emulation, and their GPU work reaches the GPU through the NVIDIA driver's ARM64EC Vulkan loader. The diffusion
  engines' Python packages are installed from wheels only, since a source build needs Visual Studio's ARM64 C++ tools (SUPIR therefore gets
  open_clip_torch 3.x: 4.x needs tiktoken, which has no ARM64 Windows wheel).

On first start the **Tools** tab opens. Click **Install / update all**: it downloads FFmpeg (Mac: Apple Silicon
build from ffmpeg.martin-riedl.de; Windows: BtbN's static win64 GPL build of the newest release), the engines from
their GitHub releases, and a private Python
([python-build-standalone](https://github.com/astral-sh/python-build-standalone)) with PyTorch and spandrel into
`Tools`. On Windows with an NVIDIA GPU, PyTorch is the CUDA build from download.pytorch.org for the newest CUDA
version the installed driver supports (about 3-5 GB; RTX 50-series cards need CUDA 12.8 or newer, which recent
drivers have); without one it is the CPU build. On a Mac it is about 1 GB. Versions are never hard-coded; each check
reads the newest release. Nothing is installed into the system Python or Homebrew.

**Memory budget.** Presets, tile sizes and which diffusion models are offered depend on memory. On a Mac that is
the unified memory. On Windows it is the NVIDIA card's VRAM, counted as VRAM / 0.7 because a dedicated card can use
nearly all of it while a Mac's GPU gets about 70% of unified memory (an RTX 5090's 32 GB ≈ a 46 GB Mac, 24 GB ≈ 34).
An NVIDIA GPU that shares system memory counts like a Mac: the budget is system memory. That is any NVIDIA GPU on
Windows on Arm (the RTX Spark's `nvidia-smi` reports only an 8 GB carve-out, and lists its NPU, which is skipped),
and on Linux a GB10 that reports no memory size or about the system's. A 128 GB RTX Spark, where Windows sees
118 GB, gets every preset and diffusion model. The Tools tab shows the machine and its budget. Two models are also offered by VRAM, from measurements on an RTX 5090:
SeedVR2 7B from 32 GB (18 GiB in use at 1080p with the batch of 5 the app picks; about 0.5 fps) and the DRCT-L
photo preset from 24 GB (720p → 4K: 19 GB with 768 px tiles; the preset uses 512 px). On that card SeedVR2 3B runs at
about 0.7 fps at 1080p.

Measured on an RTX Spark (N1X, 128 GB; Windows sees 118 GB, CUDA can allocate 102 GiB; bf16 matmul about 83 TFLOPS),
540p → 1080p, 300 frames (before 0.10.1, which made the fast ncnn engines write their frames on more threads):

| Engine | Time | fps |
|---|---|---|
| PyTorch, 2x-DigitalFlim-SuperUltraCompact (CUDA) | 11.4 s | 26 |
| Real-ESRGAN animevideov3 x2 (x64 ncnn, emulated) | 27.9 s | 11 |
| RIFE v4.6 2x (600 frames out) | 45.7 s | 13 out |
| Real-CUGAN se x2 | 47.5 s | 6.3 |
| Real-ESRGAN x4plus x4, fit to 1080p | 782 s | 0.38 |

The emulated x64 ncnn engines pick the NVIDIA Vulkan driver by default; the second Vulkan device listed, Microsoft's
Direct3D 12 layer over the same GPU, is about 9x slower. SeedVR2 at 1080p: 3B about 0.25 fps; 7B about 0.25 fps
with the batch of 33 the app picks (31 GiB of GPU memory in use, 52 GiB of RAM still free). Batch 57 also fits
(35 GiB) but is about 8% slower, so the batch is not raised further.

DAIN uses its 2021 build on both platforms: the 2022 build crashes on Apple GPUs and on Windows.

## Using it

The **Upscale** tab follows Waifu2x-Extension-GUI's layout:

- **Queue / Player**: the queue takes images, videos or whole folders (drop them, or *Add files… / Add folder…*);
  each file shows its type, resolution / frame rate / tracks, status and progress. Double-click a file (or click
  *Player*) to open it in the player (below).
- **Preset**: ready-made settings (anime, live action, old/noisy video, frame rate only, photos), filtered and
  tuned for the Mac's unified memory: transformer models get smaller tiles on 32 GB Macs, and the heaviest
  (DRCT-L) is only offered from 64 GB. Presets that use an OpenModelDB model download it on *Apply*.
  *Save current settings as…* adds your own (`Settings/presets.json`).
- **Engine**: engine, model, scale, denoise, device, tile size, TTA. Only combinations the engine ships model
  files for are offered.
- **Output size**: *Engine scale* (whatever the model outputs), *Original*, *2x* / *4x*, 640×480, 768×576, 720p,
  1080p, 1440p, 4K, 8K or a custom width × height (0 on one side follows the source's shape). The engine then runs
  at the smallest of its scales that reaches the size (a 720×480 DVD to 1080p runs at 3x), and FFmpeg resizes the
  rest with Lanczos. Fixed sizes come out with square pixels, so anamorphic DVDs get their real shape (1440×1080
  for 4:3). When the source's shape differs from the box: *Fit inside*, *Crop to fill*, *Pad with black bars*
  (transparent for images with alpha) or *Stretch*. *Original* upscales and scales back down, for cleaner detail at
  the same size. The size is added to the file name (`name_realesrgan-av3-x3_1440x1080.mkv`) and saved in presets.
- **Fields** (videos): *Auto* checks each video and deinterlaces interlaced ones (to 50 / 59.94 fps) or inverse
  telecines telecined film (to 23.976 fps) before upscaling; or pick a mode yourself
  (see [Interlaced and telecined video](#interlaced-and-telecined-video)). The queue shows what was detected, in plain
  words first: *Film or film-style*, *Videotape or interlaced video*, *Mostly film* / *Mostly videotape*, or *Not sure*.
- **Remove rainbows** (PAL videos, set by the scan): cancels the false colours that shimmer on fine detail of PAL DVDs
  made from NTSC tapes. See [Rainbows](#rainbows).
- **Remove blended frames** (PAL videos, set by the scan): keeps the clean field of each frame of PAL DVDs converted from
  NTSC by mixing fields, so moving outlines are no longer ghosted. See [Blended frames](#blended-frames).
- **Smooth jagged lines** (videos, off by default): joins stair-stepped outlines into smooth lines before upscaling, for
  cartoons whose thin lines turn into saw teeth. See [Jagged lines](#jagged-lines).
  The scan cannot tell these lines from fine detail, so this one is always your choice.
- **Clean up only** (videos, off by default): runs the field handling and the clean-up options above without upscaling,
  at the source's own size, to finish the video in another upscaler. See [Clean up only](#clean-up-only).
- **Frame interpolation** (videos): RIFE, CAIN or DAIN after upscaling, 2x-8x the frame rate (RIFE v4.x and DAIN;
  the other models are 2x only). *Interpolate only* changes the frame rate without upscaling.
- **Film grain** (videos and images): gives over-smooth, plastic-looking upscales a natural texture. Pick a look and an
  amount; *Grain only* adds it to files that are already upscaled. See [Film grain](#film-grain).
- **Output**: output folder (default: next to the source), image format (PNG / WebP / JPEG), video codec and container.
- **Progress and log**: current file and stage with fps and ETA, file and queue progress, full log
  (also saved to `~/Library/Application Support/UpscaleForge/Logs`).

### Player and preview encodes

The player shows the selected file frame by frame, exactly as stored: no deinterlacing, and non-square pixels
(DVD, DV) drawn at their display shape, so interlacing shows up as combing while you scrub. The header says whether
the stream is flagged interlaced (and which field comes first).

- **Timeline**: thumbnails with a time ruler; click or drag anywhere to scrub. Seeks are frame-exact, also in
  MPEG-2 program streams (`.mpg` / `.vob`) and transport streams, whose own seeking can land a frame off.
- **Transport**: start, −1 s, previous frame, play / pause, next frame, +1 s, end. Keys: Space, ← / →,
  Shift+← / Shift+→, Home / End. Playback runs at the source frame rate, dropping frames when the decoder can't keep
  up; it has no sound.
- **Preview 10 / 20 / 30 s**: processes that many seconds from the playhead with the current engine, interpolation
  and codec settings, through the same pipeline as a full job, so it looks exactly like the finished file will.
  The section is cut losslessly first (FFV1 + FLAC) so it starts on exactly the frame under the playhead. Previews
  are kept per source in `Temp/previews` and listed under *Compare*. A dashed box on the timeline marks what the
  next preview will cover; the selected preview's section is highlighted.
- **Compare**: a preview or the finished output against the source. *Split* shows both with a line you drag;
  *Original* / *Processed* switch between them. The mouse wheel zooms around the pointer (pixels stay sharp
  when magnified), dragging pans, and a double-click toggles fit / 100 %. Outside a preview's section the source is shown.

The **Models** tab is a browser for [OpenModelDB](https://openmodeldb.info): search, filter by scale,
architecture and tag, read the details, and **Download**. Files are checked against the catalog's SHA-256 and then
loaded once by spandrel to read the architecture and scale. **Use for upscaling** selects the model on the Upscale
tab. *Add files…* takes `.pth` / `.safetensors` files you already have. Models only offered on Mega, OneDrive,
Mediafire etc. are marked *Browser only*: open the download page, then add the file.
**Add from link** takes a pasted openmodeldb.info model page (for example a model added to the site after the
catalog was cached; the catalog is refreshed when the id is new) or a direct `.pth` / `.safetensors` link on GitHub,
Hugging Face, Google Drive or any https server. Every architecture spandrel supports (ESRGAN, Compact, SPAN, DAT,
HAT, SwinIR, OmniSR, PLKSR, RCAN, ...) runs, whether or not the model is on OpenModelDB.

**Stop** keeps finished video chunks: pressing **Start** again resumes from the next chunk. The queue (order,
states, outputs) is saved in `Settings/queue.json` after every change, so it comes back after quitting or a crash;
a video that was running comes back as *Stopped* and resumes where it was. ▲ / ▼ reorder, *Redo* runs a finished
or failed file again. Settings has *Resume the saved queue when the app opens* and *Delete unfinished jobs*.
**Send to Vidz** opens a finished video in Vidz (if `/Applications/Vidz.app` exists) for the x265 / AV1 encode.

### Engines

| Engine | Models | Scales | Denoise | Device |
|---|---|---|---|---|
| Real-ESRGAN (ncnn-vulkan) | realesr-animevideov3, realesrgan-x4plus, realesrgan-x4plus-anime | 2-4 / 4 / 4 | – | GPU |
| Real-CUGAN (ncnn-vulkan) | se, pro, nose | 2-4 / 2-3 / 2 | conservative, none, 1x-3x | GPU or CPU |
| waifu2x (ncnn-vulkan) | cunet, upconv_7 anime, upconv_7 photo | 1-8 / 2-8 / 2-8 | none, 0-3 | GPU |
| RealSR (ncnn-vulkan) | DF2K_JPEG, DF2K | 4 | – | GPU or CPU |
| SRMD (ncnn-vulkan) | srmd | 2-4 | none, 0-10 | GPU |
| PyTorch ([spandrel](https://github.com/chaiNNer-org/spandrel)) | any RGB model from OpenModelDB or your own files | the model's own | built into the model | GPU (MPS) or CPU |

The ncnn engines are universal macOS builds; Vulkan runs on Metal through MoltenVK, so they use the Apple GPU.
The current waifu2x and SRMD macOS builds have no working CPU mode, so CPU is only offered for Real-CUGAN, RealSR,
RIFE and PyTorch. [Anime4KCPP](https://github.com/TianZerL/Anime4KCPP) only publishes Windows builds, so it is not
included yet.

### Film grain

| Look | What it is | Best for |
|---|---|---|
| Subtle | barely visible; takes the plastic look off flat colours and skin | cartoons and anime |
| 35 mm film | fine grain, a little stronger in the shadows | live action; cartoons if Subtle is too faint |
| 16 mm film | clearly visible, coarser, a little colour | a rough film look |
| Heavy / vintage | strong and coarse, some colour | old or low-light footage |
| Even noise | the same fine noise at every brightness | matching Hybrid's Add Grain |

*Amount* scales the strength (0-300 %): 100 % is the look as designed, 50 % half as strong. *Fine-tune* opens the values behind the look, modelled on GrainFactory3: strength
and size for shadows, midtones and highlights, the brightness where they blend into each other, colour, and the seed.
Strength is the grain's standard deviation in 8-bit levels, so the numbers are not the ones of GrainFactory3 or AddGrain.
Size is in pixels at 1080p and grows with the output, so a look is the same at 1080p and 4K.

- Grain is the last step, after upscaling, interpolation and the resize, and is added in 16 bits with FFmpeg's own filters
  on the CPU. It works with every engine and codec. Pure black and white stay clean, so letterbox bars get none.
- The pattern changes every frame and depends only on the settings and the frame number: a resumed job gets the same grain.
- *Grain only* keeps the file's size and frame rate, needs no engine, and keeps HDR10 / HLG tags. With interpolation on as
  well, the video is interpolated and grained but not upscaled.
- A preview with grain keeps the upscaled section without it. The next preview that changes only the grain reuses
  that, so it takes seconds even with a slow model, and both can be picked under *Compare*.
- Grain makes the lossless / ProRes file bigger, and a low-bitrate x265 or AV1 encode smooths it away again. Give that encode
  enough quality (x265: `--tune grain`), or use the encoder's own grain synthesis there instead (SVT-AV1: `film-grain`).

### Frame interpolation

| Engine (ncnn-vulkan) | Models | Multiplier | Device |
|---|---|---|---|
| [RIFE](https://github.com/nihui/rife-ncnn-vulkan) | v4.6 (default), v4, anime, v3.1, v2.4, v2.3, UHD, HD | v4.x: 2, 3, 4, 6, 8; others 2 | GPU or CPU |
| [CAIN](https://github.com/nihui/cain-ncnn-vulkan) (optional) | cain | 2 | GPU |
| [DAIN](https://github.com/nihui/dain-ncnn-vulkan) (optional) | best | 2, 3, 4, 6, 8 | GPU |

Interpolation runs per chunk, after upscaling: each chunk also carries the next chunk's first frame so motion is
interpolated across chunk boundaries, and output frame *k × multiplier* is exactly source frame *k*. The output
frame rate is exact (24000/1001 × 2 = 48000/1001). RIFE uses its UHD mode for output 2560 pixels wide and up.
The newest DAIN release (20220728) crashes on MoltenVK, so the installer takes 20210210.

**PyTorch engine.** spandrel detects the architecture from the weights, so ESRGAN, Compact, SPAN, DAT, HAT,
SwinIR, OmniSR, (Real)PLKSR, ATD, DRCT, RGT, MoSR, DITN, CRAFT, Real-CUGAN and more all load. 619 of the 672
OpenModelDB models run; the rest are video-interpolation models (step 3), non-RGB models, or architectures spandrel
only has in its non-commercial extras (SRFormer...). Half precision (fp16) is used when the architecture supports it.
Tile size 0 runs whole frames and switches to tiles by itself when the GPU runs out of memory.
`.safetensors` is preferred when a model has both; `.pth` files are read with spandrel's restricted unpickler, which
only accepts tensors and plain data, so a model file cannot run code.

Speed varies a lot by architecture. 1080p → 4K on an M6 (32 GB), fp16: Compact ≈ 12 fps, SPAN ≈ 3.5 fps,
OmniSR ≈ 0.1 fps. Pick Compact / SPAN for long videos and the transformers (DAT, HAT, OmniSR...) for images.

**Multi-frame models.** TemporalSPANv2 models from [traiNNer-redux](https://github.com/the-database/traiNNer-redux)
(`temporalspanv2`, Apache 2.0) also load, although spandrel does not know them: each output frame is made from itself
and its neighbours (usually 5 frames), so DVD noise that differs from frame to frame can be told apart from detail.
The models list shows them as "TemporalSPANv2, 2x, 5 frames".
- Every frame's features and every 3-frame step are worked out once and reused by the neighbouring outputs, so a
  5-frame model costs about two single-frame passes per frame, not four.
- Past the first or last frame, and across a scene cut, the nearest frame on the same side is repeated instead, so
  no picture from another shot leaks in. A cut is a big change of a small grey thumbnail, or a smaller change that is
  six times the biggest change of the eight frames before (cartoons hold each drawing for two or more frames).
- Videos stream through one worker as usual; with frame interpolation (chunk folders) each chunk starts afresh.

**Match source colors** (PyTorch, on by default) undoes the tint a model adds. Models pick up small color shifts from
their training pictures; one took 2.8 / 1.4 / 1.8 levels of 255 off red / green / blue, which turns greys and skin
yellow-green. The upscaled frame is averaged down to source size, and its difference from the source, blurred over about
12 pixels, is added back. Detail and edges stay the model's own. Untick it for models that are meant to change colors.

**Steady still areas** (PyTorch, videos) blends each upscaled frame with up to 2 frames before and after, only where
that part of the picture stands still (a 5×5 average of the difference: full weight when it is the same, none from
3 levels of 255 up). It calms the shimmer of DVD noise, which an upscaler draws a little differently on every frame;
moving things and cuts get no weight, so nothing ghosts. Output files get `_steady` after the model name. On an Angry
Beavers episode the change in still areas dropped by about 45% with no measurable loss of detail.

### Diffusion engines

| Engine | Models | Scales | For | Weights |
|---|---|---|---|---|
| [SeedVR2](https://github.com/numz/ComfyUI-SeedVR2_VideoUpscaler) (Apache-2.0) | 3B; 7B and 7B sharp on 64 GB+ Macs | 2-4 | video restoration, images | 7.3 GB (3B), 17 GB (7B) |
| [FlashVSR+](https://github.com/OpenImagingLab/FlashVSR_Plus) (Apache-2.0) | Turbo, Base | 2-4 | low-resolution video | 7 GB |
| [SUPIR](https://github.com/Fanghua-Yu/SUPIR) (**non-commercial**) | v0Q (quality), v0F (fidelity) | 1, 2, 4 | photo restoration | 9.6 GB (with SDXL) |

These are optional tools in the Tools tab (category *Diffusion*): the upstream Python code at a pinned commit,
plus its packages pip-installed into the app's Python. No ComfyUI. The weights download from Hugging Face at
pinned revisions the first time a model is used and are checked against their SHA-256 (`Models/Diffusion`).
The upstream code targets CUDA, so `uf_diffusion_worker.py` patches it at run time for the Apple GPU:
CUDA calls become MPS or no-ops, float64 maths moves to the CPU, xformers attention becomes SDPA, FlashVSR's block-sparse
attention becomes a gather-based SDPA (same result as dense, a fraction of the memory) and SUPIR's text encoders
are adapted to current open_clip / transformers. On CUDA without FlashVSR's `block_sparse_attn` kernel (there is no
build for Windows on Arm) the same gather-based attention replaces upstream's fallback, which refuses frames of
about 720p and up. The commits are pinned because the patches are written against them.
SUPIR's licence only allows non-commercial use; the Tools tab says so before it is installed.

SeedVR2 picks its batch (4n+1 frames) from the unified memory and the output size, and VAE tiles of 512 px below
64 GB (1024 above). Measured on an M6 (32 GB):

| Job | Speed | Peak memory |
|---|---|---|
| SeedVR2 3B, 480p → 720p, batch 13 | 0.2 fps | 18 GB |
| SeedVR2 3B, 540p → 1080p, batch 5 | 0.07 fps | 16 GB |
| FlashVSR+ Turbo, 256p → 512p | ≈ 1 fps | 15 GB |
| FlashVSR+ Turbo, 540p → 1080p | 0.03 fps | 21 GB |
| SUPIR v0Q, 30 steps, 1.5 MP | ≈ 90 s per image | 22 GB |

They are for short clips and single photos, not feature-length video; FlashVSR+ is practical up to about 720p on a Mac.
Diffusion output can contain invented detail. Use the GAN / PyTorch engines when faithfulness matters.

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

- **PyTorch** without interpolation needs no frame files: one FFmpeg decoder pipes 16-bit RGB into one long-running worker, whose output
  goes straight into the FFmpeg encoder of the current segment. A new segment starts every ~10 seconds of video,
  which is the resume granularity. The lossless RGB codecs store PyTorch output as 10-bit RGB.
- The ncnn engines only read image files, so frames go through chunk folders. The three stages overlap, and at
  most two chunks of frames are on disk (about 2 GB each by default; *Chunk frames* overrides it).
  The app has them write their PNGs on half the CPU threads (2 to 12). Their own default of 2 leaves a fast GPU waiting:
  a 480p episode (34006 frames) through animevideov3 x2 takes 8.7 instead of 23.2 minutes on an RTX 5090 + Ryzen 9 9950X.
- Each finished segment is recorded in `state.json` in the work folder, so a stopped, crashed or failed job
  resumes at the next chunk. The work folder is deleted after a successful mux. Segments whose frame rate is not the
  job's (made by an older version that read the source differently) are not reused: the job starts over, and the log says so.
- Frame-exact: constant frame rate output at the source's rate (after deinterlacing / inverse telecine, see
  below); colour matrix taken from the source
  (untagged SD = BT.601), output tagged BT.709 (BT.2020 sources stay BT.2020).

| Codec | Pixel format | Container |
|---|---|---|
| ProRes 422 HQ | 10-bit 4:2:2 | MKV or MOV |
| ProRes 4444 | 10-bit 4:4:4 | MKV or MOV |
| FFV1 (level 3) | RGB, lossless (8-bit has an unused, opaque alpha channel, because VLC 3 tints FFV1 without one green) | MKV |
| HEVC lossless (x265) | RGB, lossless | MKV |

FFV1 is meant for further encoding, not for watching: it takes a lot of CPU to decode, and players that use one thread
for it (PotPlayer manages about 21 fps at 1440x960 on a Ryzen 9 9950X) show the picture seconds behind the sound. The
file itself is in sync. ProRes plays fine.

MKV keeps every audio, subtitle (including PGS/VobSub) and font attachment. MOV converts text subtitles to
mov_text and leaves out bitmap subtitles; audio that MOV cannot hold is stored as 24-bit PCM.
HDR sources are processed as SDR RGB (8-bit for the ncnn engines); the log warns about it.

Images through PyTorch are decoded, upscaled and encoded in memory too. Transparency is kept: the alpha channel is
upscaled with Lanczos and merged back. 16-bit PNG sources give 16-bit PNG output.

### Interlaced and telecined video

Upscalers expect progressive frames: an interlaced frame's combing gets upscaled as detail. So each video is
checked first, and the **Fields** setting decides what happens before upscaling:

| Detected | What it means | Auto does |
|---|---|---|
| Progressive | whole frames | nothing |
| Interlaced (top / bottom field first) | camcorder, broadcast and most DVD video: two fields per frame, 1/50 or 1/60 s apart | deinterlaces to double rate: 50 / 59.94 fps |
| Telecined (3:2 pulldown) | 23.976 fps film or anime made into 29.97 fps by repeating fields | inverse telecine: back to the 23.976 film frames |
| Mixed, at least half film | telecined film with interlaced video parts | inverse telecine; leftover combed frames are deinterlaced |
| Mixed, mostly videotape | a tape show with film parts, such as a filmed opening | deinterlaces to double rate, so the tape parts stay smooth |
| Repeated frames | film or video converted to 29.97, 59.94 or 119.88 fps by repeating whole frames | drops the repeats: back to 23.976, or half the rate |
| Soft telecine | DVD film stored at 23.976 with repeat-field flags | nothing: FFmpeg decodes the film frames |

MKV remuxes of soft-telecined DVDs (MakeMKV, mkvmerge) report 29.97 fps, because each frame keeps the length its
repeat-field flag gave it. The frame count and duration the muxer stores with the stream show the 23.976 film rate,
so these are recognised as soft telecine too and upscaled at 23.976 fps, without a repeated frame in every five.
Some remuxes of interlaced video go the other way: their timestamps read as 59.94 fps for 29.97 frames. When those
tags count half the reported rate, the tags' rate is used, so deinterlacing to one frame per field gives 59.94 fps,
not 119.88 with every frame shown twice.

Detection looks at the frames, not at the file's flags. At 29.97 fps it checks 240 frames at twelve points of the file,
otherwise 400 at five (the whole file when it is short), and keeps the result.

- FFmpeg's `idet` filter finds combing, and which field comes first.
- Telecined film repeats one field of each kind in every 5 frames. Each field is compared with the one before of its
  kind, averaged over 8 of those cycles, so film grain cancels out. The score is the change on the quietest beat over
  the change on the others. Sections of *Tales from the Darkside*, *Dungeons & Dragons* and *The Twilight Zone* (1985)
  mostly score 0.1-0.85 and *WKRP in Cincinnati*, shot on tape, 0.92-1.0; the limits are 0.86 and 0.91, and sections between them count for
  neither.
- Progressive video at 29.97 fps, or 47 and more, is checked for whole repeated frames. At least 70-80% of the moving
  parts have to show the same pattern, so cartoons that hold their drawings (*Aqua Teen Hunger Force*) are left alone.
- The frame rate in the file is compared with the frames it really holds; a warning shows when they disagree.

It cannot tell film from a digital camera running at 24 fps: they move alike, and are handled the same way. The result
shows in the queue and in the player (with what to do about it); the log gives the details.

The modes, also available instead of Auto:

- **Deinterlace (same frame rate)**: `bwdif`, a motion-adaptive, edge-directed deinterlacer, one frame per frame.
- **Deinterlace (double rate)**: `bwdif`, one frame per field. Motion stays as smooth as the source, the way QTGMC
  (whose default is double rate) does it, but there are twice as many frames to upscale.
- **Inverse telecine (to 23.976)**: `fieldmatch` + `decimate`, FFmpeg's ports of VapourSynth's VFM / VDecimate (the
  same method as TIVTC). Only for 29.97 / 30 fps video. DVDs that switch between real and flagged pulldown are brought to
  a steady 29.97 first, so the video keeps the length of the audio.
- **Remove repeated frames**: drops whole repeats. Film at 59.94 fps is woven back into fields and inverse telecined.
- **Off**: frames are upscaled as decoded.

QTGMC itself is an AviSynth / VapourSynth script and is not available; `bwdif` is FFmpeg's best built-in
deinterlacer. The deinterlaced or film frames go through the rest of the pipeline at their new rate, so frame
interpolation, chunking and resume work on them as on any progressive video (resumed jobs give the same frames).

### Clean-up check

When you add files, the scan that finds interlacing also checks 25 and 50 fps videos for rainbows and blended frames,
and standard-definition videos for noise shimmer, on the same five sections (it adds 10-40 seconds per file, once: the
result is kept). When it finishes, *Remove rainbows*, *Remove blended frames* and *Steady still areas* are ticked if any
of the files just added needs them, and unticked if none does. The queue and the player show what was found.

- Only adding files changes these options. Selecting another file in the queue does not, so an option you untick
  stays off until you add files again.
- Rainbows: in still parts of the picture, a colour that turns the other way 4 fields later and is back after 8. *The
  Tick* scores 0.4-2.7 per 1000 still pixels, a native PAL drama 0.07; the limit is 0.35. A false alarm costs little,
  since the filter only evens out still colour.
- Blended frames: the same score the filter uses, on the sampled sections. *The Tick* shows a mixed field in 14-65% of
  moving frames; native PAL and NTSC video, soft and dim live action included, 0%. The limit is 5%.
- NTSC videos are never ticked: both filters only work on PAL.
- Noise shimmer: in still parts of the picture (no change 2 frames before and after), the mean change to the next
  frame, after the field handling Auto picks, at 240 lines. DVDs of hand-drawn cartoons and tape-sourced shows score
  0.55-1.0 levels of 255; digitally made cartoon DVDs (*Aqua Teen Hunger Force*, *Regular Show*, *Metalocalypse*)
  0.04-0.13. The limit is 0.35. HD videos are not checked: what moves there is film grain, which is worth keeping.
  *Steady still areas* only applies to PyTorch models; with another engine the tick does nothing.
- *Smooth jagged lines* is not checked: no measure tried told the stair-stepped lines of *Tales from the Cryptkeeper*
  apart from the crisp lines of other cartoons, so it stays your choice.

### Rainbows

Many 1990s cartoons were edited on NTSC composite video, where fine brightness detail leaks into the colour signal and
shows up as shimmering false colours. On PAL DVDs converted from such a master those colours reverse every 4 fields.
*Remove rainbows* averages each frame's colour with that of the frames 4 fields before and after it, which cancels them.

- It only works where the picture is still. Moving parts keep their colours, and their rainbows.
- Brightness is not touched, so lines stay as sharp as they were. On *The Tick* about half to two thirds of the shimmer in
  still areas goes away.
- It needs interlaced 25 fps video and a deinterlacing mode (or *Auto*), or video already deinterlaced to 50 fps. Other
  videos, NTSC discs included, are upscaled without it and the log says so.
- It runs before every engine, on the CPU, and needs no extra tools or disk space.

### Blended frames

Many PAL DVDs of NTSC shows were converted by mixing fields. In each scene one field of every frame is a clean picture
and the other is a mix of the pictures before and after it, which shows as doubled outlines and jerky motion every other
frame. Which field is the mixed one changes from scene to scene.

*Remove blended frames* first scans the whole video (under 2 minutes for a 20-minute episode on a fast PC), scores how much every field
looks like a mix of its neighbours, and picks one field per frame: the clean one, changing sides only where the scene
does. The job then keeps only those fields.

- The result has the source's own frame rate (25 fps), length and timing, so the audio stays in sync. Upscaling takes
  about half as long as at 50 fps.
- On *The Tick* about 99% of the fields it drops are mixes or copies of a field it keeps. Where both fields of a frame
  are mixed, the lesser mix is kept.
- With *Remove rainbows* on as well, the rainbows are removed first, on all 50 fields.
- It needs interlaced 25 fps video and a deinterlacing mode (or *Auto*). Other videos are upscaled without it and the log
  says so. The scan is kept with the job, so a resumed job does not scan again.

### Jagged lines

Some tape-mastered cartoons (*Tales from the Cryptkeeper*, for one) store thin, shallow outlines as a short dash on each
picture line. Every model sharpens those dashes, so the lines come out as saw teeth, and freckles and other small marks
become little crosses. *Smooth jagged lines* rebuilds each field of the frame with FFmpeg's edge-following
interpolation and averages the two, which joins the dashes into a line before the model sees it.

- It works with every engine and model, on any video, after deinterlacing and the other clean-up options.
- Very fine detail gets a little softer, so leave it off for videos whose lines are already smooth. Try a preview first.

### Clean up only

*Clean up only (no upscaling)* writes the video after deinterlacing / inverse telecine, rainbow and blended-frame removal
and line smoothing, but without upscaling, for upscalers that do not fix these themselves (Topaz Video AI's Starlight
models, for one). A 22-minute DVD episode takes a couple of minutes.

- The result keeps the source's size and pixel aspect (a 720x480 DVD stays 720x480, flagged 4:3) at the frame rate after
  the field handling: 23.976 fps for telecined film, 59.94 / 50 fps for interlaced video on Auto.
- DVD-size sources keep their own colours (BT.601, tagged NTSC or PAL as the source), where upscales become HD
  colour (BT.709). Programs that ignore the tags and assume BT.601 for SD video still show the right colours.
- The engine and the output size are not used. Audio, subtitles and chapters are copied as usual.
- ProRes 422 HQ (MOV or MKV) is the safest codec for other apps. Leave film grain off: another upscaler treats it as noise.
- With frame interpolation on, the cleaned-up video is interpolated but not upscaled.

## Building

```bash
dotnet build UpscaleForge.sln
sh build/macos/make-app.sh 0.17.1 out      # macOS: UpscaleForge.app + zip
```

```powershell
powershell -ExecutionPolicy Bypass -File build\windows\make-zip.ps1 0.17.1 out   # Windows: portable folder + zip
powershell -ExecutionPolicy Bypass -File build\windows\make-zip.ps1 0.17.1 out win-arm64   # Windows on Arm (also from an x64 PC)
```

On Windows the test commands below run the same way in Git Bash (`UpscaleForge.Smoke.exe`; the data folder of the
harness and of dev builds is `%LOCALAPPDATA%\UpscaleForge`).

### Tests

```bash
dotnet build tests/UpscaleForge.Smoke
tests/UpscaleForge.Smoke/bin/Debug/net10.0/UpscaleForge.Smoke --selftest
tests/UpscaleForge.Smoke/bin/Debug/net10.0/UpscaleForge.Smoke --install
tests/UpscaleForge.Smoke/bin/Debug/net10.0/UpscaleForge.Smoke --getmodel 2x-DigitalFlim-SuperUltraCompact
sh testmedia/make-clips.sh "$HOME/Library/Application Support/UpscaleForge/Tools" testmedia/clips
sh testmedia/run-tests.sh gpu     # every engine on the Mac's GPU
sh testmedia/run-tests.sh cpu     # what CI runs: Real-CUGAN, RealSR, RIFE and PyTorch on the CPU
tests/UpscaleForge.Smoke/bin/Debug/net10.0/UpscaleForge.Smoke --install seedvr2 flashvsr supir
tests/UpscaleForge.Smoke/bin/Debug/net10.0/UpscaleForge.Smoke --getdiffusion seedvr2/3b flashvsr/turbo supir/v0Q
sh testmedia/run-tests.sh diffusion   # SeedVR2, FlashVSR+, SUPIR (about 24 GB of weights; 32 GB Mac or more)
```

`run-tests.sh` checks each output's resolution, frame count, audio, subtitles and chapters, and runs a
stop-and-resume job for each pipeline (ncnn chunks, PyTorch streaming and RIFE interpolation), then checks that frames on both sides
of a segment boundary and after the resume point line up with the source frame for frame.
Other harness commands: `--omdb` (catalog summary), `--models` (inspect the Models folder), `--presets`,
`--probe <file>`; `--upscale <file> preset="Photos · fast"` applies a preset.
`UPSCALEFORGE_SCREENSHOT=/tmp/shot` renders every tab to PNGs and quits (`UPSCALEFORGE_AUTOSTART=1` runs the
saved queue first; `UPSCALEFORGE_SCREENSHOT_PLAYER=<video>:<frame>[:preview]` also opens that video in the player,
optionally presses *Preview*, renders each compare mode and times two seconds of playback).
`--upscale <file> res=1920x1080 fit=Crop` (or `res=custom cw=1000 ch=0`) sets the output size;
`--link <url>` adds a model the way *Add from link* does.
`--grab <video> <frame...>` checks that the player's seeks return exactly those frames; `--upscale <file> preview=<seconds> plen=10`
makes a preview encode; `grain=35mm gamount=150` (or `grain=4/3/2 gsize=1.5 gcolor=20`) adds film grain, `gonly=1` without upscaling;
`rainbows=1` removes rainbows; `unblend=1` removes blended frames; `smooth=1` smooths jagged lines.
`UPSCALEFORGE_MEMORY_GB=16` makes the app and harness behave as on a Mac with that much memory (presets, tiles,
which diffusion models are offered).

GitHub's macOS runners have no usable GPU, so CI (`.github/workflows/macos.yml`) runs the CPU matrix, builds the
app bundle, smoke-launches it and attaches the zip to tagged releases. Run the GPU matrix on a real Mac.
The Windows runners have neither a GPU nor a Vulkan driver, so `.github/workflows/windows.yml` runs the PyTorch
engine on the CPU (`run-tests.sh torchcpu`), builds the portable zip, smoke-launches it and attaches it to tagged
releases, once on an x64 runner and once on GitHub's Windows on Arm runner (so the ARM64 build is installed, tested
and launched natively). Run the GPU matrix on a PC with a GPU.

## Roadmap

1. ✅ App, Tools tab, CI. Real-ESRGAN, Real-CUGAN, waifu2x for images and video; ProRes / FFV1 / lossless HEVC with audio copied.
2. ✅ PyTorch backend on the Mac GPU (MPS) with spandrel, private Python from python-build-standalone,
   OpenModelDB model browser, in-memory streaming video pipeline.
3. ✅ RIFE / CAIN / DAIN interpolation, RealSR, SRMD, persistent batch queue, presets by unified memory size.
   (Anime4KCPP has no macOS release; it would need building from source.)
4. ✅ SeedVR2, FlashVSR+ and SUPIR in the app's own Python (no ComfyUI); large variants offered only with enough memory.
5. ✅ Player with frame-exact scrubbing, playback and 10 / 20 / 30 s preview encodes compared against the source.
6. ✅ Output size menu (Original, 2x / 4x, SD to 8K, custom; fit / crop / pad) and models added from a pasted link.
