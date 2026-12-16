using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using UpscaleForge.Core.Engines;
using UpscaleForge.Core.Media;
using UpscaleForge.Core.Processes;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.Core.Pipeline;

/// <summary>Resume state of one video job, saved after every finished chunk.</summary>
public sealed class VideoJobState
{
    public string Source { get; set; } = "";
    public int ChunkFrames { get; set; }
    /// <summary>Chunks 0..Completed-1 are encoded to segments and never redone.</summary>
    public int Completed { get; set; }
    public long FramesDone { get; set; }
}

/// <summary>
/// Video through an ncnn engine, which only reads image files:
///   FFmpeg decodes to raw RGB in memory -> written as uncompressed PNG frames in chunk folders (no compression cost)
///   -> the engine upscales a whole chunk folder in one run -> FFmpeg encodes the PNG results to a segment
///   -> segments are joined and muxed with the source's audio, subtitles, chapters and attachments.
/// The three stages overlap (decode chunk n+1, upscale n, encode n-1) and at most two chunks of frames sit on disk.
/// Finished segments are kept in the temp folder, so a stopped or crashed job resumes at the next chunk.
/// </summary>
public static class VideoUpscaler
{
    /// <summary>
    /// <paramref name="Frames"/> source frames; with interpolation the folder also holds the next chunk's first frame
    /// (<paramref name="Lookahead"/>), so the frames between the two chunks can be generated.
    /// </summary>
    sealed record Chunk(int Index, string Dir, int Frames, bool Lookahead);

