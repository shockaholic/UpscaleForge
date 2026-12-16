using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using UpscaleForge.Core.Processes;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.Core.Media;

/// <summary>What the frames of a video are, judged from their content (not only the container's flag).</summary>
public enum ScanType { Unknown, Progressive, Interlaced, Telecined, SoftTelecine, Mixed }

/// <summary>How the show was made, as far as its motion tells.</summary>
public enum SourceKind { Unknown, Film, Tape, Mixed, ProgressiveVideo }

/// <summary>Whole frames repeated on a fixed beat: film (3 + 2, or one frame in five) or half-rate video (2 + 2) stored at a higher frame rate.</summary>
public enum RepeatPattern { None, ThreeTwo, Pairs, OneInFive }

/// <summary>The result of <see cref="ScanAnalysis.AnalyzeAsync"/>.</summary>
public sealed record ScanReport(ScanType Type, bool TopFieldFirst, string Detail)
{
    /// <summary>Rainbows and blended fields, for 25 and 50 fps video (null when not checked).</summary>
    public CleanupFindings? Cleanup { get; init; }
    /// <summary>Frame-to-frame shimmer in still picture, for standard-definition video (null when not checked).</summary>
    public ShimmerFindings? Shimmer { get; init; }

    public SourceKind Source { get; init; }
    /// <summary>0..1: how much of what was checked agrees on <see cref="Source"/> (0 = cannot tell).</summary>
    public double Confidence { get; init; }
    /// <summary>For <see cref="ScanType.Mixed"/>: the part of the moving sections that is film. At least half = treat it as film.</summary>
    public double FilmShare { get; init; } = 1;
    public RepeatPattern Repeats { get; init; }
    /// <summary>Set when the file's frame rate is not the number of frames it holds per second.</summary>
    public string? RateWarning { get; init; }

    /// <summary>Plain words first: what kind of source it is, and how sure that is.</summary>
    public string SourceLabel => Source switch
    {
        SourceKind.Film => "Film or film-style (24 fps)" + Sure,
        SourceKind.Tape => "Videotape or interlaced video" + Sure,
        SourceKind.Mixed => (FilmShare >= 0.5 ? "Mostly film, with some video" : "Mostly videotape, with some film") + $" ({FilmShare:P0} film)",
        SourceKind.ProgressiveVideo => "Progressive video" + Sure,
        _ => "Not sure: film or video",
    };

    string Sure => Confidence >= 0.85 ? "" : Confidence >= 0.6 ? " (likely)" : " (not certain)";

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
        ScanType.Mixed when FilmShare < 0.5 => "deinterlace it to the field rate, so the video parts stay smooth",
        ScanType.Mixed => "inverse telecine for the film parts; leftover combed frames are deinterlaced",
        _ when Repeats == RepeatPattern.ThreeTwo => "frames are repeated 3 + 2 times; removing the repeats restores the film frames",
        _ when Repeats == RepeatPattern.OneInFive => "every fifth frame is a repeat; removing them restores the film frames",
        _ when Repeats == RepeatPattern.Pairs => "every frame is stored twice; removing the repeats halves the work",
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
/// <item>idet misses repeated fields under film grain and calls grain combing, so 29.97 / 30 fps sections are judged field
/// by field: telecined film repeats one field of each parity in every 5 frames, the second two or three frames after the
/// first (<see cref="FilmBeat"/>). Averaging over 8 cycles cancels the grain. Interlaced video has no such beat.</item>
/// <item>Progressive video at 29.97 fps, or 47 and more, is checked for whole repeated frames (<see cref="FindRepeats"/>).</item>
/// <item>Soft telecine (DVD film with repeat-field flags) is recognised from the frame rates: FFmpeg decodes the film
/// frames as they are.</item>
/// </list>
/// Results are cached per file (path, size, date).
/// </summary>
public static class ScanAnalysis
{
    enum Section { Static, Progressive, Interlaced, Telecined, Unclear }

    const int SectionFrames = 400, BeatFrames = 240, BeatSections = 12, BlockFrames = 40;
    const int Version = 9;
    /// <summary>Beat scores: film sections measured 0.1 to 0.85, videotape and progressive video 0.88 to 1.</summary>
    const double FilmBelow = 0.86, VideoAbove = 0.91;
    /// <summary>Without combing, drawings held for a few frames can look like a weak beat (0.38 and up), so it has to be plain.</summary>
    const double UncombedFilmBelow = 0.6, RepeatedFrameBelow = 0.3;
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
        public SourceKind Source { get; set; }
        public double Confidence { get; set; }
        public double FilmShare { get; set; } = 1;
        public RepeatPattern Repeats { get; set; }
        public string? RateWarning { get; set; }
    }

