namespace UpscaleForge.Core.Tools;

public enum ToolCategory { Support, Engine, Interpolation, Python, Diffusion }

public enum ToolSourceKind
{
    /// <summary>Asset from a GitHub release, chosen by regex.</summary>
    GitHubRelease,
    /// <summary>macOS arm64 FFmpeg + ffprobe from ffmpeg.martin-riedl.de (newest release build).</summary>
    MartinRiedlFFmpeg,
    /// <summary>python-build-standalone CPython with PyTorch + spandrel from PyPI.</summary>
    PythonTorch,
    /// <summary>Python source from GitHub at a pinned commit, plus PyPI packages installed into the private Python.</summary>
    PythonSource,
}

public sealed class ToolDefinition
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required ToolCategory Category { get; init; }

    /// <summary>Folder under Tools/.</summary>
    public required string Folder { get; init; }

    /// <summary>Main executable file name. Located recursively after extraction.</summary>
    public required string Executable { get; init; }

    public ToolSourceKind Source { get; init; } = ToolSourceKind.GitHubRelease;
    public string Repo { get; init; } = "";

    /// <summary>Asset regexes tried in order. A named group "ver" becomes the version string.</summary>
    public List<string> Assets { get; init; } = [];

    public string Homepage { get; init; } = "";
    public string Notes { get; init; } = "";
    public bool Optional { get; init; }

    /// <summary>How many releases to scan for a matching asset (Real-ESRGAN's newest release has no binaries).</summary>
    public int ReleaseScanDepth { get; init; } = 6;

    /// <summary>Releases known to be broken on Apple Silicon; the newest release not listed here is used.</summary>
    public HashSet<string> ExcludeTags { get; init; } = [];

    /// <summary>PythonSource: the commit the app's run-time patches were tested with (the newest is not taken on purpose).</summary>
    public string Commit { get; init; } = "";
    /// <summary>PythonSource: packages pip installs into the private Python (never torch itself).</summary>
    public string[] PipPackages { get; init; } = [];
    /// <summary>PythonSource: packages installed with --no-deps (their full dependency list is only for training).</summary>
    public string[] PipNoDeps { get; init; } = [];
    /// <summary>PythonSource: modules that must import afterwards.</summary>
    public string[] CheckImports { get; init; } = [];
}

/// <summary>
/// Every external program UpscaleForge uses, and where its newest Apple Silicon build comes from.
/// Versions are never hard-coded: the tool manager reads the latest release each time.
/// </summary>
public static class ToolCatalog
{
    public const string FFmpeg = "ffmpeg";
    public const string RealEsrgan = "realesrgan";
    public const string RealCugan = "realcugan";
    public const string Waifu2x = "waifu2x";
    public const string Python = "python";
    public const string RealSr = "realsr";
    public const string Srmd = "srmd";
    public const string Rife = "rife";
    public const string Cain = "cain";
    public const string Dain = "dain";
    public const string SeedVR2 = "seedvr2";
    public const string FlashVsr = "flashvsr";
    public const string Supir = "supir";