    public static async Task<string> RunAsync(string input, string output, UpscaleContext ctx, CancellationToken ct)
    {
        var ffmpeg = ToolManager.Require(ToolCatalog.FFmpeg);
        var probed = await MediaProbe.ProbeAsync(input, ct);
        if (probed.Width <= 0 || probed.Height <= 0) throw new InvalidOperationException("No video stream found.");
        var interp = ctx.Interpolation is { Enabled: true } i ? i : null;
        // Grain only: the source's own frames go straight to the encoder, at their own size and rate.
        bool direct = ctx.Output.Grain.OnlyGrain && interp is null && !ctx.Output.CleanupOnly;
        // Clean up only: the decoder's cleaned-up frames go straight to the encoder, at the source's size.
        bool cleanup = ctx.Output.CleanupOnly && interp is null;
        var fields = direct ? FieldPlan.None : ctx.Fields ?? await FieldProcessing.ResolveAsync(ctx.Output.Fields, probed, ctx.Log, ct);
        bool unblend = false;
        if (ctx.Output.RemoveBlends && !direct)
        {
            unblend = BlendRemover.CanUse(probed, fields);
            if (unblend) fields = BlendRemover.Fields(probed, fields);
            ctx.Log(unblend ? $"Fields: {fields.Describe}."
                : "Blended-frame removal: skipped. It only works on interlaced PAL video (25 fps) that is deinterlaced here (Fields on Auto or Deinterlace).");
        }
        // From here on the source is described as the engines see it: progressive, at the rate after deinterlacing / IVTC.
        var src = unblend ? BlendRemover.Output(probed, fields) : FieldProcessing.Apply(probed, fields);
        int rainbowStep = 0;
        if (ctx.Output.RemoveRainbows && !direct)
        {
            rainbowStep = RainbowFilter.StepFor(probed, fields);
            ctx.Log(rainbowStep > 0 ? $"Rainbow removal: on, comparing frames {rainbowStep} apart."
                : "Rainbow removal: skipped. It only works on interlaced PAL video (25 fps) that is deinterlaced here, or that was already deinterlaced to 50 fps.");
        }
        bool smooth = ctx.Output.SmoothLines && !direct;
        if (smooth) ctx.Log("Smooth jagged lines: on.");
        bool upscale = !direct && !cleanup && interp?.SkipUpscale != true;
        int scale = upscale ? ctx.Engine.Scale : 1;
        int outW = src.Width * scale, outH = src.Height * scale;
        var resize = direct || cleanup ? null : OutputResolution.Plan(ctx.Output, src.Width, src.Height, src.PixelAspect);
        var resized = resize is not null && resize.Filter(outW, outH) is not null ? $" -> resized to {resize.Describe}" : "";
        ctx.Log($"Source: {src.Summary}, {src.VideoCodec} {src.PixFmt} -> {outW}x{outH}{resized} {VideoCodecs.Label(ctx.Output.VideoCodec)}" +
                (interp is null ? "" : $", {InterpolationCatalog.Get(interp.Engine).Name} {interp.Model} {interp.Multiplier}x frame rate " +
                                       $"({src.Fps:0.###} -> {src.Fps * interp.Multiplier:0.###} fps)"));
        bool torch = upscale && ctx.Engine.Engine == EngineKind.PyTorch;
        if (src.IsHdr && upscale)
            ctx.Log(torch
                ? "Warning: the source is HDR. The models expect SDR, so the PQ/HLG values are upscaled as they are and the result is tagged BT.709/2020 SDR."
                : "Warning: the source is HDR. The ncnn engines work on 8-bit SDR RGB, so the result is tone-unmapped SDR-range video tagged BT.709/2020.");

        var work = AppPaths.Ensure(Path.Combine(ctx.TempRoot, "video-" + JobKey(input, ctx, fields, rainbowStep, unblend, smooth)));
        byte[]? picks = null;
        if (unblend)
        {
            picks = await BlendRemover.PicksAsync(ffmpeg, input, probed, fields, Path.Combine(work, "fields.picks"), ctx.Log, ctx.Progress, ct);
            src.FrameCountEstimate = picks.Length;
        }
        var statePath = Path.Combine(work, "state.json");
        VideoJobState NewState() => new()
        {
            Source = input,
            ChunkFrames = ctx.Output.ChunkFrames > 0 ? ctx.Output.ChunkFrames
                : torch || direct || cleanup ? StreamChunkFrames(src.Fps)
                : upscale && DiffusionCatalog.IsDiffusion(ctx.Engine.Engine) ? DiffusionCatalog.ChunkFrames(ctx.Engine.Engine,
                    DiffusionCatalog.SeedVr2Batch(Hardware.SystemHardware.MemoryGB, ctx.Engine.Model, outW, outH))
                : AutoChunkFrames(outW, outH),
        };
        var state = Json.Load<VideoJobState>(statePath) ?? NewState();
        // Only whole, existing segments count; anything after the first gap is redone.
        int valid = 0;
        while (valid < state.Completed && File.Exists(SegmentPath(work, valid, ctx.Output))) valid++;
        if (valid != state.Completed) { state.Completed = valid; state.FramesDone = (long)valid * state.ChunkFrames; }
        // An older version of the app may have read the source's frame rate differently. Its segments hold other moments of
        // the video and cannot be joined with new ones: the picture would freeze and drift away from the audio.
        double segmentFps = src.Fps * (interp?.Multiplier ?? 1);
        if (valid > 0)
        {
            double had = 0;
            try { had = (await MediaProbe.ProbeAsync(SegmentPath(work, 0, ctx.Output), ct)).Fps; }
            catch (Exception e) when (e is not OperationCanceledException) { }     // unreadable: cannot be joined either
            if (!SameRate(had, segmentFps))
            {
                ctx.Log($"Not resuming: the {valid} finished segment(s) kept from an earlier run are {had:0.###} fps and this job makes " +
                        $"{segmentFps:0.###} fps. Starting from the beginning.");
                foreach (var old in Directory.GetFiles(work, "seg-*")) File.Delete(old);
                state = NewState();
            }
        }
        foreach (var d in Directory.GetDirectories(work, "chunk-*")) Directory.Delete(d, true);
        Json.Save(statePath, state);

        long total = Math.Max(1, src.FrameCountEstimate);
        int chunksEstimate = (int)Math.Ceiling(total / (double)state.ChunkFrames);
        if (state.Completed > 0) ctx.Log($"Resuming after chunk {state.Completed} of about {chunksEstimate} ({state.FramesDone} frames already done).");
        ctx.Log(torch || direct || cleanup
            ? $"Streaming in memory; a resume point every {state.ChunkFrames} frames (about {chunksEstimate} segments). Work folder: {work}"
            : $"Chunks of {state.ChunkFrames} frames, about {chunksEstimate} chunks. Work folder: {work}");
        if (torch && interp is not null) ctx.Log("Interpolation needs image files, so PyTorch output goes through chunk folders.");

        GrainPlates? grain = null;
        if (ctx.Output.Grain.HasEffect)
        {
            ctx.Log("Film grain: " + FilmGrain.Describe(ctx.Output.Grain));
            ctx.Progress?.Report(new(0, "Preparing film grain"));
            grain = await FilmGrain.PrepareAsync(ctx.Output.Grain, resize?.Width ?? outW, resize?.Height ?? outH, work, ct);
        }

        var started = DateTime.UtcNow;
        long framesAtStart = state.FramesDone;
        void Report(string stage, long frames)
        {
            double f = Math.Min(0.99, frames / (double)total);
            var elapsed = (DateTime.UtcNow - started).TotalSeconds;
            var doneNow = frames - framesAtStart;
            string speed = doneNow > 0 && elapsed > 1 ? $" - {doneNow / elapsed:0.00} fps" : "";
            string eta = doneNow > 0 && elapsed > 1 ? $", ETA {TimeSpan.FromSeconds(Math.Max(0, total - frames) / (doneNow / elapsed)):hh\\:mm\\:ss}" : "";
            ctx.Progress?.Report(new(f, $"{stage} ({frames}/{total} frames{speed}{eta})"));
        }

        if (direct) await DirectAsync(ffmpeg, input, src, state, statePath, work, grain, ctx, Report, ct);
        else if ((torch || cleanup) && interp is null)
            await StreamAsync(ffmpeg, input, src, fields.Filter, rainbowStep, picks, smooth, upscale, state, statePath, work, grain, ctx, Report, ct);
        else await ChunkedAsync(ffmpeg, input, src, fields.Filter, rainbowStep, picks, smooth, state, statePath, work, chunksEstimate, grain, ctx, Report, ct);

        if (state.Completed == 0) throw new InvalidOperationException("FFmpeg decoded no frames from the source.");
        ctx.Progress?.Report(new(0.995, "Muxing audio, subtitles and chapters"));
        await MuxAsync(ffmpeg, input, src, output, work, state.Completed, ctx, ct);
        ctx.Log($"Done: {state.FramesDone} frames, {(DateTime.UtcNow - started).TotalMinutes:0.0} min.");
        try { Directory.Delete(work, true); } catch { }
        ctx.Progress?.Report(new(1, "Done"));
        return output;
    }