    public static async Task<ScanReport> AnalyzeAsync(MediaInfo m, CancellationToken ct = default)
    {
        var cache = CachePath(m.Path);
        if (cache is not null && Json.Load<Cached>(cache) is { Version: Version } c)
            return new(c.Type, c.TopFieldFirst, c.Detail)
            {
                Cleanup = c.RainbowShare is { } r ? new(r, c.BlendShare ?? 0) : null,
                Shimmer = c.ShimmerLevel is { } s ? new(s, c.StillShare ?? 0) : null,
                Source = c.Source, Confidence = c.Confidence, FilmShare = c.FilmShare, Repeats = c.Repeats, RateWarning = c.RateWarning,
            };
        var report = await RunAsync(m, ct);
        if (cache is not null)
            try
            {
                Json.Save(cache, new Cached { Version = Version, Type = report.Type, TopFieldFirst = report.TopFieldFirst, Detail = report.Detail,
                    RainbowShare = report.Cleanup?.RainbowShare, BlendShare = report.Cleanup?.BlendShare,
                    ShimmerLevel = report.Shimmer?.Level, StillShare = report.Shimmer?.StillShare,
                    Source = report.Source, Confidence = report.Confidence, FilmShare = report.FilmShare, Repeats = report.Repeats, RateWarning = report.RateWarning });
            }
            catch { }
        return report;
    }

    static async Task<ScanReport> RunAsync(MediaInfo m, CancellationToken ct)
    {
        var ffmpeg = ToolManager.Require(ToolCatalog.FFmpeg);
        var report = Judge(await ScanTypeAsync(ffmpeg, m, ct), m);
        if (report.Type != ScanType.SoftTelecine && await MediaProbe.MeasureFpsAsync(m.Path, m.Duration / 2, ct) is { } real
            && m.Fps > 0 && Math.Abs(real / m.Fps - 1) > 0.03 && !CountsFields(report, real / m.Fps) && !PartSoft(report, m, real))
            report = report with { RateWarning = $"the file says {m.Fps:0.###} fps but holds about {real:0.##} frames a second (wrong or variable frame rate)" };
        if (CleanupScan.Applies(m, report)) report = report with { Cleanup = await CleanupScan.RunAsync(ffmpeg, m, report, ct) };
        if (ShimmerScan.Applies(m)) report = report with { Shimmer = await ShimmerScan.RunAsync(ffmpeg, m, report, ct) };
        return report;
    }

    static async Task<ScanReport> ScanTypeAsync(string ffmpeg, MediaInfo m, CancellationToken ct)
    {
        if (IsSoftTelecine(m)) return new(ScanType.SoftTelecine, FlagTff(m.FieldOrder),
            $"{m.VideoCodec} at {m.RFrameRate} fps with pulldown flags; {m.Fps:0.###} fps of film frames");
        var sections = new List<IReadOnlyList<FieldSample>>();
        var beats = new List<double?>();
        bool ntscRate = IsNtscRate(m.Fps);
        // Film and tape can alternate within a show, so at 29.97 more, shorter sections are checked.
        var starts = (ntscRate && m.Duration > 120
            ? Enumerable.Range(0, BeatSections).Select(i => Math.Round(m.Duration * (i + 0.5) / BeatSections, 3)) : SectionStarts(m.Duration)).ToList();
        int frames = ntscRate ? BeatFrames : SectionFrames;
        foreach (var start in starts)
        {
            var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error" };
            if (start > 0) args.AddRange(["-ss", start.ToString("0.###", CultureInfo.InvariantCulture)]);
            args.AddRange(["-i", m.Path, "-map", "0:v:0", "-an", "-sn", "-dn",
                "-vf", "idet,metadata=mode=print:file=-", "-frames:v", frames.ToString(CultureInfo.InvariantCulture), "-f", "null", "-"]);
            var r = await ProcessRunner.CaptureAsync(new() { FileName = ffmpeg, Args = args }, ct, 300_000);
            var samples = ParseIdet(r.Output);
            if (samples.Count == 0) continue;
            sections.Add(samples);
            bool combed = samples.Count(s => s.Interlaced) > 0.05 * samples.Count;
            beats.Add(ntscRate ? SectionBeat(await ReadGreyAsync(ffmpeg, m.Path, start, true, 2 * frames, ct), combed) : null);
        }
        var report = Classify(sections, m.FieldOrder, beats, ntscRate);
        if (report.Type == ScanType.Progressive && (m.Fps > 47 || ntscRate))
        {
            var found = new List<RepeatPattern?>();
            foreach (var start in starts) found.AddRange(FindRepeats(await ReadGreyAsync(ffmpeg, m.Path, start, false, BeatFrames, ct)));
            // At 29.97 only the film beat counts: a 30 fps video whose drawings change every second frame still pans at 30.
            report = report with { Repeats = Agree(found) is var p && (p == RepeatPattern.OneInFive) == ntscRate ? p : RepeatPattern.None };
        }
        return report;
    }

