using System.Globalization;
using UpscaleForge.Core.Processes;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.Core.Pipeline;

/// <summary>How a fixed output size is filled when its shape differs from the source's.</summary>
public enum ResizeFit { Fit, Crop, Pad, Stretch }

public sealed record ResolutionOption(string Id, string Label, int Width = 0, int Height = 0, double Factor = 0)
{
    public bool IsBox => Width > 0 || Id == OutputResolution.Custom;
    public override string ToString() => Label;
}

/// <summary>
/// The final size of a job. The engine still runs at one of its own scales (the smallest that reaches the size, see
/// <see cref="Engines.EngineCatalog.PickScale"/>); FFmpeg then resizes with Lanczos.
///   factor sizes (Original, 2x, 4x) multiply the stored size and keep the pixel aspect;
///   fixed sizes (720p, 1080p, custom...) are display sizes with square pixels, filled per <see cref="ResizeFit"/>.
/// </summary>
public sealed record ResizePlan(int Width, int Height, int ScaledWidth, int ScaledHeight, bool SquarePixels, ResizeFit Fit)
{
    /// <summary>Engine factor needed so FFmpeg only shrinks: the larger of the two axis ratios.</summary>
    public double NeededScale(int srcW, int srcH) =>
        Math.Max(ScaledWidth / (double)Math.Max(1, srcW), ScaledHeight / (double)Math.Max(1, srcH));

    /// <summary>The FFmpeg filters turning <paramref name="inW"/> x <paramref name="inH"/> frames into this size; null when they already are.</summary>
    public string? Filter(int inW, int inH)
    {
        if (inW == ScaledWidth && inH == ScaledHeight && Width == ScaledWidth && Height == ScaledHeight) return null;
        var f = $"scale={ScaledWidth}:{ScaledHeight}:flags=lanczos+accurate_rnd+full_chroma_int";
        if (Fit == ResizeFit.Crop && (ScaledWidth != Width || ScaledHeight != Height))
            f += $",crop={Width}:{Height}:{(ScaledWidth - Width) / 2}:{(ScaledHeight - Height) / 2}";
        if (Fit == ResizeFit.Pad && (ScaledWidth != Width || ScaledHeight != Height))
            f += $",pad={Width}:{Height}:{(Width - ScaledWidth) / 2 / 2 * 2}:{(Height - ScaledHeight) / 2 / 2 * 2}:black";
        return f;
    }

    /// <summary>File name tag, e.g. "1920x1080".</summary>
    public string Tag => $"{Width}x{Height}";

    public string Describe => $"{Width}x{Height}" + (SquarePixels ? Fit switch
    {
        ResizeFit.Crop => " (cropped to fill)",
        ResizeFit.Pad => " (padded with black)",
        ResizeFit.Stretch => " (stretched)",
        _ => "",
    } : "");
}

public static class OutputResolution
{
    public const string Model = "model", Original = "original", Custom = "custom";

    public static IReadOnlyList<ResolutionOption> Options { get; } =
    [
        new(Model, "Engine scale (no resize)"),
        new(Original, "Original", Factor: 1),
        new("2x", "2x upscale", Factor: 2),
        new("4x", "4x upscale", Factor: 4),
        new("640x480", "640×480 (SD NTSC)", 640, 480),
        new("768x576", "768×576 (SD PAL)", 768, 576),
        new("1280x720", "1280×720 (HD)", 1280, 720),
        new("1920x1080", "1920×1080 (FHD)", 1920, 1080),
        new("2560x1440", "2560×1440 (QHD)", 2560, 1440),
        new("3840x2160", "3840×2160 (4K)", 3840, 2160),
        new("7680x4320", "7680×4320 (8K)", 7680, 4320),
        new(Custom, "Custom resolution"),
    ];

    public static ResolutionOption Get(string id) => Options.FirstOrDefault(o => o.Id == id) ?? Options[0];

