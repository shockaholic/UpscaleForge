using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using UpscaleForge.Core.Media;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.Core.Pipeline;

/// <summary>A finished preview: <see cref="Seconds"/> of the source from frame <see cref="StartFrame"/>, processed with the settings in <see cref="Tag"/>.</summary>
public sealed record PreviewInfo(string Path, long StartFrame, int Seconds, string Tag, DateTime Created)
{
    public string Label(double fps) =>
        $"{FormatTime(StartFrame / Math.Max(1e-6, fps))} +{Seconds}s · {Tag}";

    public static string FormatTime(double t) => TimeSpan.FromSeconds(Math.Max(0, t)).ToString(t >= 3600 ? @"h\:mm\:ss" : @"m\:ss");
}

/// <summary>
/// Preview encodes: a few seconds of a video from a chosen frame, run through the same pipeline and settings as the
/// whole file, to judge the look before committing to a long job. The section is first cut losslessly (FFV1 video,
/// FLAC audio) so it starts on exactly the chosen frame; previews are kept per source in Temp/previews.
/// With film grain the section is first processed without it, then the grain is added to that preview. The next preview
/// that differs only in the grain reuses the upscaled one, so trying grain settings takes seconds even with slow engines.
/// </summary>
public static partial class PreviewEncoder
{
    public static readonly int[] Lengths = [10, 20, 30];