    /// <summary>Interlaced streams can store each field in its own packet, so twice as many is right.</summary>
    static bool CountsFields(ScanReport r, double ratio) =>
        r.Type is (ScanType.Interlaced or ScanType.Telecined or ScanType.Mixed) && Math.Abs(ratio - 2) < 0.1;

    /// <summary>DVD film that switches between real and flagged pulldown holds 24 to 30 frames a second. Decoding at a steady
    /// 29.97 repeats a frame where the flags did, and inverse telecine drops it again.</summary>
    static bool PartSoft(ScanReport r, MediaInfo m, double real) =>
        m.VideoCodec == "mpeg2video" && r.Type is (ScanType.Telecined or ScanType.Mixed) && IsNtscRate(m.Fps) && real is > 23.5 and < 30;

    static bool IsNtscRate(double fps) => Math.Abs(fps - 30000 / 1001.0) < 0.05 || Math.Abs(fps - 30) < 0.05;

    /// <summary>Adds what the scan type says about how the show was made.</summary>
    static ScanReport Judge(ScanReport r, MediaInfo m) => r.Type switch
    {
        ScanType.SoftTelecine => r with { Source = SourceKind.Film, Confidence = 1 },
        ScanType.Telecined => r with { Source = SourceKind.Film },
        ScanType.Interlaced => r with { Source = r.Confidence > 0 ? SourceKind.Tape : SourceKind.Unknown },
        ScanType.Mixed => r with { Source = SourceKind.Mixed },
        ScanType.Progressive when r.Confidence == 0 => r,
        ScanType.Progressive when r.Repeats is RepeatPattern.ThreeTwo or RepeatPattern.OneInFive || m.Fps is > 23 and < 25.5 => r with { Source = SourceKind.Film },
        ScanType.Progressive => r with { Source = SourceKind.ProgressiveVideo },
        _ => r,
    };

    /// <summary>The section's fields or frames, one after the other, as <see cref="CadenceW"/> x <see cref="CadenceH"/> grey bytes.</summary>
    static async Task<byte[]> ReadGreyAsync(string ffmpeg, string path, double start, bool fields, int count, CancellationToken ct)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error" };
        if (start > 0) args.AddRange(["-ss", start.ToString("0.###", CultureInfo.InvariantCulture)]);
        args.AddRange(["-i", path, "-map", "0:v:0", "-an", "-sn", "-dn",
            "-vf", (fields ? "separatefields," : "") + $"scale={CadenceW}:{CadenceH}:flags=area,format=gray",
            "-frames:v", count.ToString(CultureInfo.InvariantCulture), "-f", "rawvideo", "-"]);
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

    /// <summary>Mean difference of each image to the one <paramref name="step"/> before it, without the outer edge.</summary>
    static double[] Differences(ReadOnlySpan<byte> images, int step)
    {
        int size = CadenceW * CadenceH, count = images.Length / size;
        var d = new double[Math.Max(0, count - step)];
        for (int i = 0; i < d.Length; i++)
        {
            var a = images.Slice((i + step) * size, size);
            var b = images.Slice(i * size, size);
            long sum = 0;
            for (int y = 4; y < CadenceH - 4; y++)
                for (int k = y * CadenceW + 6, end = (y + 1) * CadenceW - 6; k < end; k++) sum += Math.Abs(a[k] - b[k]);
            d[i] = sum / (double)((CadenceH - 8) * (CadenceW - 12));
        }
        return d;
    }