    public static IReadOnlyList<ToolDefinition> All { get; } =
    [
        new()
        {
            Id = FFmpeg, Name = "FFmpeg (Apple Silicon, Martin Riedl)", Category = ToolCategory.Support,
            Folder = "FFmpeg", Executable = "ffmpeg", Source = ToolSourceKind.MartinRiedlFFmpeg,
            Homepage = "https://ffmpeg.martin-riedl.de",
            Notes = "Decodes video, encodes ProRes / FFV1 / lossless HEVC, copies audio, subtitles and chapters. Includes ffprobe.",
        },
        new()
        {
            Id = RealEsrgan, Name = "Real-ESRGAN (ncnn-vulkan)", Category = ToolCategory.Engine,
            Folder = "realesrgan-ncnn-vulkan", Executable = "realesrgan-ncnn-vulkan", Repo = "xinntao/Real-ESRGAN",
            Assets = [@"^realesrgan-ncnn-vulkan-(?<ver>\d+)-macos\.zip$"], ReleaseScanDepth = 10,
            Homepage = "https://github.com/xinntao/Real-ESRGAN",
            Notes = "Universal macOS build (Vulkan through MoltenVK). Models: realesr-animevideov3 x2/x3/x4, x4plus, x4plus-anime.",
        },
        new()
        {
            Id = RealCugan, Name = "Real-CUGAN (ncnn-vulkan)", Category = ToolCategory.Engine,
            Folder = "realcugan-ncnn-vulkan", Executable = "realcugan-ncnn-vulkan", Repo = "nihui/realcugan-ncnn-vulkan",
            Assets = [@"^realcugan-ncnn-vulkan-(?<ver>\d+)-macos\.zip$"],
            Homepage = "https://github.com/nihui/realcugan-ncnn-vulkan",
            Notes = "Anime upscaler with denoise levels. Models: se, pro, nose.",
        },
        new()
        {
            Id = Waifu2x, Name = "waifu2x (ncnn-vulkan)", Category = ToolCategory.Engine,
            Folder = "waifu2x-ncnn-vulkan", Executable = "waifu2x-ncnn-vulkan", Repo = "nihui/waifu2x-ncnn-vulkan",
            Assets = [@"^waifu2x-ncnn-vulkan-(?<ver>\d+)-macos\.zip$"],
            Homepage = "https://github.com/nihui/waifu2x-ncnn-vulkan",
            Notes = "Models: cunet, upconv_7 anime, upconv_7 photo.",
        },
        new()
        {
            Id = RealSr, Name = "RealSR (ncnn-vulkan)", Category = ToolCategory.Engine,
            Folder = "realsr-ncnn-vulkan", Executable = "realsr-ncnn-vulkan", Repo = "nihui/realsr-ncnn-vulkan",
            Assets = [@"^realsr-ncnn-vulkan-(?<ver>\d+)-macos\.zip$"],
            Homepage = "https://github.com/nihui/realsr-ncnn-vulkan",
            Notes = "4x upscaler for real-world photos (DF2K, DF2K_JPEG for JPEG artefacts).",
        },
        new()
        {
            Id = Srmd, Name = "SRMD (ncnn-vulkan)", Category = ToolCategory.Engine,
            Folder = "srmd-ncnn-vulkan", Executable = "srmd-ncnn-vulkan", Repo = "nihui/srmd-ncnn-vulkan",
            Assets = [@"^srmd-ncnn-vulkan-(?<ver>\d+)-macos\.zip$"],
            Homepage = "https://github.com/nihui/srmd-ncnn-vulkan",
            Notes = "2x-4x upscaler with 11 denoise levels, for noisy or blurry sources.",
        },
        new()
        {
            Id = Rife, Name = "RIFE (ncnn-vulkan)", Category = ToolCategory.Interpolation,
            Folder = "rife-ncnn-vulkan", Executable = "rife-ncnn-vulkan", Repo = "nihui/rife-ncnn-vulkan",
            Assets = [@"^rife-ncnn-vulkan-(?<ver>\d+)-macos\.zip$"],
            Homepage = "https://github.com/nihui/rife-ncnn-vulkan",
            Notes = "Frame interpolation (2x-4x frame rate). Fast; v4 / v4.6 models allow any multiplier.",
        },
        new()
        {
            Id = Cain, Name = "CAIN (ncnn-vulkan)", Category = ToolCategory.Interpolation, Optional = true,
            Folder = "cain-ncnn-vulkan", Executable = "cain-ncnn-vulkan", Repo = "nihui/cain-ncnn-vulkan",
            Assets = [@"^cain-ncnn-vulkan-(?<ver>\d+)-macos\.zip$"],
            Homepage = "https://github.com/nihui/cain-ncnn-vulkan",
            Notes = "Frame interpolation, 2x only.",
        },
        new()
        {
            // 20220728 crashes (segmentation fault) on Apple GPUs through MoltenVK; 20210210 works.
            Id = Dain, Name = "DAIN (ncnn-vulkan)", Category = ToolCategory.Interpolation, Optional = true,
            Folder = "dain-ncnn-vulkan", Executable = "dain-ncnn-vulkan", Repo = "nihui/dain-ncnn-vulkan",
            Assets = [@"^dain-ncnn-vulkan-(?<ver>\d+)-macos\.zip$"], ExcludeTags = ["20220728"],
            Homepage = "https://github.com/nihui/dain-ncnn-vulkan",
            Notes = "Depth-aware frame interpolation: slow, sometimes cleaner on large motion. Uses the 2021 build (the 2022 one crashes on Apple GPUs).",
        },
        new()
        {
            Id = Python, Name = "Python + PyTorch + spandrel", Category = ToolCategory.Python,
            Folder = "Python", Executable = "python3", Source = ToolSourceKind.PythonTorch,
            Homepage = "https://github.com/chaiNNer-org/spandrel",
            Notes = "Private Python 3.13 (python-build-standalone) with PyTorch on the Apple GPU (MPS) and spandrel, which loads OpenModelDB models. About 1 GB.",
        },
        new()
        {
            Id = SeedVR2, Name = "SeedVR2 (diffusion, PyTorch)", Category = ToolCategory.Diffusion, Optional = true,
            Folder = "SeedVR2", Executable = "inference_cli.py", Source = ToolSourceKind.PythonSource,
            Repo = "numz/ComfyUI-SeedVR2_VideoUpscaler", Commit = "f7362118d67db1045f4374428a0f5c814c7d0b7a",
            PipPackages = ["omegaconf", "diffusers", "peft", "rotary_embedding_torch", "opencv-python-headless", "gguf", "psutil", "tqdm"],
            CheckImports = ["omegaconf", "diffusers", "peft", "rotary_embedding_torch", "cv2", "gguf"],
            Homepage = "https://github.com/numz/ComfyUI-SeedVR2_VideoUpscaler",
            Notes = "ByteDance's one-step diffusion video restorer (Apache-2.0), run in the private Python on the Apple GPU. " +
                    "Very slow but the most detailed result. Models (3B: 7.3 GB, 7B: 17 GB) download on first use.",
        },
        new()
        {
            Id = FlashVsr, Name = "FlashVSR+ (diffusion, PyTorch)", Category = ToolCategory.Diffusion, Optional = true,
            Folder = "FlashVSR", Executable = "run_stream.py", Source = ToolSourceKind.PythonSource,
            Repo = "OpenImagingLab/FlashVSR_Plus", Commit = "b515ffc6dba57fdc9ad84c66cadd87d05f27590a",
            PipPackages = ["einops", "imageio", "imageio-ffmpeg", "opencv-python-headless", "safetensors", "tqdm"],
            CheckImports = ["imageio", "imageio_ffmpeg", "cv2", "einops"],
            Homepage = "https://github.com/OpenImagingLab/FlashVSR_Plus",
            Notes = "Streaming diffusion video upscaler (Apache-2.0). Its sparse-attention kernels are CUDA-only, so on a Mac it " +
                    "uses PyTorch attention: practical up to about 720p output. Models (7 GB each) download on first use.",
        },
        new()
        {
            Id = Supir, Name = "SUPIR (diffusion, PyTorch)", Category = ToolCategory.Diffusion, Optional = true,
            Folder = "SUPIR", Executable = "CKPT_PTH.py", Source = ToolSourceKind.PythonSource,
            Repo = "Fanghua-Yu/SUPIR", Commit = "bda91af2000042f8bedfec8897d92917e67c1d88",
            PipPackages = ["open_clip_torch", "pytorch_lightning", "kornia", "scipy", "torchsde", "torchdiffeq", "transformers", "omegaconf"],
            PipNoDeps = ["k-diffusion"],
            CheckImports = ["open_clip", "pytorch_lightning", "kornia", "scipy", "torchsde", "transformers", "omegaconf"],
            Homepage = "https://github.com/Fanghua-Yu/SUPIR",
            Notes = "SDXL-based photo restoration for images. NON-COMMERCIAL licence (SupPixel): personal use only, not for images " +
                    "that are sold or used to train models. Models (SDXL 6.9 GB + SUPIR 2.7 GB) download on first use.",
        },
    ];

    public static ToolDefinition Get(string id) => All.First(t => t.Id == id);
}
