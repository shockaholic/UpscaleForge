using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using UpscaleForge.Core.Processes;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.Core.Media;

/// <summary>What the frames of a video are, judged from their content (not only the container's flag).</summary>
public enum ScanType { Unknown, Progressive, Interlaced, Telecined, SoftTelecine, Mixed }

/// <summary>The result of <see cref="ScanAnalysis.AnalyzeAsync"/>.</summary>
public sealed record ScanReport(ScanType Type, bool TopFieldFirst, string Detail)
{
    /// <summary>Rainbows and blended fields, for 25 and 50 fps video (null when not checked).</summary>
    public CleanupFindings? Cleanup { get; init; }
    /// <summary>Frame-to-frame shimmer in still picture, for standard-definition video (null when not checked).</summary>
    public ShimmerFindings? Shimmer { get; init; }

    string Order => TopFieldFirst ? "top field first" : "bottom field first";

    public string Label => Type switch
    {
        ScanType.Progressive => "progressive",
        ScanType.Interlaced => $"interlaced, {Order}",
        ScanType.Telecined => $"telecined (3:2 pulldown), {Order}",
        ScanType.SoftTelecine => "soft telecine (film with pulldown flags)",
        ScanType.Mixed => $"mixed telecined and interlaced, {Order}",
        _ => "scan type unknown",
    };

    /// <summary>One line for the log and the player: the type, the evidence and what to do.</summary>
    public string Advice => Type switch
    {
        ScanType.Interlaced => "deinterlace it (Auto deinterlaces to the field rate, like QTGMC)",
        ScanType.Telecined => "inverse telecine restores the original film frames",
        ScanType.Mixed => "inverse telecine for the film parts; leftover combed frames are deinterlaced",
        ScanType.SoftTelecine => "nothing to do: FFmpeg already decodes the original film frames",
        _ => "nothing to do",
    };
}

/// <summary>One frame as FFmpeg's idet filter saw it: a field repeated from the previous frame, and the frame's own verdict.</summary>
public readonly record struct FieldSample(char Repeat, char Single)
{
    public bool Repeated => Repeat is 't' or 'b';
    public bool Interlaced => Single is 't' or 'b';
}

/// <summary>
/// Detects progressive, interlaced and telecined video with FFmpeg's idet filter on a few sections of the file.
/// <list type="bullet">
/// <item>Telecine (3:2 pulldown) repeats a field on 2 of every 5 frames, in a pattern that repeats every 5 frames.</item>
/// <item>Interlaced video shows combing on most moving frames, almost all with one field order. idet's per-frame verdict
/// is noisy on fine detail; progressive video that fools it gets both field orders about equally, so a dominant
/// order is required.</item>
/// <item>idet misses repeated fields under film grain, so 29.97 / 30 fps sections are also checked field by field: in
/// telecined film each field parity has one near-copy of the previous same-parity field in every 5 frames, always on the
/// same beat (<see cref="FilmCadence"/>). Interlaced video has no such beat.</item>
/// <item>Soft telecine (DVD film with repeat-field flags) is recognised from the frame rates: FFmpeg decodes the film
/// frames as they are.</item>
/// </list>
/// Results are cached per file (path, size, date).
/// </summary>
public static class ScanAnalysis
{
    enum Section { Static, Progressive, Interlaced, Telecined }

    const int SectionFrames = 400;
    const int Version = 4;
    /// <summary>Size of each field in the cadence check (whole field, averaged down: grain mostly cancels out).</summary>
    public const int CadenceW = 180, CadenceH = 120;

    sealed class Cached
    {
        public int Version { get; set; }
        public ScanType Type { get; set; }
        public bool TopFieldFirst { get; set; }
        public string Detail { get; set; } = "";
        public double? RainbowShare { get; set; }
        public double? BlendShare { get; set; }
        public double? ShimmerLevel { get; set; }
        public double? StillShare { get; set; }
    }