    static double Median(IEnumerable<double> v)
    {
        var s = v.Order().ToArray();
        return s.Length == 0 ? 0 : s.Length % 2 == 1 ? s[s.Length / 2] : (s[s.Length / 2 - 1] + s[s.Length / 2]) / 2;
    }

    /// <summary>
    /// How strongly the fields (alternating parities, <see cref="CadenceW"/> x <see cref="CadenceH"/> grey bytes each) carry
    /// the 3:2 pulldown beat: the difference to the previous same-parity field on the quietest beat, over the difference on
    /// the other beats. Near 0 = clean film, 1 = no beat. Measured per 40 frames, so an edit that shifts the beat costs one
    /// block, and averaged. Null when fewer than two blocks move.
    /// </summary>
    public static double? FilmBeat(ReadOnlySpan<byte> fields, bool anyOffset = false)
    {
        var d = Differences(fields, 2);
        int n = d.Length / 2;
        var scores = new List<double>();
        for (int s = 0; s + BlockFrames <= n; s += BlockFrames)
        {
            var beat = new double[2][];
            var all = new List<double>();
            for (int parity = 0; parity < 2; parity++)
            {
                var v = Enumerable.Range(s, BlockFrames).Select(i => d[2 * i + parity]).ToArray();
                all.AddRange(v);
                // Each 5-frame cycle is scaled by its own motion, so one cut or pan does not decide the block.
                var cycles = v.Chunk(5).Select(c => { double mid = Median(c) + 0.05; return c.Select(x => x / mid).ToArray(); }).ToArray();
                beat[parity] = Enumerable.Range(0, 5).Select(k => Median(cycles.Select(c => c[k]))).ToArray();
            }
            if (Median(all) <= 0.6) continue;
            double best = 1;
            for (int a = 0; a < 5; a++)
                for (int o = anyOffset ? 0 : 2; o < (anyOffset ? 5 : 4); o++)
                {
                    int b = (a + o) % 5;
                    double rest = beat[0].Where((_, k) => k != a).Concat(beat[1].Where((_, k) => k != b)).Order().Take(4).Average();
                    if (rest > 0) best = Math.Min(best, (beat[0][a] + beat[1][b]) / 2 / rest);
                }
            scores.Add(best);
        }
        return scores.Count < 2 ? null : scores.Average();
    }

    /// <summary>The section's beat score. Without combing the repeats can be whole frames, at any distance, but must be plain.</summary>
    public static double? SectionBeat(ReadOnlySpan<byte> fields, bool combed)
    {
        var beat = FilmBeat(fields);
        if (combed || beat is null or < UncombedFilmBelow) return beat;
        return FilmBeat(fields, anyOffset: true) is < RepeatedFrameBelow and var whole ? whole : 1;
    }

    /// <summary>
    /// Per 40 frames: how whole frames repeat. A frame is new when it differs at least <see cref="NewAbove"/> as much from
    /// the one before as the changes near it. Counted in sliding windows of 5 differences, so a beat that slips a
    /// frame (edits, rounded timestamps) still shows. Null when nothing moves, or pictures are held so long that any
    /// pattern fits (animation).
    /// </summary>
    public static List<RepeatPattern?> FindRepeats(ReadOnlySpan<byte> frames)
    {
        var d = Differences(frames, 1);
        var found = new List<RepeatPattern?>();
        for (int s = 0; s + BlockFrames <= d.Length; s += BlockFrames)
        {
            var fresh = new bool[BlockFrames];
            int still = 0;
            for (int i = 0; i < BlockFrames; i++)
            {
                // The second biggest: a cut is far bigger than the motion around it.
                double top = 0, near = 0;
                for (int k = Math.Max(0, s + i - 3); k <= Math.Min(d.Length - 1, s + i + 3); k++)
                    if (d[k] > top) (top, near) = (d[k], top);
                    else if (d[k] > near) near = d[k];
                if (near <= 0.3) still++;
                else fresh[i] = d[s + i] >= NewAbove * near;
            }
            double share = fresh.Count(f => f) / (double)BlockFrames;
            if (still > BlockFrames / 4 || share < 0.3) { found.Add(null); continue; }
            var windows = Enumerable.Range(0, BlockFrames - 4).Select(i => fresh.Skip(i).Take(5).Count(f => f)).ToList();
            double Has(int count) => windows.Count(w => w == count) / (double)windows.Count;
            int doubled = Enumerable.Range(1, BlockFrames - 1).Count(i => fresh[i] && fresh[i - 1]);
            found.Add(share < 0.46 && Has(2) >= 0.75 ? RepeatPattern.ThreeTwo
                : share is >= 0.46 and <= 0.56 && doubled <= 3 ? RepeatPattern.Pairs
                : share is >= 0.72 and <= 0.86 && Has(4) >= 0.75 ? RepeatPattern.OneInFive
                : RepeatPattern.None);
        }
        return found;
    }