    /// <summary>ncnn engines: decode to PNG chunk folders, upscale each folder, encode each to a segment.</summary>
    static async Task ChunkedAsync(string ffmpeg, string input, MediaInfo src, string? fields, int rainbowStep, byte[]? picks, bool smooth, VideoJobState state, string statePath, string work,
        int chunksEstimate, GrainPlates? grain, UpscaleContext ctx, Action<string, long> report, CancellationToken ct)
    {
        void Report(string stage) => report(stage, state.FramesDone);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = linked.Token;
        var toUpscale = Channel.CreateBounded<Chunk>(1);
        var toEncode = Channel.CreateBounded<Chunk>(1);

        async Task Guard(Func<Task> stage)
        {
            try { await stage(); }
            catch { linked.Cancel(); throw; }
        }

        var decode = Guard(() => DecodeAsync(ffmpeg, input, src, fields, rainbowStep, picks, smooth, state, work, toUpscale.Writer, ctx, token));
        var upscale = Guard(async () =>
        {
            try
            {
                await foreach (var chunk in toUpscale.Reader.ReadAllAsync(token))
                {
                    var of = $"{chunk.Index + 1}/{Math.Max(chunksEstimate, chunk.Index + 1)}";
                    if (ctx.Interpolation is not { Enabled: true, SkipUpscale: true })
                    {
                        Report($"Upscaling chunk {of}");
                        await UpscaleChunkAsync(chunk, ctx, token);
                    }
                    else Directory.Move(Path.Combine(chunk.Dir, "in"), Path.Combine(chunk.Dir, "out"));
                    if (ctx.Interpolation is { Enabled: true } ip)
                    {
                        Report($"Interpolating chunk {of}");
                        await InterpolateChunkAsync(chunk, ip, ip.SkipUpscale ? src.Width : src.Width * ctx.Engine.Scale, ctx, token);
                    }
                    await toEncode.Writer.WriteAsync(chunk, token);
                }
                toEncode.Writer.Complete();
            }
            catch (Exception ex) { toEncode.Writer.TryComplete(ex); throw; }
        });
        var encode = Guard(async () =>
        {
            await foreach (var chunk in toEncode.Reader.ReadAllAsync(token))
            {
                Report($"Encoding chunk {chunk.Index + 1}");
                await EncodeChunkAsync(ffmpeg, chunk, src, work, (long)chunk.Index * state.ChunkFrames, grain, ctx, token);
                Directory.Delete(chunk.Dir, true);
                state.Completed = chunk.Index + 1;
                state.FramesDone += chunk.Frames;
                Json.Save(statePath, state);
                Report($"Chunk {chunk.Index + 1} done");
            }
        });

        try { await Task.WhenAll(decode, upscale, encode); }
        catch when (ct.IsCancellationRequested)
        {
            ctx.Log($"Stopped. {state.Completed} chunk(s) are kept; starting this file again resumes from there.");
            throw new OperationCanceledException(ct);
        }
        catch
        {
            // Report the first real failure, not the cancellations it caused in the other stages.
            var real = new[] { decode, upscale, encode }
                .Where(t => t.IsFaulted).Select(t => t.Exception!.GetBaseException())
                .FirstOrDefault(e => e is not OperationCanceledException);
            if (real is not null) throw real;
            throw;
        }
    }

