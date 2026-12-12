using System.Globalization;
using UpscaleForge.Core.Pipeline;
using UpscaleForge.Core.Processes;

namespace UpscaleForge.Core.Media;

/// <summary>
/// What the clean-up scan found: the share of still, coloured picture whose colour reverses like a rainbow, and the share
/// of moving frames with a blended field. Both filters only work on 25 fps (PAL) video.
/// </summary>
public sealed record CleanupFindings(double RainbowShare, double BlendShare)
{
    /// <summary>
    /// Measured on discs with a known answer: The Tick's PAL episodes with rainbows 0.4-2.7 per 1000, the one with hardly
    /// any shimmer 0.18, a native PAL drama 0.07. A false alarm costs little: the filter only evens out still colour.
    /// </summary>
    public const double RainbowLimit = 0.00035;
    /// <summary>
    /// The Tick's blended PAL episodes 14-65% of moving frames; native PAL drama and native NTSC video (dim, soft and
    /// slow, the hardest case) 0%.
    /// </summary>
    public const double BlendLimit = 0.05;

    public bool Rainbows => RainbowShare >= RainbowLimit;
    public bool Blends => BlendShare >= BlendLimit;
    public bool Any => Rainbows || Blends;

    /// <summary>For the player and the log, e.g. "rainbows found (1.5 per 1000 still pixels), so Remove rainbows is on".</summary>
    public string Summary
    {
        get
        {
            var found = new List<string>();
            if (Rainbows) found.Add($"rainbows ({RainbowShare * 1000:0.0} per 1000 still pixels)");
            if (Blends) found.Add($"blended fields ({BlendShare:P0} of moving frames)");
            return found.Count == 0 ? "no rainbows or blended fields found" : "found " + string.Join(" and ", found);
        }
    }
}

/// <summary>
/// Checks a PAL video for the faults the Remove rainbows and Remove blended frames options fix, on the same sections as
/// <see cref="ScanAnalysis"/>. The fields are decoded once, at half size (the colour planes' own size).
/// <list type="bullet">
/// <item>Rainbows (<see cref="RainbowCounter"/>): on discs made from an NTSC composite master the colour of a still picture
/// reverses every 4 fields and is back after 8.</item>
/// <item>Blends: the blend remover's own score; on converted discs one field of most moving frames is a mix of its
/// neighbours.</item>
/// </list>
/// </summary>
public static class CleanupScan
{
    const int SectionFields = 800;

    /// <summary>
    /// Whether the checks apply: interlaced 25 fps video (both filters), or 50 fps already deinterlaced to one frame per
    /// field (rainbows only).
    /// </summary>
    public static bool Applies(MediaInfo m, ScanReport scan) =>
        Rate(m, 25) && scan.Type is ScanType.Interlaced or ScanType.Mixed or ScanType.Telecined || Rate(m, 50);

    static bool Rate(MediaInfo m, double fps) => Math.Abs(m.Fps - fps) < 0.02;

    public static async Task<CleanupFindings> RunAsync(string ffmpeg, MediaInfo m, ScanReport scan, CancellationToken ct)
    {
        bool fields = Rate(m, 25);
        int w = Math.Max(2, m.Width / 2), h = Math.Max(2, m.Height / 2);
        string split = fields ? $"bwdif=mode=send_field:parity={(scan.TopFieldFirst ? "tff" : "bff")}:deint=all," : "";
        var rainbows = new RainbowCounter(w, h);
        var scorer = new BlendRemover.MixScorer(w, h);
        int moving = 0, mixed = 0;
        foreach (var start in ScanAnalysis.SectionStarts(m.Duration))
        {
            var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error" };
            if (start > 0) args.AddRange(["-ss", start.ToString("0.###", CultureInfo.InvariantCulture)]);
            args.AddRange(["-i", m.Path, "-map", "0:v:0", "-an", "-sn", "-dn",
                // Area scaling of the whole picture to the colour planes' size; the colour planes stay as they are.
                "-vf", $"{split}format=yuv420p,extractplanes=y+u+v[y][u][v];[y]scale={w}:{h}:flags=area[ys];[ys][u][v]mergeplanes=0x001020:yuv444p",
                "-frames:v", SectionFields.ToString(CultureInfo.InvariantCulture), "-f", "rawvideo", "-pix_fmt", "yuv444p", "-"]);
            var (p, err) = ProcessRunner.StartBinaryReader(new() { FileName = ffmpeg, Args = args }, _ => { });
            using (p)
            {
                using var reg = ct.Register(() => ProcessRunner.Kill(p));
                var stream = p.StandardOutput.BaseStream;
                var bytes = new byte[w * h * 3];
                var luma = new List<float[]>(3);
                // Blend score per field; the first and last fields have no neighbour on one side.
                var scores = new List<float?> { null };
                rainbows.NewSection();
                try
                {
                    while (await stream.ReadAtLeastAsync(bytes, bytes.Length, false, ct) == bytes.Length)
                    {
                        var y = new float[w * h];
                        var u = new float[w * h];
                        var v = new float[w * h];
                        for (int i = 0; i < y.Length; i++) (y[i], u[i], v[i]) = (bytes[i], bytes[y.Length + i], bytes[2 * y.Length + i]);
                        rainbows.Add(y, u, v);
                        if (!fields) continue;
                        luma.Add(y);
                        if (luma.Count < 3) continue;
                        scores.Add(scorer.TryScore(luma[0], luma[1], luma[2]));
                        luma.RemoveAt(0);
                    }
                }
                catch (OperationCanceledException) { ProcessRunner.Kill(p); throw; }
                await p.WaitForExitAsync(CancellationToken.None);
                await err;
                // A frame is a pair of fields; it counts as blended when either field is a mix of its neighbours.
                for (int k = 0; 2 * k + 1 < scores.Count; k++)
                {
                    if (scores[2 * k] is not { } a || scores[2 * k + 1] is not { } b) continue;
                    moving++;
                    if (Math.Max(a, b) > 0.5) mixed++;
                }
            }
        }
        return new(rainbows.Share, moving == 0 ? 0 : mixed / (double)moving);
    }
}