    const double NewAbove = 0.5;

    /// <summary>The pattern at least 80% of the moving blocks share (70% for doubled frames, which tape noise blurs), and at
    /// least 4 of them: removing frames has to be safe everywhere.</summary>
    public static RepeatPattern Agree(IReadOnlyList<RepeatPattern?> blocks)
    {
        var moving = blocks.Where(b => b is not null).Select(b => b!.Value).ToList();
        foreach (var p in new[] { RepeatPattern.ThreeTwo, RepeatPattern.Pairs, RepeatPattern.OneInFive })
            if (moving.Count(b => b == p) is >= 4 and var n && n >= (p == RepeatPattern.Pairs ? 0.7 : 0.8) * moving.Count) return p;
        return RepeatPattern.None;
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

    static Section ClassifySection(IReadOnlyList<FieldSample> f, double? beat, bool ntscRate)
    {
        int n = f.Count;
        if (n < 15) return Section.Static;
        double repeated = f.Count(s => s.Repeated) / (double)n;
        if (repeated > 0.8) return Section.Static;   // nothing moves: every field equals the last one
        if (beat < FilmBelow) return Section.Telecined;
        int pairs = 0, same = 0;
        for (int i = 0; i + 5 < n; i++) { pairs++; if (f[i].Repeated == f[i + 5].Repeated) same++; }
        // idet's own view of the beat, where the fields could not be measured. 3:2 pulldown only exists at 29.97 / 30 fps.
        if (ntscRate && beat is null && repeated is >= 0.15 and <= 0.65 && same >= 0.75 * pairs) return Section.Telecined;
        int tff = f.Count(s => s.Single == 't'), bff = f.Count(s => s.Single == 'b'), prog = f.Count(s => s.Single == 'p');
        int inter = tff + bff;
        if (inter >= 0.2 * n && inter >= 0.5 * (inter + prog) && Math.Max(tff, bff) >= 0.8 * inter) return beat < VideoAbove ? Section.Unclear : Section.Interlaced;
        return inter + prog == 0 ? Section.Static : Section.Progressive;
    }

    /// <summary>Combines the sections: telecine and interlacing anywhere count, with the container's flag as the fallback.
    /// <paramref name="beats"/>: per section, the <see cref="FilmBeat"/> score.</summary>
    public static ScanReport Classify(IReadOnlyList<IReadOnlyList<FieldSample>> sections, string fieldOrderFlag, IReadOnlyList<double?>? beats = null, bool ntscRate = true)
    {
        var kinds = sections.Select((s, i) => ClassifySection(s, beats is not null && i < beats.Count ? beats[i] : null, ntscRate)).ToList();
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
        if (kinds.Count(k => k == Section.Unclear) is > 0 and var unclear) parts.Add($"{unclear} unclear");
        string detail = kinds.Count == 0 ? "no frames could be read"
            : $"{kinds.Count} section(s) checked: {string.Join(", ", parts)}";
        bool flaggedInterlaced = fieldOrderFlag is "tt" or "bb" or "tb" or "bt";

        double moving = Math.Max(1, kinds.Count - stat);
        if (tele > 0 && inter > 0) return new(ScanType.Mixed, tff, detail) { FilmShare = tele / (double)(tele + inter), Confidence = (tele + inter) / moving };
        // A beat in under a quarter of a progressive video is chance: removing every fifth frame would harm the rest.
        if (tele > 0 && (prog == 0 || tele >= 0.25 * moving)) return new(ScanType.Telecined, tff, detail) { Confidence = tele / moving };
        if (inter > 0) return new(ScanType.Interlaced, tff, detail) { Confidence = inter / moving };
        if (kinds.Contains(Section.Unclear)) return new(ScanType.Interlaced, tff, detail);
        if (prog > 0) return new(ScanType.Progressive, tff, detail + (flaggedInterlaced ? " (flagged interlaced, but no combing found)" : "")) { Confidence = prog / moving };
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
