using System.Globalization;
using UpscaleForge.Core.Media;

namespace UpscaleForge.Core.Pipeline;

/// <summary>What happens to interlaced or telecined video before it is upscaled.</summary>
public enum FieldMode { Auto, Off, Deinterlace, DeinterlaceDouble, InverseTelecine }

/// <summary>The field handling a job uses: the resolved mode, the field order and the FFmpeg filter (null = none).</summary>
public sealed record FieldPlan(FieldMode Mode, bool TopFieldFirst, string? Filter, string Describe)
{
    public static readonly FieldPlan None = new(FieldMode.Off, true, null, "");
}

/// <summary>
/// Deinterlacing and inverse telecine with FFmpeg's own filters, at the start of the decode, so every engine gets
/// progressive frames:
/// <list type="bullet">
/// <item>Deinterlace: bwdif (motion-adaptive, edge-directed), one frame per frame or one per field (double rate,
/// 50 / 59.94 fps, which keeps the motion of video the way QTGMC does).</item>
/// <item>Inverse telecine: fieldmatch + decimate (FFmpeg's ports of VFM / VDecimate, as in TIVTC): 29.97 -> 23.976 fps.
/// Frames fieldmatch cannot match cleanly are deinterlaced by bwdif.</item>
/// </list>
/// </summary>
public static class FieldProcessing
{
    public static readonly IReadOnlyList<(FieldMode Mode, string Label)> Options =
    [
        (FieldMode.Auto, "Auto (detect)"),
        (FieldMode.Off, "Off (as decoded)"),
        (FieldMode.Deinterlace, "Deinterlace (same frame rate)"),
        (FieldMode.DeinterlaceDouble, "Deinterlace (double rate)"),
        (FieldMode.InverseTelecine, "Inverse telecine (to 23.976)"),
    ];

    public static string Label(FieldMode m) => Options.First(o => o.Mode == m).Label;

    /// <summary>The mode Auto picks for a detected scan type.</summary>
    public static FieldMode Recommend(ScanReport scan, MediaInfo src) => scan.Type switch
    {
        ScanType.Interlaced => FieldMode.DeinterlaceDouble,
        ScanType.Telecined or ScanType.Mixed => CanInverseTelecine(src) ? FieldMode.InverseTelecine : FieldMode.DeinterlaceDouble,
        _ => FieldMode.Off,
    };

    /// <summary>3:2 pulldown only exists at 29.97 / 30 fps.</summary>
    public static bool CanInverseTelecine(MediaInfo src) => Math.Abs(src.Fps - 30000 / 1001.0) < 0.05 || Math.Abs(src.Fps - 30) < 0.05;

    /// <summary>
    /// The plan for <paramref name="mode"/>. Auto needs the analysis (<paramref name="scan"/>); the explicit modes use
    /// its field order when there is one, else the container's flag (top field first when unflagged).
    /// </summary>
    public static FieldPlan Plan(FieldMode mode, MediaInfo src, ScanReport? scan)
    {
        bool tff = scan?.Type is ScanType.Interlaced or ScanType.Telecined or ScanType.Mixed ? scan.TopFieldFirst : src.FieldOrder is not ("bb" or "bt");
        if (mode == FieldMode.Auto) mode = scan is null ? FieldMode.Off : Recommend(scan, src);
        if (mode == FieldMode.InverseTelecine && !CanInverseTelecine(src))
            throw new InvalidOperationException($"Inverse telecine needs 29.97 or 30 fps video; this source is {src.Fps:0.###} fps. Use Deinterlace instead.");
        string parity = tff ? "tff" : "bff";
        string order = tff ? "top field first" : "bottom field first";
        return mode switch
        {
            FieldMode.Deinterlace => new(mode, tff, $"bwdif=mode=send_frame:parity={parity}:deint=all",
                $"deinterlacing with bwdif ({order}), {src.Fps:0.###} fps"),
            FieldMode.DeinterlaceDouble => new(mode, tff, $"bwdif=mode=send_field:parity={parity}:deint=all",
                $"deinterlacing with bwdif ({order}) to double rate, {src.Fps:0.###} -> {src.Fps * 2:0.###} fps"),
            FieldMode.InverseTelecine => new(mode, tff,
                $"fieldmatch=order={parity}:combmatch=full,bwdif=mode=send_frame:parity={parity}:deint=interlaced,decimate",
                $"inverse telecine with fieldmatch + decimate ({order}), {src.Fps:0.###} -> {src.Fps * 4 / 5:0.###} fps"),
            _ => FieldPlan.None,
        };
    }

    /// <summary>The source as the engines see it after the plan: progressive, at the new frame rate and frame count.</summary>
    public static MediaInfo Apply(MediaInfo src, FieldPlan plan)
    {
        if (plan.Filter is null) return src;
        var (num, den) = plan.Mode switch
        {
            FieldMode.DeinterlaceDouble => (2, 1),
            FieldMode.InverseTelecine => (4, 5),
            _ => (1, 1),
        };
        var m = src.Copy();
        m.FrameRate = MultiplyRate(src.FrameRate, num, den);
        m.Fps = src.Fps * num / den;
        m.FrameCountEstimate = src.Duration > 0 ? (long)Math.Round(src.Duration * m.Fps) : src.FrameCountEstimate * num / den;
        m.FieldOrder = "progressive";
        return m;
    }

    /// <summary>"30000/1001" x 4/5 = "24000/1001" (exact for rational rates).</summary>
    public static string MultiplyRate(string rate, long num, long den)
    {
        var parts = rate.Split('/');
        if (parts.Length == 2 && long.TryParse(parts[0], out var a) && long.TryParse(parts[1], out var b) && b > 0)
        {
            long n = a * num, d = b * den, g = Gcd(n, d);
            return $"{n / g}/{d / g}";
        }
        return double.TryParse(rate, NumberStyles.Float, CultureInfo.InvariantCulture, out var r)
            ? (r * num / den).ToString("0.######", CultureInfo.InvariantCulture) : rate;
    }

    static long Gcd(long a, long b) { while (b != 0) (a, b) = (b, a % b); return Math.Max(1, Math.Abs(a)); }

    /// <summary>Resolves Auto (analysing the file, cached) and logs what will happen.</summary>
    public static async Task<FieldPlan> ResolveAsync(FieldMode mode, MediaInfo src, Action<string> log, CancellationToken ct)
    {
        if (mode == FieldMode.Off) return FieldPlan.None;
        ScanReport? scan = null;
        try { scan = await ScanAnalysis.AnalyzeAsync(src, ct); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log("Scan analysis failed: " + ex.Message); }
        if (scan is not null) log($"Scan type: {scan.Label} ({scan.Detail}).");
        var plan = Plan(mode, src, scan);
        log(plan.Filter is null ? "Fields: none processed." : $"Fields: {plan.Describe}.");
        return plan;
    }
}
