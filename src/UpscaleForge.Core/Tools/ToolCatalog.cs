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

    static bool Win => OperatingSystem.IsWindows();
    /// <summary>Windows on Arm (RTX Spark, Snapdragon): native ARM64 FFmpeg and Python; the ncnn engines are x64 builds
    /// that run under Windows' x64 emulation and reach the GPU through the driver's ARM64EC Vulkan loader.</summary>
    static bool WinArm => Win && Hardware.SystemHardware.IsArm64;

    /// <summary>Executable file name on this platform (".exe" on Windows).</summary>
    public static string Exe(string name) => Win ? name + ".exe" : name;

    /// <summary>nihui-style ncnn release asset: "&lt;name&gt;-ncnn-vulkan-20220728-macos.zip" / "...-windows.zip".</summary>
    static string Ncnn(string name) => $@"^{name}-ncnn-vulkan-(?<ver>\d+)-{(Win ? "windows" : "macos")}\.zip$";

    static readonly ToolDefinition FFmpegMac = new()
    {
        Id = FFmpeg, Name = "FFmpeg (Apple Silicon, Martin Riedl)", Category = ToolCategory.Support,
        Folder = "FFmpeg", Executable = "ffmpeg", Source = ToolSourceKind.MartinRiedlFFmpeg,
        Homepage = "https://ffmpeg.martin-riedl.de",
        Notes = "Decodes video, encodes ProRes / FFV1 / lossless HEVC, copies audio, subtitles and chapters. Includes ffprobe.",
    };

    /// <summary>BtbN's static win64 / winarm64 GPL build of the newest FFmpeg release (rebuilt daily under the "latest" tag).</summary>
    static readonly ToolDefinition FFmpegWindows = new()
    {
        Id = FFmpeg, Name = WinArm ? "FFmpeg (Windows ARM64, BtbN)" : "FFmpeg (Windows x64, BtbN)", Category = ToolCategory.Support,
        Folder = "FFmpeg", Executable = "ffmpeg.exe", Repo = "BtbN/FFmpeg-Builds",
        Assets = [$@"^ffmpeg-n(?<ver>\d+\.\d+(\.\d+)?)-latest-{(WinArm ? "winarm64" : "win64")}-gpl-\d+\.\d+\.zip$"], ReleaseScanDepth = 3,
        Homepage = "https://github.com/BtbN/FFmpeg-Builds",
        Notes = "Decodes video, encodes ProRes / FFV1 / lossless HEVC, copies audio, subtitles and chapters. Includes ffprobe.",
    };

    public static IReadOnlyList<ToolDefinition> All { get; } =
    [
        Win ? FFmpegWindows : FFmpegMac,
        new()
        {
            Id = RealEsrgan, Name = "Real-ESRGAN (ncnn-vulkan)", Category = ToolCategory.Engine,
            Folder = "realesrgan-ncnn-vulkan", Executable = Exe("realesrgan-ncnn-vulkan"), Repo = "xinntao/Real-ESRGAN",
            Assets = [Ncnn("realesrgan")], ReleaseScanDepth = 10,
            Homepage = "https://github.com/xinntao/Real-ESRGAN",
            Notes = (WinArm ? "Windows x64 build, run by Windows on Arm's x64 emulation (the GPU work is native). " : Win ? "Windows build (Vulkan: NVIDIA, AMD or Intel GPUs). " : "Universal macOS build (Vulkan through MoltenVK). ") + "Models: realesr-animevideov3 x2/x3/x4, x4plus, x4plus-anime.",
        },
        new()
        {
            Id = RealCugan, Name = "Real-CUGAN (ncnn-vulkan)", Category = ToolCategory.Engine,
            Folder = "realcugan-ncnn-vulkan", Executable = Exe("realcugan-ncnn-vulkan"), Repo = "nihui/realcugan-ncnn-vulkan",
            Assets = [Ncnn("realcugan")],
            Homepage = "https://github.com/nihui/realcugan-ncnn-vulkan",
            Notes = "Anime upscaler with denoise levels. Models: se, pro, nose.",
        },
        new()
        {
            Id = Waifu2x, Name = "waifu2x (ncnn-vulkan)", Category = ToolCategory.Engine,
            Folder = "waifu2x-ncnn-vulkan", Executable = Exe("waifu2x-ncnn-vulkan"), Repo = "nihui/waifu2x-ncnn-vulkan",
            Assets = [Ncnn("waifu2x")],
            Homepage = "https://github.com/nihui/waifu2x-ncnn-vulkan",
            Notes = "Models: cunet, upconv_7 anime, upconv_7 photo.",
        },
        new()
        {
            Id = RealSr, Name = "RealSR (ncnn-vulkan)", Category = ToolCategory.Engine,
            Folder = "realsr-ncnn-vulkan", Executable = Exe("realsr-ncnn-vulkan"), Repo = "nihui/realsr-ncnn-vulkan",
            Assets = [Ncnn("realsr")],
            Homepage = "https://github.com/nihui/realsr-ncnn-vulkan",
            Notes = "4x upscaler for real-world photos (DF2K, DF2K_JPEG for JPEG artefacts).",
        },
        new()
        {
            Id = Srmd, Name = "SRMD (ncnn-vulkan)", Category = ToolCategory.Engine,
            Folder = "srmd-ncnn-vulkan", Executable = Exe("srmd-ncnn-vulkan"), Repo = "nihui/srmd-ncnn-vulkan",
            Assets = [Ncnn("srmd")],
            Homepage = "https://github.com/nihui/srmd-ncnn-vulkan",
            Notes = "2x-4x upscaler with 11 denoise levels, for noisy or blurry sources.",
        },
        new()
        {
            Id = Rife, Name = "RIFE (ncnn-vulkan)", Category = ToolCategory.Interpolation,
            Folder = "rife-ncnn-vulkan", Executable = Exe("rife-ncnn-vulkan"), Repo = "nihui/rife-ncnn-vulkan",
            Assets = [Ncnn("rife")],
            Homepage = "https://github.com/nihui/rife-ncnn-vulkan",
            Notes = "Frame interpolation (2x-4x frame rate). Fast; v4 / v4.6 models allow any multiplier.",
        },
        new()
        {
            Id = Cain, Name = "CAIN (ncnn-vulkan)", Category = ToolCategory.Interpolation, Optional = true,
            Folder = "cain-ncnn-vulkan", Executable = Exe("cain-ncnn-vulkan"), Repo = "nihui/cain-ncnn-vulkan",
            Assets = [Ncnn("cain")],
            Homepage = "https://github.com/nihui/cain-ncnn-vulkan",
            Notes = "Frame interpolation, 2x only.",
        },
        new()
        {
            // 20220728 crashes on Apple GPUs (MoltenVK) and on Windows (RTX 5090 and Radeon iGPU, access violation); 20210210 works.
            Id = Dain, Name = "DAIN (ncnn-vulkan)", Category = ToolCategory.Interpolation, Optional = true,
            Folder = "dain-ncnn-vulkan", Executable = Exe("dain-ncnn-vulkan"), Repo = "nihui/dain-ncnn-vulkan",
            Assets = [Ncnn("dain")], ExcludeTags = ["20220728"],
            Homepage = "https://github.com/nihui/dain-ncnn-vulkan",
            Notes = "Depth-aware frame interpolation: slow, sometimes cleaner on large motion. Uses the 2021 build (the 2022 one crashes on Apple GPUs and on Windows).",
        },
        new()
        {
            Id = Python, Name = "Python + PyTorch + spandrel", Category = ToolCategory.Python,
            Folder = "Python", Executable = Win ? "python.exe" : "python3", Source = ToolSourceKind.PythonTorch,
            Homepage = "https://github.com/chaiNNer-org/spandrel",
            Notes = "Private Python 3.13 (python-build-standalone) with PyTorch " + (WinArm ? "(NVIDIA's CUDA build for Windows on Arm, CPU otherwise)" : Win ? "(CUDA build for NVIDIA GPUs, CPU otherwise)" : "on the Apple GPU (MPS)") + " and spandrel, which loads OpenModelDB models. " + (Win ? "About 3-5 GB." : "About 1 GB."),
        },
        new()
        {
            Id = SeedVR2, Name = "SeedVR2 (diffusion, PyTorch)", Category = ToolCategory.Diffusion, Optional = true,
            Folder = "SeedVR2", Executable = "inference_cli.py", Source = ToolSourceKind.PythonSource,
            Repo = "numz/ComfyUI-SeedVR2_VideoUpscaler", Commit = "f7362118d67db1045f4374428a0f5c814c7d0b7a",
            PipPackages = ["omegaconf", "diffusers", "peft", "rotary_embedding_torch", "opencv-python-headless", "gguf", "psutil", "tqdm"],
            CheckImports = ["omegaconf", "diffusers", "peft", "rotary_embedding_torch", "cv2", "gguf"],
            Homepage = "https://github.com/numz/ComfyUI-SeedVR2_VideoUpscaler",
            Notes = "ByteDance's one-step diffusion video restorer (Apache-2.0), run in the private Python on the GPU. " +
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
            Notes = "Streaming diffusion video upscaler (Apache-2.0). Uses PyTorch attention (the upstream sparse-attention kernels are not " +
                    "installed): practical up to about 720p-1080p output. Models (7 GB each) download on first use.",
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