    /// <summary>Same source + same settings = same work folder, which is what makes resume work.</summary>
    static string JobKey(string input, UpscaleContext ctx, FieldPlan fields, int rainbowStep, bool unblend, bool smooth)
    {
        var fi = new FileInfo(input);
        var key = $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{Json.Serialize(ctx.Engine)}|{ctx.Output.VideoCodec}|{ctx.Output.ChunkFrames}";
        // Segments from 0.10.1 and older have another pixel format and cannot be joined with new ones.
        if (ctx.Output.VideoCodec == VideoCodec.FFV1) key += "|" + VideoCodecs.RgbFormat(VideoCodec.FFV1, false);
        if (fields.Filter is not null) key += "|" + fields.Filter;
        if (rainbowStep > 0) key += $"|rainbows{rainbowStep}";
        if (unblend) key += "|unblend";
        if (smooth) key += "|smooth";
        if (ctx.Output.CleanupOnly) key += "|cleanup-sd601";
        if (ctx.Interpolation is { Enabled: true } ip) key += "|" + Json.Serialize(ip);
        if (ctx.Output.Grain.Enabled) key += "|" + Json.Serialize(ctx.Output.Grain);
        if (ctx.Output.Resolution != OutputResolution.Model)
            key += $"|{ctx.Output.Resolution}|{ctx.Output.CustomWidth}x{ctx.Output.CustomHeight}|{ctx.Output.Fit}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
        var stem = new string(Path.GetFileNameWithoutExtension(input).Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').Take(40).ToArray());
        return $"{stem}-{hash}";
    }

    /// <summary>Whether a kept segment has the job's frame rate. Loose, because MKV segments only have millisecond timestamps.</summary>
    public static bool SameRate(double segment, double job) => job > 0 && Math.Abs(segment / job - 1) < 0.01;

    /// <summary>PyTorch streams frames in memory, so a segment only sets how much a resume redoes: about 10 seconds.</summary>
    public static int StreamChunkFrames(double fps) => (int)Math.Clamp(Math.Round(fps * 10), 24, 600);

    /// <summary>About 2 GB of uncompressed output frames per chunk, between 24 and 600 frames.</summary>
    public static int AutoChunkFrames(int outW, int outH) =>
        (int)Math.Clamp(2_000_000_000L / Math.Max(1L, (long)outW * outH * 3), 24, 600);

    static string SegmentPath(string work, int index, OutputSettings o) =>
        Path.Combine(work, $"seg-{index:D5}" + (o.VideoCodec is VideoCodec.ProRes422HQ or VideoCodec.ProRes4444 ? ".mov" : ".mkv"));

    static async Task DecodeAsync(string ffmpeg, string input, MediaInfo src, string? fields, int rainbowStep, byte[]? picks, bool smooth, VideoJobState state, string work,
        ChannelWriter<Chunk> writer, UpscaleContext ctx, CancellationToken ct)
    {
        try
        {
            using var dec = new SourceDecoder(ffmpeg, input, src, fields, rainbowStep, picks, smooth, (long)state.Completed * state.ChunkFrames, "rgb24", ctx.Log, ct);
            using var reg = ct.Register(dec.Kill);
            var stdout = dec.Output.Stdout;

            int frameBytes = src.Width * src.Height * 3;
            var png = new PngWriter(src.Width, src.Height);
            var frame = new byte[frameBytes];
            bool lookahead = ctx.Interpolation?.Enabled == true;
            byte[]? carry = null;   // the lookahead frame of the previous chunk = this chunk's first frame
            int index = state.Completed;
            bool eof = false;
            while (!eof)
            {
                var dir = Path.Combine(work, $"chunk-{index:D5}");
                var inDir = AppPaths.Ensure(Path.Combine(dir, "in"));
                int n = 0;
                if (carry is not null)
                {
                    await png.WriteAsync(Path.Combine(inDir, $"f{++n:D8}.png"), carry, ct);
                    carry = null;
                }
                while (n < state.ChunkFrames)
                {
                    int read = await ReadFrameAsync(stdout, frame, ct);
                    if (read < frameBytes) { eof = true; break; }
                    n++;
                    await png.WriteAsync(Path.Combine(inDir, $"f{n:D8}.png"), frame, ct);
                }
                bool look = false;
                if (lookahead && !eof && n > 0)
                {
                    if (await ReadFrameAsync(stdout, frame, ct) == frameBytes)
                    {
                        await png.WriteAsync(Path.Combine(inDir, $"f{n + 1:D8}.png"), frame, ct);
                        carry = (byte[])frame.Clone();
                        look = true;
                    }
                    else eof = true;
                }
                if (n == 0) { Directory.Delete(dir, true); break; }
                await writer.WriteAsync(new Chunk(index, dir, n, look), ct);
                index++;
            }
            ct.ThrowIfCancellationRequested();
            await dec.WaitAsync(ctx.Log);
            writer.Complete();
        }
        catch (Exception ex) { writer.TryComplete(ex); throw; }
    }

    /// <summary>
    /// Grain only: one FFmpeg run per segment decodes the source, adds the grain and encodes. Nothing else changes: same
    /// size, frame rate and (for HDR) transfer function.
    /// </summary>
    static async Task DirectAsync(string ffmpeg, string input, MediaInfo src, VideoJobState state, string statePath, string work,
        GrainPlates? grain, UpscaleContext ctx, Action<string, long> report, CancellationToken ct)
    {
        long total = src.FrameCountEstimate;
        try
        {
            while (true)
            {
                int index = state.Completed;
                long first = (long)index * state.ChunkFrames, got = 0;
                var seg = SegmentPath(work, index, ctx.Output);
                var tmp = seg + ".part" + Path.GetExtension(seg);
                var (seek, trim) = first > 0 ? FrameReader.Seek(src, first) : ([], null);
                var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error", "-progress", "pipe:1" };
                args.AddRange(seek);
                args.AddRange(["-i", input]);
                var head = (trim is null ? "" : trim + ",") + $"fps={src.FrameRate}," +
                           $"scale=in_color_matrix={VideoCodecs.SourceMatrix(src)}:flags=accurate_rnd+full_chroma_int,format=gbrp16le";
                args.AddRange(VideoCodecs.EncodeArgs(ctx.Output.VideoCodec, src, TorchImageUpscaler.IsDeep(src.PixFmt),
                    grain: grain is null ? null : new(grain, src.FrameRate, first, state.ChunkFrames), head: head, transfer: src.IsHdr ? src.ColorTransfer : "bt709"));
                if (grain is null) args.AddRange(["-map", "0:v:0"]);
                args.AddRange(["-fps_mode", "cfr", "-r", src.FrameRate, "-frames:v", state.ChunkFrames.ToString(CultureInfo.InvariantCulture), "-y", tmp]);
                var spec = new ProcessSpec { FileName = ffmpeg, Args = args };
                if (index == 0) ctx.Log(spec.CommandLine);
                report("Adding film grain", first);
                var errors = new StringBuilder();
                int code = await ProcessRunner.RunAsync(spec, line =>
                {
                    if (line.StartsWith("frame=") && long.TryParse(line.AsSpan(6).Trim(), out var n)) { got = n; report("Adding film grain", first + n); }
                    else if (!ProgressLine(line)) lock (errors) errors.AppendLine(line);
                }, ct);
                // The length is an estimate, so the run after the last full segment may find no frames left.
                bool end = got == 0 && index > 0 && first >= total - 1;
                if (code != 0 && !end)
                {
                    ctx.Log($"FFmpeg (film grain) failed (exit code {code}): {spec.CommandLine}\n{errors}");
                    throw new InvalidOperationException($"FFmpeg (film grain) failed (exit code {code}). {errors.ToString().Trim().Split('\n').Last()}");
                }
                if (got == 0) { try { File.Delete(tmp); } catch { } break; }
                File.Move(tmp, seg, true);
                state.Completed = index + 1;
                state.FramesDone = first + got;
                Json.Save(statePath, state);
                if (got < state.ChunkFrames) break;
            }
        }
        catch when (ct.IsCancellationRequested)
        {
            ctx.Log($"Stopped. {state.Completed} segment(s) are kept; starting this file again resumes from there.");
            throw new OperationCanceledException(ct);
        }
    }

    /// <summary>"key=value" lines of FFmpeg's -progress output (one word before the "=").</summary>
    static bool ProgressLine(string line) => line.IndexOf('=') is > 0 and var i && line.AsSpan(0, i).IndexOfAny(' ', ':', '[') < 0;

    /// <summary>
    /// PyTorch: one decoder feeds one long-running worker through a pipe; the worker's output frames go straight into
    /// FFmpeg encoders, a new one (and segment file) every ChunkFrames frames. No frame touches the disk.
    /// </summary>
    /// <summary>
    /// Decoder -> PyTorch worker -> encoder, all piped in memory. Without <paramref name="upscale"/> (clean up only) the
    /// decoder's frames go straight to the encoder at the source's size.
    /// </summary>
    static async Task StreamAsync(string ffmpeg, string input, MediaInfo src, string? fields, int rainbowStep, byte[]? picks, bool smooth, bool upscale,
        VideoJobState state, string statePath, string work, GrainPlates? grain, UpscaleContext ctx, Action<string, long> report, CancellationToken ct)
    {
        int scale = upscale ? ctx.Engine.Scale : 1;
        int outW = src.Width * scale, outH = src.Height * scale;
        var wkSpec = upscale ? TorchWorker.StreamSpec(ctx.Engine, src.Width, src.Height) : null;
        if (wkSpec is not null) ctx.Log(wkSpec.CommandLine);
        string stage = upscale ? "Upscaling" : "Cleaning up";

        PipedProcess? enc = null;
        string? encTmp = null;
        int inSeg = 0, index = state.Completed;
        long frames = state.FramesDone;
        try
        {
            using var wk = wkSpec is null ? null : PipedProcess.Start(wkSpec, "PyTorch worker", onLine: l =>
            {
                if (l.StartsWith("READY") || l.StartsWith("NOTE") || l.StartsWith("WARNING")) ctx.Log(l);
            });
            using var dec = new SourceDecoder(ffmpeg, input, src, fields, rainbowStep, picks, smooth, (long)state.Completed * state.ChunkFrames, "rgb48le", ctx.Log, ct);
            using var reg = ct.Register(() => { dec.Kill(); wk?.Kill(); enc?.Kill(); });
            var feed = wk is null ? Task.CompletedTask : PipedProcess.PumpAsync(dec.Output, wk, ct);
            var frameSource = wk?.Stdout ?? dec.Output.Stdout;
            report(upscale ? "Loading model" : stage, frames);

            var frame = new byte[(long)outW * outH * 6 > int.MaxValue
                ? throw new InvalidOperationException($"{outW}x{outH} is too large for one frame buffer.") : outW * outH * 6];

            async Task FinishSegment()
            {
                enc!.CloseStdin();
                await enc.WaitAsync(ctx.Log);
                enc.Dispose();
                enc = null;
                File.Move(encTmp!, SegmentPath(work, index, ctx.Output), true);
                state.Completed = index + 1;
                state.FramesDone += inSeg;
                Json.Save(statePath, state);
                index++;
                inSeg = 0;
            }

            while (true)
            {
                int read = await ReadFrameAsync(frameSource, frame, ct);
                if (read < frame.Length) break;
                if (enc is null)
                {
                    var seg = SegmentPath(work, index, ctx.Output);
                    encTmp = seg + ".part" + Path.GetExtension(seg);
                    var args = new List<string>
                    {
                        "-hide_banner", "-nostdin", "-loglevel", "error",
                        "-f", "rawvideo", "-pix_fmt", "rgb48le", "-s", $"{outW}x{outH}", "-framerate", src.FrameRate, "-i", "pipe:0",
                    };
                    args.AddRange(VideoCodecs.EncodeArgs(ctx.Output.VideoCodec, src, highBitDepth: true,
                        upscale ? OutputResolution.Plan(ctx.Output, src.Width, src.Height, src.PixelAspect) : null, outW, outH,
                        grain is null ? null : new(grain, src.FrameRate, (long)index * state.ChunkFrames), keepSdColour: !upscale));
                    args.AddRange(["-y", encTmp]);
                    var encSpec = new ProcessSpec { FileName = ffmpeg, Args = args };
                    if (index == state.Completed) ctx.Log(encSpec.CommandLine);
                    enc = PipedProcess.Start(encSpec, "FFmpeg (encode segment)");
                }
                try { await enc.Stdin.WriteAsync(frame, ct); }
                catch (IOException) { await enc.WaitAsync(ctx.Log); throw; }
                inSeg++;
                frames++;
                if (frames % 5 == 0 || inSeg == 1) report(stage, frames);
                if (inSeg == state.ChunkFrames) await FinishSegment();
            }

            // The worker's output ended: only a clean exit of decoder and worker makes the last short segment valid.
            await feed;
            ct.ThrowIfCancellationRequested();
            if (wk is not null) await wk.WaitAsync(ctx.Log);
            await dec.WaitAsync(ctx.Log);
            if (enc is not null) await FinishSegment();
            report(stage, frames);
        }
        catch when (ct.IsCancellationRequested)
        {
            ctx.Log($"Stopped. {state.Completed} segment(s) are kept; starting this file again resumes from there.");
            throw new OperationCanceledException(ct);
        }
        finally
        {
            enc?.Dispose();
            if (encTmp is not null) try { File.Delete(encTmp); } catch { }
        }
    }

    static async Task<int> ReadFrameAsync(Stream s, byte[] buf, CancellationToken ct)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = await s.ReadAsync(buf.AsMemory(total), ct);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    static async Task UpscaleChunkAsync(Chunk chunk, UpscaleContext ctx, CancellationToken ct)
    {
        var inDir = Path.Combine(chunk.Dir, "in");
        var outDir = AppPaths.Ensure(Path.Combine(chunk.Dir, "out"));
        if (ctx.Engine.Engine == EngineKind.PyTorch)
        {
            await TorchChunkAsync(chunk, inDir, outDir, ctx, ct);
            return;
        }
        var spec = EngineCatalog.BuildCommand(ctx.Engine, inDir, outDir, "png");
        if (chunk.Index == 0 || chunk.Index % 50 == 0) ctx.Log(spec.CommandLine);
        bool diffusion = DiffusionCatalog.IsDiffusion(ctx.Engine.Engine);
        await Upscaler.RunToolAsync(spec, EngineCatalog.Get(ctx.Engine.Engine).Name, ctx.Log, ct,
            diffusion ? line => { if (chunk.Index == 0 && (line.StartsWith("NOTE ") || line.StartsWith("WARNING "))) ctx.Log(line); } : null);
        int want = chunk.Frames + (chunk.Lookahead ? 1 : 0);
        int got = Directory.GetFiles(outDir, "*.png").Length;
        if (got != want)
            throw new InvalidOperationException($"{EngineCatalog.Get(ctx.Engine.Engine).Name} wrote {got} of {want} frames for chunk {chunk.Index + 1}.");
        Directory.Delete(inDir, true);
    }

    /// <summary>PyTorch on a chunk folder (used with interpolation): FFmpeg reads the PNGs, pipes them through the worker and writes PNGs.</summary>
    static async Task TorchChunkAsync(Chunk chunk, string inDir, string outDir, UpscaleContext ctx, CancellationToken ct)
    {
        var ffmpeg = ToolManager.Require(ToolCatalog.FFmpeg);
        var first = Directory.GetFiles(inDir, "*.png").Order(StringComparer.Ordinal).First();
        var info = await MediaProbe.ProbeAsync(first, ct);
        int s = ctx.Engine.Scale, w = info.Width, h = info.Height;
        var dec = new ProcessSpec
        {
            FileName = ffmpeg,
            Args = ["-hide_banner", "-nostdin", "-loglevel", "error", "-framerate", "1", "-start_number", "1",
                "-i", Path.Combine(inDir, "f%08d.png"), "-f", "rawvideo", "-pix_fmt", "rgb48le", "pipe:1"],
        };
        var enc = new ProcessSpec
        {
            FileName = ffmpeg,
            Args = ["-hide_banner", "-nostdin", "-loglevel", "error", "-f", "rawvideo", "-pix_fmt", "rgb48le",
                "-s", $"{w * s}x{h * s}", "-framerate", "1", "-i", "pipe:0", "-sws_flags", "accurate_rnd",
                "-pix_fmt", "rgb24", "-compression_level", "1", "-start_number", "1", Path.Combine(outDir, "f%08d.png")],
        };
        var wk = TorchWorker.StreamSpec(ctx.Engine, w, h);
        if (chunk.Index == 0) ctx.Log(wk.CommandLine);
        using var e = PipedProcess.Start(enc, "FFmpeg (write frames)");
        using var p = PipedProcess.Start(wk, "PyTorch worker", onLine: l => { if (l.StartsWith("NOTE") || l.StartsWith("WARNING")) ctx.Log(l); });
        using var d = PipedProcess.Start(dec, "FFmpeg (read frames)", stdin: false);
        using var reg = ct.Register(() => { d.Kill(); p.Kill(); e.Kill(); });
        await Task.WhenAll(PipedProcess.PumpAsync(d, p, ct), PipedProcess.PumpAsync(p, e, ct));
        ct.ThrowIfCancellationRequested();
        await p.WaitAsync(ctx.Log);
        await d.WaitAsync(ctx.Log);
        await e.WaitAsync(ctx.Log);
        int want = chunk.Frames + (chunk.Lookahead ? 1 : 0);
        int got = Directory.GetFiles(outDir, "*.png").Length;
        if (got != want) throw new InvalidOperationException($"PyTorch wrote {got} of {want} frames for chunk {chunk.Index + 1}.");
        Directory.Delete(inDir, true);
    }

    /// <summary>
    /// out/ (the chunk's frames plus the lookahead frame) -> interp/ with multiplier x as many frames. With a lookahead
    /// the frames from the lookahead on belong to the next chunk and are dropped; the last chunk keeps its tail
    /// (the tools repeat the final frame), so the output has exactly multiplier x the source's frames.
    /// </summary>
    static async Task InterpolateChunkAsync(Chunk chunk, InterpolationSettings ip, int width, UpscaleContext ctx, CancellationToken ct)
    {
        var outDir = Path.Combine(chunk.Dir, "out");
        var interpDir = AppPaths.Ensure(Path.Combine(chunk.Dir, "interp"));
        int inputs = chunk.Frames + (chunk.Lookahead ? 1 : 0);
        var spec = InterpolationCatalog.BuildCommand(ip, outDir, interpDir, inputs, uhd: width >= 2560);
        if (chunk.Index == 0 || chunk.Index % 50 == 0) ctx.Log(spec.CommandLine);
        await Upscaler.RunToolAsync(spec, InterpolationCatalog.Get(ip.Engine).Name, ctx.Log, ct);
        int keep = chunk.Frames * ip.Multiplier;
        var files = Directory.GetFiles(interpDir, "*.png").Order(StringComparer.Ordinal).ToList();
        if (files.Count != inputs * ip.Multiplier)
            throw new InvalidOperationException($"{InterpolationCatalog.Get(ip.Engine).Name} wrote {files.Count} of {inputs * ip.Multiplier} frames for chunk {chunk.Index + 1}.");
        foreach (var extra in files.Skip(keep)) File.Delete(extra);
        Directory.Delete(outDir, true);
    }

    static async Task EncodeChunkAsync(string ffmpeg, Chunk chunk, MediaInfo src, string work, long firstFrame, GrainPlates? grain,
        UpscaleContext ctx, CancellationToken ct)
    {
        var seg = SegmentPath(work, chunk.Index, ctx.Output);
        var tmp = seg + ".part" + Path.GetExtension(seg);
        bool interp = ctx.Interpolation is { Enabled: true };
        int mult = interp ? ctx.Interpolation!.Multiplier : 1;
        var rate = interp ? InterpolationCatalog.MultiplyRate(src.FrameRate, mult) : src.FrameRate;
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-loglevel", "error",
            "-framerate", rate,
            "-start_number", "1", "-i", interp ? Path.Combine(chunk.Dir, "interp", "%08d.png") : Path.Combine(chunk.Dir, "out", "f%08d.png"),
        };
        int scale = ctx.Interpolation is { Enabled: true, SkipUpscale: true } ? 1 : ctx.Engine.Scale;
        args.AddRange(VideoCodecs.EncodeArgs(ctx.Output.VideoCodec, src, false,
            OutputResolution.Plan(ctx.Output, src.Width, src.Height, src.PixelAspect), src.Width * scale, src.Height * scale,
            grain is null ? null : new(grain, rate, firstFrame * mult)));
        args.AddRange(["-y", tmp]);
        var spec = new ProcessSpec { FileName = ffmpeg, Args = args };
        if (chunk.Index == 0) ctx.Log(spec.CommandLine);
        await Upscaler.RunToolAsync(spec, "FFmpeg (encode segment)", ctx.Log, ct);
        File.Move(tmp, seg, true);
    }