    public static IReadOnlyList<(ResizeFit Fit, string Label)> Fits { get; } =
    [
        (ResizeFit.Fit, "Fit inside (keep aspect ratio)"),
        (ResizeFit.Crop, "Crop to fill"),
        (ResizeFit.Pad, "Pad with black bars"),
        (ResizeFit.Stretch, "Stretch"),
    ];

    static int Even(double v) => Math.Max(2, (int)Math.Round(v / 2, MidpointRounding.AwayFromZero) * 2);

    /// <summary>The final size for a <paramref name="w"/> x <paramref name="h"/> source with pixel aspect <paramref name="sar"/>; null = keep the engine's size.</summary>
    public static ResizePlan? Plan(OutputSettings o, int w, int h, double sar)
    {
        if (w <= 0 || h <= 0) return null;
        var opt = Get(o.Resolution);
        if (opt.Id == Model) return null;
        if (opt.Factor > 0)
        {
            int fw = Even(w * opt.Factor), fh = Even(h * opt.Factor);
            return new ResizePlan(fw, fh, fw, fh, false, ResizeFit.Stretch);
        }

        int bw = opt.Id == Custom ? o.CustomWidth : opt.Width, bh = opt.Id == Custom ? o.CustomHeight : opt.Height;
        if (bw <= 0 && bh <= 0) return null;
        double da = w * (sar > 0 ? sar : 1) / h;      // display aspect of the source
        var fit = o.Fit;
        if (bw <= 0) { bw = Even(bh * da); fit = ResizeFit.Stretch; }
        else if (bh <= 0) { bh = Even(bw / da); fit = ResizeFit.Stretch; }
        bw = Even(bw); bh = Even(bh);
        bool wider = da > bw / (double)bh;
        switch (fit)
        {
            case ResizeFit.Fit:
            {
                var (sw, sh) = wider ? (bw, Math.Min(bh, Even(bw / da))) : (Math.Min(bw, Even(bh * da)), bh);
                return new ResizePlan(sw, sh, sw, sh, true, fit);
            }
            case ResizeFit.Pad:
            {
                var (sw, sh) = wider ? (bw, Math.Min(bh, Even(bw / da))) : (Math.Min(bw, Even(bh * da)), bh);
                return new ResizePlan(bw, bh, sw, sh, true, fit);
            }
            case ResizeFit.Crop:
            {
                var (sw, sh) = wider ? (Math.Max(bw, Even(bh * da)), bh) : (bw, Math.Max(bh, Even(bw / da)));
                return new ResizePlan(bw, bh, sw, sh, true, fit);
            }
            default:
                return new ResizePlan(bw, bh, bw, bh, true, ResizeFit.Stretch);
        }
    }

    /// <summary>Resizes a finished image in place (same format) when the plan asks for another size.</summary>
    public static async Task ResizeImageAsync(string path, ResizePlan plan, Action<string> log, CancellationToken ct)
    {
        var info = await Media.MediaProbe.ProbeAsync(path, ct);
        var filter = plan.Filter(info.Width, info.Height);
        if (filter is null) return;
        if (plan.Fit == ResizeFit.Pad && TorchImageUpscaler.HasAlpha(info.PixFmt)) filter = filter.Replace(":black", ":black@0");
        if (plan.SquarePixels) filter += ",setsar=1";
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var tmp = path + ".resize" + ext;
        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error", "-i", path, "-vf", filter, "-frames:v", "1" };
        args.AddRange(ext switch
        {
            ".jpg" or ".jpeg" => ["-c:v", "mjpeg", "-q:v", "2", "-pix_fmt", "yuvj444p"],
            ".webp" => ["-c:v", "libwebp", "-lossless", "1", "-compression_level", "4"],
            _ => ["-c:v", "png"],
        });
        args.AddRange(["-update", "1", "-y", tmp]);
        var spec = new ProcessSpec { FileName = ToolManager.Require(ToolCatalog.FFmpeg), Args = args };
        log($"Resizing {info.Width}x{info.Height} -> {plan.Describe}: {spec.CommandLine}");
        try
        {
            await Upscaler.RunToolAsync(spec, "FFmpeg (resize)", log, ct);
            File.Move(tmp, path, true);
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    public static string Format(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
}