    public static async Task<ScanReport> AnalyzeAsync(MediaInfo m, CancellationToken ct = default)
    {
        var cache = CachePath(m.Path);
        if (cache is not null && Json.Load<Cached>(cache) is { Version: Version } c)
            return new(c.Type, c.TopFieldFirst, c.Detail)
            {
                Cleanup = c.RainbowShare is { } r ? new(r, c.BlendShare ?? 0) : null,
                Shimmer = c.ShimmerLevel is { } s ? new(s, c.StillShare ?? 0) : null,
            };
        var report = await RunAsync(m, ct);
        if (cache is not null)
            try
            {
                Json.Save(cache, new Cached { Version = Version, Type = report.Type, TopFieldFirst = report.TopFieldFirst, Detail = report.Detail,
                    RainbowShare = report.Cleanup?.RainbowShare, BlendShare = report.Cleanup?.BlendShare,
                    ShimmerLevel = report.Shimmer?.Level, StillShare = report.Shimmer?.StillShare });
            }
            catch { }
        return report;
    }

    static async Task<ScanReport> RunAsync(MediaInfo m, CancellationToken ct)
    {
        var ffmpeg = ToolManager.Require(ToolCatalog.FFmpeg);
        var report = await ScanTypeAsync(ffmpeg, m, ct);
        if (CleanupScan.Applies(m, report)) report = report with { Cleanup = await CleanupScan.RunAsync(ffmpeg, m, report, ct) };
        if (ShimmerScan.Applies(m)) report = report with { Shimmer = await ShimmerScan.RunAsync(ffmpeg, m, report, ct) };
        return report;
    }

    static async Task<ScanReport> ScanTypeAsync(string ffmpeg, MediaInfo m, CancellationToken ct)
    {
        if (IsSoftTelecine(m)) return new(ScanType.SoftTelecine, FlagTff(m.FieldOrder),
            $"{m.VideoCodec} at {m.RFrameRate} fps with pulldown flags; {m.Fps:0.###} fps of film frames");
        var sections = new List<IReadOnlyList<FieldSample>>();
        var cadence = new List<bool>();
        bool ntscRate = Math.Abs(m.Fps - 30000 / 1001.0) < 0.05 || Math.Abs(m.Fps - 30) < 0.05;
        foreach (var start in SectionStarts(m.Duration))
        {
            var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error" };
            if (start > 0) args.AddRange(["-ss", start.ToString("0.###", CultureInfo.InvariantCulture)]);
            args.AddRange(["-i", m.Path, "-map", "0:v:0", "-an", "-sn", "-dn",
                "-vf", "idet,metadata=mode=print:file=-", "-frames:v", SectionFrames.ToString(CultureInfo.InvariantCulture), "-f", "null", "-"]);
            var r = await ProcessRunner.CaptureAsync(new() { FileName = ffmpeg, Args = args }, ct, 300_000);
            var samples = ParseIdet(r.Output);
            if (samples.Count == 0) continue;
            sections.Add(samples);
            cadence.Add(ntscRate && FilmCadence(await ReadFieldsAsync(ffmpeg, m.Path, start, ct)));
        }
        return Classify(sections, m.FieldOrder, cadence);
    }