    public static string Folder(string tempRoot, string input)
    {
        var full = Path.GetFullPath(input);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..10].ToLowerInvariant();
        return Path.Combine(tempRoot, "previews", $"{SafeStem(input)}-{hash}");
    }

    static string SafeStem(string input) =>
        new(Path.GetFileNameWithoutExtension(input).Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').Take(40).ToArray());

    [GeneratedRegex(@"_f(?<f>\d+)_(?<d>\d+)s_(?<tag>.+?)(?: \(\d+\))?\.\w+$")]
    private static partial Regex NameRx();

    /// <summary>The previews made for <paramref name="input"/>, newest first.</summary>
    public static List<PreviewInfo> List(string tempRoot, string input)
    {
        var dir = Folder(tempRoot, input);
        if (!Directory.Exists(dir)) return [];
        return Directory.EnumerateFiles(dir)
            .Where(f => !Path.GetFileName(f).StartsWith("cut_") && !f.EndsWith(".part") && !f.EndsWith(KeyExtension))
            .Select(f => (f, m: NameRx().Match(Path.GetFileName(f))))
            .Where(x => x.m.Success)
            .Select(x => new PreviewInfo(x.f, long.Parse(x.m.Groups["f"].Value, CultureInfo.InvariantCulture),
                int.Parse(x.m.Groups["d"].Value, CultureInfo.InvariantCulture), x.m.Groups["tag"].Value, File.GetLastWriteTime(x.f)))
            .OrderByDescending(p => p.Created).ToList();
    }

    /// <summary>Written next to a preview without grain: a hash of everything that made it, see <see cref="Key"/>.</summary>
    const string KeyExtension = ".key";

    /// <summary>Everything a preview's picture depends on except the film grain.</summary>
    static string Key(string input, long startFrame, int seconds, UpscaleContext ctx, FieldPlan fields)
    {
        var fi = new FileInfo(input);
        var o = Json.Clone(ctx.Output);
        (o.Grain, o.SendToVidz, o.ChunkFrames) = (new(), false, 0);
        var key = $"{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{startFrame}|{seconds}|{Json.Serialize(ctx.Engine)}|{Json.Serialize(o)}|{fields.Filter}" +
                  (ctx.Interpolation is { Enabled: true } ip ? "|" + Json.Serialize(ip) : "");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    static string? FindByKey(string dir, string key) => Directory.EnumerateFiles(dir, "*" + KeyExtension)
        .Where(k => File.ReadAllText(k) == key).Select(k => k[..^KeyExtension.Length]).FirstOrDefault(File.Exists);

    /// <summary>The start frame actually used: the preview is moved back so it ends inside the video.</summary>
    public static long ClampStart(MediaInfo src, long startFrame, int seconds)
    {
        long total = Math.Max(1, src.FrameCountEstimate);
        long len = (long)Math.Round(seconds * src.Fps);
        return Math.Clamp(startFrame, 0, Math.Max(0, total - len));
    }

    /// <summary>Cuts the section, processes it with <paramref name="ctx"/> and returns the preview file.</summary>
    public static async Task<string> RunAsync(string input, long startFrame, int seconds, UpscaleContext ctx, CancellationToken ct)
    {
        input = Path.GetFullPath(input);
        var ffmpeg = ToolManager.Require(ToolCatalog.FFmpeg);
        var src = await MediaProbe.ProbeAsync(input, ct);
        if (src.Width <= 0) throw new InvalidOperationException("No video stream found.");
        startFrame = ClampStart(src, startFrame, seconds);
        // Decided on the whole file: a short cut may not show the telecine pattern or the interlacing.
        var fields = ctx.Fields ?? await FieldProcessing.ResolveAsync(ctx.Output.Fields, src, ctx.Log, ct);
        // A video shorter than the preview length is previewed whole.
        seconds = (int)Math.Max(1, Math.Min(seconds, Math.Floor(Math.Max(1, src.FrameCountEstimate) / src.Fps)));
        var dir = AppPaths.Ensure(Folder(ctx.TempRoot, input));
        var grain = ctx.Output.Grain;
        bool grainAfter = grain is { HasEffect: true, Only: false };
        // Taken now: the run changes the settings (scale, model).
        var key = Key(input, startFrame, seconds, ctx, fields);
        if (grainAfter && FindByKey(dir, key) is { } ready)
        {
            ctx.Log($"Film grain preview: reusing the upscaled frames of {Path.GetFileName(ready)}");
            return await AddGrainAsync(ready, dir, ctx, 0, ct);
        }
        var clip = Path.Combine(dir, $"cut_{SafeStem(input)}_f{startFrame}_{seconds}s.mkv");
        ctx.Log($"Preview: {seconds} s from {PreviewInfo.FormatTime(startFrame / src.Fps)} (frame {startFrame}) of {Path.GetFileName(input)}");
        ctx.Progress?.Report(new(0, "Cutting the preview section"));

        long frames = (long)Math.Round(seconds * src.Fps);
        List<string> Cut(bool audio)
        {
            var (seek, trim) = FrameReader.Seek(src, startFrame);
            var a = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error" };
            a.AddRange(seek);
            a.AddRange(["-i", input, "-map", "0:v:0"]);
            if (trim is not null) a.AddRange(["-vf", trim]);
            // Soft telecine: the cut keeps only the film frames at their own rate (its frames would otherwise keep their
            // repeat-field durations and be taken for 29.97 fps video). Likewise a remux whose timestamps read as the
            // field rate: the cut has no frame count tags, so it gets clean timestamps at the real rate.
            if (ScanAnalysis.IsSoftTelecine(src) || src.RateFromTags) a.AddRange(["-fps_mode", "cfr", "-r", src.FrameRate]);
            a.AddRange(["-frames:v", frames.ToString(CultureInfo.InvariantCulture), "-c:v", "ffv1", "-level", "3", "-g", "1", "-slices", "16"]);
            if (audio)
            {
                // Same section of the audio: by time after an exact seek, or trimmed on the kept timestamps (-copyts).
                string dur = (frames / src.Fps).ToString("0.######", CultureInfo.InvariantCulture);
                a.AddRange(["-map", "0:a?", "-c:a", "flac"]);
                if (trim is null) a.AddRange(["-t", dur]);
                else a.AddRange(["-af", $"atrim=start={(src.VideoStart + startFrame / src.Fps).ToString("0.######", CultureInfo.InvariantCulture)}:duration={dur},asetpts=PTS-STARTPTS"]);
            }
            else a.Add("-an");
            a.AddRange(["-sn", "-dn", "-map_chapters", "-1", "-y", clip]);
            return a;
        }
        try
        {
            try
            {
                await Upscaler.RunToolAsync(new() { FileName = ffmpeg, Args = Cut(true) }, "FFmpeg (cut preview)", ctx.Log, ct);
            }
            catch (InvalidOperationException) when (!ct.IsCancellationRequested)
            {
                ctx.Log("The audio could not be stored as FLAC; the preview has no audio.");
                await Upscaler.RunToolAsync(new() { FileName = ffmpeg, Args = Cut(false) }, "FFmpeg (cut preview)", ctx.Log, ct);
            }

            var inner = ctx.Progress;
            double share = grainAfter ? 0.87 : 0.97;
            var noGrain = Json.Clone(ctx.Output);
            noGrain.Grain.Enabled = false;
            var run = new UpscaleContext
            {
                Engine = ctx.Engine,
                Output = grainAfter ? noGrain : ctx.Output,
                Interpolation = ctx.Interpolation,
                TempRoot = ctx.TempRoot,
                OutputDirectory = dir,
                Log = ctx.Log,
                Fields = fields,
                Progress = inner is null ? null : new SyncProgress<JobProgress>(p => inner.Report(new(0.03 + share * p.Fraction, p.Stage))),
            };
            var output = await Upscaler.RunAsync(clip, run, ct);
            // "cut_name_f123_10s_tag.mkv" -> "name_f123_10s_tag.mkv"
            var final = Path.Combine(dir, Path.GetFileName(output)[4..]);
            File.Delete(final + KeyExtension);
            if (File.Exists(final)) File.Delete(final);
            File.Move(output, final);
            if (grainAfter || !grain.HasEffect) await File.WriteAllTextAsync(final + KeyExtension, key, ct);
            if (grainAfter) return await AddGrainAsync(final, dir, ctx, 0.9, ct);
            ctx.Log($"Preview ready: {final}");
            return final;
        }
        finally
        {
            try { File.Delete(clip); } catch { }
        }
    }

    /// <summary>Adds the grain to a preview made without it: "name_f123_10s_tag.mkv" -> "name_f123_10s_tag_grain-35mm.mkv".</summary>
    static async Task<string> AddGrainAsync(string preview, string dir, UpscaleContext ctx, double done, CancellationToken ct)
    {
        var output = Json.Clone(ctx.Output);
        output.Grain.Only = true;
        output.CleanupOnly = false;   // the preview is already cleaned up
        var old = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(preview)}_{FilmGrain.Tag(output.Grain)}{output.VideoExtension}");
        if (File.Exists(old)) File.Delete(old);
        var inner = ctx.Progress;
        var made = await Upscaler.RunAsync(preview, new UpscaleContext
        {
            Engine = ctx.Engine,
            Output = output,
            TempRoot = ctx.TempRoot,
            OutputDirectory = dir,
            Log = ctx.Log,
            Progress = inner is null ? null : new SyncProgress<JobProgress>(p => inner.Report(new(done + (1 - done) * p.Fraction, p.Stage))),
        }, ct);
        // Spelled like List does (the run returns a normalised path), so the player finds and selects it.
        var final = Path.Combine(dir, Path.GetFileName(made));
        ctx.Log($"Preview ready: {final}");
        return final;
    }

    /// <summary>Reports on the caller's thread (Progress&lt;T&gt; would post, reordering the mapped values).</summary>
    sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
