using System.Globalization;
using UpscaleForge.Core.Pipeline;
using UpscaleForge.Core.Processes;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.Core.Media;

/// <summary>One decoded frame as 8-bit BGRA (what the screen draws), at the size FFmpeg was asked for.</summary>
public sealed record RawFrame(int Width, int Height, byte[] Bgra, long Index);

/// <summary>
/// Frames for the player: single frames by index (scrubbing, frame stepping), fast keyframe thumbnails for the
/// timeline, and a continuous stream for playback. Frames are what the file holds: no deinterlacing, so combing
/// in interlaced sources is visible. Frame n is the frame shown at n / fps.
/// </summary>
public static class FrameReader
{
    /// <summary>Output size: the source's pixel size, shrunk to fit <paramref name="maxW"/> x <paramref name="maxH"/> (0 = no limit).</summary>
    public static (int W, int H) FitSize(MediaInfo m, int maxW, int maxH)
    {
        int w = Math.Max(1, m.Width), h = Math.Max(1, m.Height);
        double f = 1;
        if (maxW > 0 && w > maxW) f = Math.Min(f, maxW / (double)w);
        if (maxH > 0 && h > maxH) f = Math.Min(f, maxH / (double)h);
        if (f >= 1) return (w, h);
        return (Math.Max(2, (int)Math.Round(w * f / 2) * 2), Math.Max(2, (int)Math.Round(h * f / 2) * 2));
    }

    /// <summary>Seek point just before frame <paramref name="index"/>, so the first decoded frame is that frame.</summary>
    public static string SeekArg(long index, double fps) =>
        index <= 0 ? "0" : Math.Max(0, (index - 0.25) / fps).ToString("0.######", CultureInfo.InvariantCulture);

    static string Num(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>
    /// How to start decoding exactly at frame <paramref name="index"/>: input options (before -i) and a filter to put
    /// first in the -vf chain (or null). Indexed containers take FFmpeg's input seek as it is. Others (MPEG-PS/TS, AVI...)
    /// can land a frame late and their video may start after the container does, so they keep their own timestamps
    /// (-copyts), are sought 2 s early and trimmed at the frame's absolute time.
    /// With <paramref name="inputSeek"/> false every container takes the trim route: needed when a filter changes the
    /// frame rate first (double-rate deinterlacing, inverse telecine), so the trim lands on the filter's output frames.
    /// </summary>
    public static (List<string> Input, string? Filter) Seek(MediaInfo m, long index, bool inputSeek = true)
    {
        bool exact = m.ExactSeek && inputSeek;
        if (index <= 0 && exact) return ([], null);
        double target = Math.Max(0, (index - 0.25) / m.Fps);
        if (exact) return (["-ss", Num(target)], null);
        double coarse = Math.Max(0, target - 2);
        var input = new List<string> { "-copyts" };
        if (coarse > 0) input.AddRange(["-ss", Num(coarse)]);
        return (input, $"trim=start={Num(m.VideoStart + target)},setpts=PTS-STARTPTS");
    }

    static List<string> Args(MediaInfo m, long index, int w, int h, bool keyframesOnly, int frames)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error" };
        if (keyframesOnly) args.AddRange(["-skip_frame", "nokey"]);
        var (seek, trim) = keyframesOnly ? (["-ss", SeekArg(index, m.Fps)], null) : Seek(m, index);
        args.AddRange(seek);
        var matrix = VideoCodecs.SourceMatrix(m);
        var vf = (trim is null ? "" : trim + ",") +
                 $"scale={w}:{h}:in_color_matrix={matrix}:flags={(w < m.Width ? "bicubic" : "neighbor")}+accurate_rnd+full_chroma_int,format=bgra";
        args.AddRange(["-i", m.Path, "-map", "0:v:0", "-an", "-sn", "-dn", "-vf", vf]);
        if (frames > 0) args.AddRange(["-frames:v", frames.ToString(CultureInfo.InvariantCulture)]);
        args.AddRange(["-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1"]);
        return args;
    }

    /// <summary>Decodes frame <paramref name="index"/> (exact) or, for thumbnails, the nearest keyframe after it (fast).</summary>
    public static async Task<RawFrame?> GrabAsync(MediaInfo m, long index, int maxW, int maxH, CancellationToken ct, bool keyframe = false)
    {
        var ffmpeg = ToolManager.Require(ToolCatalog.FFmpeg);
        var (w, h) = FitSize(m, maxW, maxH);
        var spec = new ProcessSpec { FileName = ffmpeg, Args = Args(m, index, w, h, keyframe, 1) };
        using var p = PipedProcess.Start(spec, "FFmpeg (frame)", stdin: false);
        using var reg = ct.Register(p.Kill);
        var buf = new byte[w * h * 4];
        int got = await ReadFullAsync(p.Stdout, buf, ct);
        try { await p.WaitAsync(); } catch when (got == buf.Length) { }
        ct.ThrowIfCancellationRequested();
        if (got == buf.Length) return new RawFrame(w, h, buf, index);
        // No keyframe after this point (the end of a long GOP): decode the exact frame instead.
        return keyframe ? await GrabAsync(m, index, maxW, maxH, ct) : null;
    }

    internal static async Task<int> ReadFullAsync(Stream s, byte[] buf, CancellationToken ct)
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

    /// <summary>Decodes frames one after another from <paramref name="index"/> on (playback). Dispose stops FFmpeg.</summary>
    public sealed class FrameStream : IDisposable
    {
        readonly PipedProcess _p;
        public int Width { get; }
        public int Height { get; }
        public long Next { get; private set; }

        public FrameStream(MediaInfo m, long index, int maxW, int maxH)
        {
            (Width, Height) = FitSize(m, maxW, maxH);
            Next = Math.Max(0, index);
            var spec = new ProcessSpec { FileName = ToolManager.Require(ToolCatalog.FFmpeg), Args = Args(m, Next, Width, Height, false, 0) };
            _p = PipedProcess.Start(spec, "FFmpeg (playback)", stdin: false);
        }

        byte[]? _buf, _skip;

        /// <summary>The next frame, or null at the end of the file. Its pixels are only valid until the next read.</summary>
        public async Task<RawFrame?> ReadAsync(CancellationToken ct)
        {
            _buf ??= new byte[Width * Height * 4];
            if (await ReadFullAsync(_p.Stdout, _buf, ct) < _buf.Length) return null;
            return new RawFrame(Width, Height, _buf, Next++);
        }

        /// <summary>Reads past one frame without touching the last frame's pixels; false at the end of the file.</summary>
        public async Task<bool> SkipAsync(CancellationToken ct)
        {
            _skip ??= new byte[Width * Height * 4];
            if (await ReadFullAsync(_p.Stdout, _skip, ct) < _skip.Length) return false;
            Next++;
            return true;
        }

        public void Dispose() => _p.Dispose();
    }
}