/// <summary>
/// Counts rainbow pixels in a run of fields (one picture per field, luma and colour at the same size, 8-bit levels).
/// A pixel counts when the picture is still there over 8 fields before and after, its colour 4 fields before and after
/// differs from now in the same direction by more than 3 levels, and 8 fields away it is back within 1.5 levels.
/// <see cref="Share"/> is the count over all still pixels judged.
/// </summary>
public sealed class RainbowCounter(int w, int h)
{
    const int Step = 4, Every = 3;
    readonly List<(float[] Y, float[] U, float[] V)> _window = [];
    readonly float[] _diff = new float[w * h], _blur = new float[w * h];
    readonly bool[] _still = new bool[w * h];
    readonly double[] _sums = new double[w];
    long _hits, _total;
    int _count;

    public double Share => _total == 0 ? 0 : _hits / (double)_total;

    /// <summary>Starts again after a jump in the video: fields before it are not compared with fields after it.</summary>
    public void NewSection() { _window.Clear(); _count = 0; }

    public void Add(float[] y, float[] u, float[] v)
    {
        _window.Add((y, u, v));
        if (_window.Count > 4 * Step + 1) _window.RemoveAt(0);
        if (_window.Count == 4 * Step + 1 && _count++ % Every == 0) Judge();
    }

    void Judge()
    {
        int len = w * h, t = 2 * Step;
        var now = _window[t];
        Array.Fill(_still, true);
        foreach (var d in new[] { -2 * Step, -Step, Step, 2 * Step })
        {
            var other = _window[t + d].Y;
            for (int i = 0; i < len; i++) _diff[i] = MathF.Abs(now.Y[i] - other[i]);
            Blur(_diff, _blur, 2);
            for (int i = 0; i < len; i++) _still[i] &= _blur[i] < 1.5f;
        }
        int still = 0, hits = 0;
        for (int i = 0; i < len; i++) if (_still[i]) still++;
        if (still < 2000 * len / (360 * 288)) return;    // too little still picture to judge
        var (b4, a4, b8, a8) = (_window[t - Step], _window[t + Step], _window[t - 2 * Step], _window[t + 2 * Step]);
        for (int i = 0; i < len; i++)
        {
            if (!_still[i]) continue;
            if (Reverses(now.U[i], b4.U[i], a4.U[i], b8.U[i], a8.U[i]) || Reverses(now.V[i], b4.V[i], a4.V[i], b8.V[i], a8.V[i])) hits++;
        }
        _hits += hits;
        _total += still;
    }

    static bool Reverses(float now, float before4, float after4, float before8, float after8)
    {
        float a = now - before4, b = now - after4;
        return Math.Sign(a) == Math.Sign(b) && Math.Min(MathF.Abs(a), MathF.Abs(b)) > 3
            && Math.Max(MathF.Abs(now - before8), MathF.Abs(now - after8)) < 1.5f;
    }

    /// <summary>Average over a (2 r + 1) square, mirrored at the edges.</summary>
    void Blur(float[] src, float[] dst, int r)
    {
        Array.Clear(_sums);
        for (int y = -r; y <= r; y++)
        {
            int row = Mirror(y, h) * w;
            for (int x = 0; x < w; x++) _sums[x] += src[row + x];
        }
        double scale = 1.0 / ((2 * r + 1) * (2 * r + 1));
        for (int y = 0; y < h; y++)
        {
            double sum = 0;
            for (int x = -r; x <= r; x++) sum += _sums[Mirror(x, w)];
            for (int x = 0; x < w; x++)
            {
                dst[y * w + x] = (float)(sum * scale);
                sum += _sums[Mirror(x + r + 1, w)] - _sums[Mirror(x - r, w)];
            }
            int add = Mirror(y + r + 1, h) * w, drop = Mirror(y - r, h) * w;
            for (int x = 0; x < w; x++) _sums[x] += src[add + x] - src[drop + x];
        }
    }

    static int Mirror(int i, int n)
    {
        if (n == 1) return 0;
        while (i < 0 || i >= n) i = i < 0 ? -i : 2 * n - 2 - i;
        return i;
    }
}
