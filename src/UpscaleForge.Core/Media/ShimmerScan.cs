using System.Globalization;
using UpscaleForge.Core.Pipeline;
using UpscaleForge.Core.Processes;

namespace UpscaleForge.Core.Media;

/// <summary>
/// How much the still parts of the picture change from one frame to the next (8-bit levels), and how much of the
/// picture was still enough to judge. Noise that changes every frame (MPEG-2 blotches, tape noise) is what the
/// Steady still areas option calms.
/// </summary>
public sealed record ShimmerFindings(double Level, double StillShare)
{
    /// <summary>
    /// Measured by the scan (5 sections of 240 frames, after the field handling Auto picks): DVDs of The Angry Beavers
    /// 0.76-0.88, Dungeons &amp; Dragons 0.79, Tales from the Cryptkeeper (soft telecine) 0.61, Tales from the Darkside 0.60,
    /// The Tick (PAL) 0.55, native NTSC video 0.92, a 480p web release 1.00; digitally made DVDs (Aqua Teen Hunger
    /// Force, Regular Show, Metalocalypse) 0.04-0.13. The limit sits in the gap.
    /// </summary>
    public const double Limit = 0.35;
    /// <summary>With less still picture than this the option has little to do.</summary>
    public const double MinStill = 0.05;

    public bool Steady => Level >= Limit && StillShare >= MinStill;

    public string Summary => Steady
        ? $"noise shimmer in still areas ({Level:0.00} levels a frame)"
        : $"little shimmer in still areas ({Level:0.00} levels a frame)";
}

/// <summary>
/// Measures frame-to-frame shimmer in still picture, for the Steady still areas recommendation. Only standard-definition
/// sources are checked: HD sources that measure high do so from film grain, which is texture to keep.
/// Each section is decoded once, with the scan's own field handling (single rate), grey and area-scaled to 240 lines.
/// A pixel of frame t is still when the 7x7 average of its difference to frame t-2 and to t+2 is under 1.5 levels;
/// the level is the mean difference to frame t+1 over those pixels.
/// </summary>
public static class ShimmerScan
{
    const int SectionFrames = 240, Lines = 240;

    public static bool Applies(MediaInfo m) => m.Height is > 0 and <= 576 && m.Width > 0;

    /// <summary>The decode filter: the plan Auto would use, but one frame per frame (alternate fields would shimmer).</summary>
    public static string? Filter(MediaInfo m, ScanReport scan)
    {
        var plan = FieldProcessing.Plan(FieldMode.Auto, m, scan);
        return plan.Mode == FieldMode.DeinterlaceDouble ? FieldProcessing.Plan(FieldMode.Deinterlace, m, scan).Filter : plan.Filter;
    }

    public static async Task<ShimmerFindings> RunAsync(string ffmpeg, MediaInfo m, ScanReport scan, CancellationToken ct)
    {
        int h = Lines, w = Math.Max(2, (int)Math.Round(m.Width * (double)Lines / m.Height / 2) * 2);
        var filter = Filter(m, scan);
        var meter = new ShimmerMeter(w, h);
        foreach (var start in ScanAnalysis.SectionStarts(m.Duration))
        {
            var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error" };
            if (start > 0) args.AddRange(["-ss", start.ToString("0.###", CultureInfo.InvariantCulture)]);
            args.AddRange(["-i", m.Path, "-map", "0:v:0", "-an", "-sn", "-dn",
                "-vf", (filter is null ? "" : filter + ",") + $"scale={w}:{h}:flags=area,format=gray",
                "-frames:v", SectionFrames.ToString(CultureInfo.InvariantCulture), "-f", "rawvideo", "-pix_fmt", "gray", "-"]);
            var (p, err) = ProcessRunner.StartBinaryReader(new() { FileName = ffmpeg, Args = args }, _ => { });
            using (p)
            {
                using var reg = ct.Register(() => ProcessRunner.Kill(p));
                var stream = p.StandardOutput.BaseStream;
                var bytes = new byte[w * h];
                meter.NewSection();
                try
                {
                    while (await stream.ReadAtLeastAsync(bytes, bytes.Length, false, ct) == bytes.Length)
                    {
                        var y = new float[w * h];
                        for (int i = 0; i < y.Length; i++) y[i] = bytes[i];
                        meter.Add(y);
                    }
                }
                catch (OperationCanceledException) { ProcessRunner.Kill(p); throw; }
                await p.WaitForExitAsync(CancellationToken.None);
                await err;
            }
        }
        return meter.Result;
    }
}

/// <summary>The frame-by-frame part of <see cref="ShimmerScan"/> (grey frames of one size, 8-bit levels).</summary>
public sealed class ShimmerMeter(int w, int h)
{
    const int Reach = 2, Radius = 3;
    const float StillBelow = 1.5f;
    readonly List<float[]> _window = [];
    readonly float[] _diff = new float[w * h], _a = new float[w * h], _b = new float[w * h];
    readonly double[] _integral = new double[(w + 1) * (h + 1)];
    double _sum;
    long _still, _judged;

    public ShimmerFindings Result => new(_still == 0 ? 0 : _sum / _still, _judged == 0 ? 0 : _still / (double)_judged);

    /// <summary>Starts again after a jump in the video.</summary>
    public void NewSection() => _window.Clear();

    public void Add(float[] y)
    {
        _window.Add(y);
        if (_window.Count > 2 * Reach + 1) _window.RemoveAt(0);
        if (_window.Count == 2 * Reach + 1) Judge();
    }

    void Judge()
    {
        int len = w * h;
        var now = _window[Reach];
        AverageDiff(now, _window[0], _a);
        AverageDiff(now, _window[2 * Reach], _b);
        var next = _window[Reach + 1];
        for (int i = 0; i < len; i++)
        {
            if (_a[i] >= StillBelow || _b[i] >= StillBelow) continue;
            _still++;
            _sum += MathF.Abs(next[i] - now[i]);
        }
        _judged += len;
    }

    /// <summary>|x - y| averaged over a (2 Radius + 1) square (clipped at the edges).</summary>
    void AverageDiff(float[] x, float[] y, float[] dst)
    {
        for (int i = 0; i < _diff.Length; i++) _diff[i] = MathF.Abs(x[i] - y[i]);
        int W = w + 1;
        for (int r = 0; r < h; r++)
        {
            double row = 0;
            for (int c = 0; c < w; c++)
            {
                row += _diff[r * w + c];
                _integral[(r + 1) * W + c + 1] = _integral[r * W + c + 1] + row;
            }
        }
        for (int r = 0; r < h; r++)
        {
            int r0 = Math.Max(0, r - Radius), r1 = Math.Min(h, r + Radius + 1);
            for (int c = 0; c < w; c++)
            {
                int c0 = Math.Max(0, c - Radius), c1 = Math.Min(w, c + Radius + 1);
                double s = _integral[r1 * W + c1] - _integral[r0 * W + c1] - _integral[r1 * W + c0] + _integral[r0 * W + c0];
                dst[r * w + c] = (float)(s / ((r1 - r0) * (c1 - c0)));
            }
        }
    }
}