    /// <summary>The section's fields, one after the other, as <see cref="CadenceW"/> x <see cref="CadenceH"/> grey bytes.</summary>
    static async Task<byte[]> ReadFieldsAsync(string ffmpeg, string path, double start, CancellationToken ct)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error" };
        if (start > 0) args.AddRange(["-ss", start.ToString("0.###", CultureInfo.InvariantCulture)]);
        args.AddRange(["-i", path, "-map", "0:v:0", "-an", "-sn", "-dn",
            "-vf", $"separatefields,scale={CadenceW}:{CadenceH}:flags=area,format=gray",
            "-frames:v", (2 * SectionFrames).ToString(CultureInfo.InvariantCulture), "-f", "rawvideo", "-"]);
        var (p, err) = ProcessRunner.StartBinaryReader(new() { FileName = ffmpeg, Args = args }, _ => { });
        using (p)
        {
            using var reg = ct.Register(() => ProcessRunner.Kill(p));
            using var ms = new MemoryStream();
            try { await p.StandardOutput.BaseStream.CopyToAsync(ms, ct); }
            catch (OperationCanceledException) { ProcessRunner.Kill(p); throw; }
            await p.WaitForExitAsync(CancellationToken.None);
            await err;
            return ms.ToArray();
        }
    }

    /// <summary>
    /// True when the fields (alternating parities, <see cref="CadenceW"/> x <see cref="CadenceH"/> grey bytes each) carry
    /// the 3:2 pulldown beat: per parity, the mean difference to the previous same-parity field is measured; in each 5-frame
    /// window that moves, a field clearly quieter than the rest is a repeat. Film puts at least 85% of them on one beat per
    /// parity, with at least 12 such windows; interlaced video scatters them (and grain alone makes none).
    /// </summary>
    public static bool FilmCadence(ReadOnlySpan<byte> fields)
    {
        int size = CadenceW * CadenceH, count = fields.Length / size;
        int clear = 0, onBeat = 0;
        for (int parity = 0; parity < 2; parity++)
        {
            var diffs = new List<double>();
            for (int i = parity + 2; i < count; i += 2)
            {
                var a = fields.Slice(i * size, size);
                var b = fields.Slice((i - 2) * size, size);
                long sum = 0;
                for (int k = 0; k < size; k++) sum += Math.Abs(a[k] - b[k]);
                diffs.Add(sum / (double)size);
            }
            var beats = new int[5];
            for (int w = 0; w + 5 <= diffs.Count; w += 5)
            {
                int min = w;
                for (int k = w + 1; k < w + 5; k++) if (diffs[k] < diffs[min]) min = k;
                double second = double.MaxValue;
                for (int k = w; k < w + 5; k++) if (k != min) second = Math.Min(second, diffs[k]);
                if (second >= 1.0 && second > 2.0 * diffs[min]) { beats[min - w]++; clear++; }
            }
            onBeat += beats.Max();
        }
        return clear >= 12 && onBeat >= 0.85 * clear;
    }

    /// <summary>Whole file when it is short; otherwise five sections at 10, 30, 50, 70 and 90%.</summary>
    public static IEnumerable<double> SectionStarts(double duration) =>
        duration <= 60 ? [0] : new[] { 0.1, 0.3, 0.5, 0.7, 0.9 }.Select(f => Math.Round(duration * f, 3));

    /// <summary>Soft telecine: MPEG-2 whose field rate is 29.97 while its frames average 23.976 (repeat-field flags).</summary>
    public static bool IsSoftTelecine(MediaInfo m) =>
        m.VideoCodec is "mpeg2video" or "mpeg1video"
        && MediaProbe.Rate(m.RFrameRate) is { } r && Math.Abs(r - 30000 / 1001.0) < 0.01
        && Math.Abs(m.Fps - 24000 / 1001.0) < 0.05;

    /// <summary>The per-frame lines of "idet,metadata=mode=print".</summary>
    public static List<FieldSample> ParseIdet(string text)
    {
        var list = new List<FieldSample>();
        char repeat = '?';
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("lavfi.idet.repeated.current_frame="))
                repeat = line[(line.IndexOf('=') + 1)..] switch { "top" => 't', "bottom" => 'b', _ => 'n' };
            else if (line.StartsWith("lavfi.idet.single.current_frame="))
            {
                var v = line[(line.IndexOf('=') + 1)..];
                char single = v switch { "tff" => 't', "bff" => 'b', "progressive" => 'p', _ => 'u' };
                list.Add(new FieldSample(repeat == '?' ? 'n' : repeat, single));
                repeat = '?';
            }
        }
        return list;
    }

    static Section ClassifySection(IReadOnlyList<FieldSample> f, bool filmCadence)
    {
        int n = f.Count;
        if (n < 15) return Section.Static;
        double repeated = f.Count(s => s.Repeated) / (double)n;
        if (repeated > 0.8) return Section.Static;   // nothing moves: every field equals the last one
        if (filmCadence) return Section.Telecined;
        int pairs = 0, same = 0;
        for (int i = 0; i + 5 < n; i++) { pairs++; if (f[i].Repeated == f[i + 5].Repeated) same++; }
        if (repeated is >= 0.15 and <= 0.65 && same >= 0.75 * pairs) return Section.Telecined;
        int tff = f.Count(s => s.Single == 't'), bff = f.Count(s => s.Single == 'b'), prog = f.Count(s => s.Single == 'p');
        int inter = tff + bff;
        if (inter >= 0.2 * n && inter >= 0.5 * (inter + prog) && Math.Max(tff, bff) >= 0.8 * inter) return Section.Interlaced;
        return inter + prog == 0 ? Section.Static : Section.Progressive;
    }

    /// <summary>Combines the sections: telecine and interlacing anywhere count, with the container's flag as the fallback.
    /// <paramref name="filmCadence"/>: per section, whether <see cref="FilmCadence"/> found the pulldown beat.</summary>
    public static ScanReport Classify(IReadOnlyList<IReadOnlyList<FieldSample>> sections, string fieldOrderFlag, IReadOnlyList<bool>? filmCadence = null)
    {
        var kinds = sections.Select((s, i) => ClassifySection(s, filmCadence is not null && i < filmCadence.Count && filmCadence[i])).ToList();
        int tele = kinds.Count(k => k == Section.Telecined), inter = kinds.Count(k => k == Section.Interlaced);
        int prog = kinds.Count(k => k == Section.Progressive), stat = kinds.Count(k => k == Section.Static);
        var combed = sections.Where((s, i) => kinds[i] is Section.Interlaced or Section.Telecined).SelectMany(s => s).ToList();
        int t = combed.Count(s => s.Single == 't'), b = combed.Count(s => s.Single == 'b');
        bool tff = t + b > 0 && Math.Max(t, b) >= 0.7 * (t + b) ? t >= b : FlagTff(fieldOrderFlag);

        var parts = new List<string>();
        if (tele > 0) parts.Add($"{tele} telecined");
        if (inter > 0) parts.Add($"{inter} interlaced");
        if (prog > 0) parts.Add($"{prog} progressive");
        if (stat > 0) parts.Add($"{stat} without motion");
        string detail = kinds.Count == 0 ? "no frames could be read"
            : $"{kinds.Count} section(s) checked: {string.Join(", ", parts)}";
        bool flaggedInterlaced = fieldOrderFlag is "tt" or "bb" or "tb" or "bt";

        if (tele > 0 && inter > 0) return new(ScanType.Mixed, tff, detail);
        if (tele > 0) return new(ScanType.Telecined, tff, detail);
        if (inter > 0) return new(ScanType.Interlaced, tff, detail);
        if (prog > 0) return new(ScanType.Progressive, tff, detail + (flaggedInterlaced ? " (flagged interlaced, but no combing found)" : ""));
        if (flaggedInterlaced) return new(ScanType.Interlaced, tff, detail + "; too little motion to tell, so the interlaced flag is trusted");
        return new(kinds.Count == 0 ? ScanType.Unknown : ScanType.Progressive, tff, detail);
    }

    static bool FlagTff(string fieldOrder) => fieldOrder is not ("bb" or "bt");

    static string? CachePath(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return null;
            var key = $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
            return Path.Combine(AppPaths.Ensure(Path.Combine(AppPaths.DefaultTemp, "scan")), hash + ".json");
        }
        catch { return null; }
    }
}
