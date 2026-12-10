using UpscaleForge.Core.Processes;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.Core.Engines;

public enum InterpolatorKind { Rife, Cain, Dain }

/// <summary>Frame interpolation (frame-rate multiplication) for videos. Runs after upscaling, per chunk.</summary>
public sealed class InterpolationSettings
{
    public bool Enabled { get; set; }
    public InterpolatorKind Engine { get; set; } = InterpolatorKind.Rife;
    public string Model { get; set; } = "rife-v4.6";
    /// <summary>Output frame rate = source rate x this.</summary>
    public int Multiplier { get; set; } = 2;
    /// <summary>Only change the frame rate; no upscaling.</summary>
    public bool SkipUpscale { get; set; }
    /// <summary>"auto" or "cpu" (RIFE only).</summary>
    public string Gpu { get; set; } = "auto";
    /// <summary>Tile size for DAIN (>= 128); 0 = its default.</summary>
    public int TileSize { get; set; }
}

public sealed class InterpolatorInfo
{
    public required InterpolatorKind Kind { get; init; }
    public required string Name { get; init; }
    public required string ToolId { get; init; }
    public required IReadOnlyList<(string Id, string Label)> Models { get; init; }
    public bool SupportsCpu { get; init; }
    public string Description { get; init; } = "";
    public override string ToString() => Name;
}

public static class InterpolationCatalog
{
    public static IReadOnlyList<InterpolatorInfo> All { get; } =
    [
        new()
        {
            Kind = InterpolatorKind.Rife, Name = "RIFE", ToolId = ToolCatalog.Rife, SupportsCpu = true,
            Description = "Fast optical-flow interpolation. v4.6 is the best general model and allows 2x-8x; older models are 2x only.",
            Models =
            [
                ("rife-v4.6", "v4.6 (recommended)"), ("rife-v4", "v4"), ("rife-anime", "anime (2x)"), ("rife-v3.1", "v3.1 (2x)"),
                ("rife-v2.4", "v2.4 (2x)"), ("rife-v2.3", "v2.3 (2x)"), ("rife-UHD", "UHD (2x)"), ("rife-HD", "HD (2x)"),
            ],
        },
        new()
        {
            Kind = InterpolatorKind.Cain, Name = "CAIN", ToolId = ToolCatalog.Cain,
            Description = "Channel-attention interpolation without optical flow. 2x only.",
            Models = [("cain", "cain (2x)")],
        },
        new()
        {
            Kind = InterpolatorKind.Dain, Name = "DAIN", ToolId = ToolCatalog.Dain,
            Description = "Depth-aware interpolation: much slower than RIFE, sometimes cleaner on large motion.",
            Models = [("best", "best")],
        },
    ];

    public static InterpolatorInfo Get(InterpolatorKind k) => All.First(i => i.Kind == k);

    /// <summary>RIFE v4 and DAIN take any target frame count; the other models only double.</summary>
    public static bool AnyMultiplier(InterpolationSettings s) =>
        s.Engine == InterpolatorKind.Dain || (s.Engine == InterpolatorKind.Rife && s.Model.StartsWith("rife-v4"));

    public static int[] Multipliers(InterpolationSettings s) => AnyMultiplier(s) ? [2, 3, 4, 6, 8] : [2];

    public static void Normalize(InterpolationSettings s)
    {
        var info = Get(s.Engine);
        if (!info.Models.Any(m => m.Id == s.Model)) s.Model = info.Models[0].Id;
        if (!Multipliers(s).Contains(s.Multiplier)) s.Multiplier = 2;
        if (!info.SupportsCpu && s.Gpu == "cpu") s.Gpu = "auto";
    }

    public static string Tag(InterpolationSettings s) => $"{s.Model}-{s.Multiplier}x";

    /// <summary>
    /// Interpolates a folder of frames. The tools place output frame i at source time i * inputCount / outputCount,
    /// so asking for multiplier x inputCount frames puts every output exactly 1/multiplier of a frame apart.
    /// Output files are named 00000001.png, 00000002.png...
    /// </summary>
    public static ProcessSpec BuildCommand(InterpolationSettings s, string inDir, string outDir, int inputCount, bool uhd)
    {
        var info = Get(s.Engine);
        var exe = ToolManager.Require(info.ToolId);
        var dir = Path.GetDirectoryName(exe)!;
        var args = new List<string> { "-i", inDir, "-o", outDir, "-m", Path.Combine(dir, s.Model), "-f", "%08d.png" };
        if (AnyMultiplier(s)) args.AddRange(["-n", (inputCount * s.Multiplier).ToString()]);
        if (s.Engine == InterpolatorKind.Rife && uhd) args.Add("-u");
        if (s.Engine == InterpolatorKind.Dain && s.TileSize >= 128) args.AddRange(["-t", s.TileSize.ToString()]);
        if (s.Gpu == "cpu" && info.SupportsCpu) args.AddRange(["-g", "-1"]);
        else args.AddRange(["-j", EngineCatalog.FolderThreads(Environment.ProcessorCount)]);
        return new ProcessSpec { FileName = exe, Args = args, WorkingDirectory = dir };
    }

    /// <summary>"24000/1001" x 2 = "48000/1001".</summary>
    public static string MultiplyRate(string rate, int multiplier)
    {
        var parts = rate.Split('/');
        if (parts.Length == 2 && long.TryParse(parts[0], out var num)) return $"{num * multiplier}/{parts[1]}";
        if (double.TryParse(rate, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var r))
            return (r * multiplier).ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
        return rate;
    }
}
