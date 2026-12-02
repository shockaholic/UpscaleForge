namespace UpscaleForge.Core.Tools;

public enum ToolCategory { Support, Engine, Interpolation, Python }

public enum ToolSourceKind
{
    /// <summary>Asset from a GitHub release, chosen by regex.</summary>
    GitHubRelease,
    /// <summary>macOS arm64 FFmpeg + ffprobe from ffmpeg.martin-riedl.de (newest release build).</summary>
    MartinRiedlFFmpeg,
    /// <summary>python-build-standalone CPython with PyTorch + spandrel from PyPI.</summary>
    PythonTorch,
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
    ];

    public static ToolDefinition Get(string id) => All.First(t => t.Id == id);
}