    static async Task MuxAsync(string ffmpeg, string input, MediaInfo src, string output, string work, int segments,
        UpscaleContext ctx, CancellationToken ct)
    {
        var list = Path.Combine(work, "segments.txt");
        await File.WriteAllLinesAsync(list, Enumerable.Range(0, segments)
            .Select(i => "file '" + SegmentPath(work, i, ctx.Output).Replace("'", "'\\''") + "'"), ct);

        bool mov = ctx.Output.EffectiveContainer == VideoContainer.Mov;
        List<string> Build(bool transcodeAudio)
        {
            var a = new List<string>
            {
                "-hide_banner", "-nostdin", "-loglevel", "error",
                "-f", "concat", "-safe", "0", "-i", list,
                "-i", input,
            };
            // Subtitles come from the source opened a second time. Read together with the audio, FFmpeg runs ahead to
            // the next subtitle and, when that is over 10 seconds away, writes the audio that far before its picture:
            // players then have to buffer hundreds of MB and can lose sync.
            bool subs = src.Subtitles.Any(s => !mov || s.IsText);
            if (subs) a.AddRange(["-i", input]);
            int subInput = subs ? 2 : 1;
            a.AddRange(["-map", "0:v:0", "-map", "1:a?"]);
            if (mov)
            {
                // MOV only carries text subtitles (as mov_text); bitmap subtitles are left out.
                foreach (var s in src.Subtitles.Where(s => s.IsText)) a.AddRange(["-map", $"{subInput}:{s.Index}"]);
            }
            else
            {
                a.AddRange(["-map", $"{subInput}:s?", "-map", "1:t?"]);
            }
            a.AddRange(["-map_chapters", "1", "-map_metadata", "1", "-c", "copy"]);
            if (transcodeAudio) a.AddRange(["-c:a", "pcm_s24le"]);
            if (mov) a.AddRange(["-c:s", "mov_text", "-movflags", "+faststart"]);
            a.AddRange(["-y", output]);
            return a;
        }

        if (mov && src.Subtitles.Any(s => !s.IsText))
            ctx.Log($"Note: {src.Subtitles.Count(s => !s.IsText)} bitmap subtitle track(s) cannot go into MOV and are left out. Use MKV to keep them.");
        var spec = new ProcessSpec { FileName = ffmpeg, Args = Build(false) };
        ctx.Log(spec.CommandLine);
        try
        {
            try
            {
                await Upscaler.RunToolAsync(spec, "FFmpeg (mux)", ctx.Log, ct);
            }
            catch (InvalidOperationException) when (mov && !ct.IsCancellationRequested)
            {
                // Some audio formats (Vorbis, WMA...) cannot be copied into MOV: store them as 24-bit PCM instead.
                ctx.Log("Copying the audio into MOV failed; retrying with the audio as 24-bit PCM.");
                await Upscaler.RunToolAsync(new ProcessSpec { FileName = ffmpeg, Args = Build(true) }, "FFmpeg (mux)", ctx.Log, ct);
            }
        }
        catch
        {
            // Leave no half-written file behind; the segments stay in the work folder, so a retry only re-muxes.
            try { File.Delete(output); } catch { }
            throw;
        }
    }
}
