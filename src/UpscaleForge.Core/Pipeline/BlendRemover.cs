using System.Globalization;
using UpscaleForge.Core.Media;
using UpscaleForge.Core.Processes;

namespace UpscaleForge.Core.Pipeline;

/// <summary>
/// Removes the blended frames of PAL DVDs that were converted from NTSC by mixing fields. On such discs one field of
/// every frame is a clean picture and the other a mix of the pictures before and after it, which shows as ghosted double
/// outlines and uneven motion; which field is the mixed one changes from scene to scene.
/// A first pass deinterlaces the whole video to one frame per field and scores how much each field looks like a mix of
/// its neighbours. A Viterbi pass then picks one field per frame, changing sides only where that clearly pays off
/// (usually at a scene cut). The job decodes at double rate and keeps only the picked fields: the result has the
/// source's own frame rate, length and timing, so the audio stays in sync.
/// </summary>
public static class BlendRemover
{
    /// <summary>Changing from one field to the other costs this much score, so the choice holds within a scene.</summary>
    const double SwitchCost = 1.5;

    /// <summary>Only interlaced 25 fps video that is deinterlaced here: its fields are what gets picked.</summary>
    public static bool CanUse(MediaInfo source, FieldPlan fields) =>
        fields.Mode is FieldMode.Deinterlace or FieldMode.DeinterlaceDouble && Math.Abs(source.Fps - 25) < 0.02;

    /// <summary>The field filter the job decodes with: one frame per field (the picker then halves the rate again).</summary>
    public static FieldPlan Fields(MediaInfo source, FieldPlan fields)
    {
        string parity = fields.TopFieldFirst ? "tff" : "bff";
        string order = fields.TopFieldFirst ? "top field first" : "bottom field first";
        return new(FieldMode.DeinterlaceDouble, fields.TopFieldFirst, $"bwdif=mode=send_field:parity={parity}:deint=all",
            $"removing blended frames: bwdif ({order}) to one frame per field, keeping the clean field of each frame, {source.Fps:0.###} fps");
    }

    /// <summary>The source as the engines see it: progressive at its own rate (one picked field per frame).</summary>
    public static MediaInfo Output(MediaInfo source, FieldPlan fields) => FieldProcessing.Apply(source, fields with { Mode = FieldMode.Deinterlace });

    /// <summary>The picks of <paramref name="input"/>, read from <paramref name="cache"/> when an earlier run of the job saved them.</summary>
    public static async Task<byte[]> PicksAsync(string ffmpeg, string input, MediaInfo source, FieldPlan fields, string cache,
        Action<string> log, IProgress<JobProgress>? progress, CancellationToken ct)
    {
        if (File.Exists(cache) && await File.ReadAllBytesAsync(cache, ct) is { Length: > 0 } saved)
        {
            log($"Blended frames: using the field choices found before ({saved.Length} frames).");
            return saved;
        }
        var scores = await ScoreAsync(ffmpeg, input, source, fields, log, progress, ct);
        var picks = Choose(scores);
        if (picks.Length == 0) throw new InvalidOperationException("FFmpeg decoded no frames from the source.");
        int dropped = 0, kept = 0;
        for (int k = 0; k < picks.Length; k++)
        {
            if (scores[2 * k + 1 - picks[k]] > 0.5) dropped++;
            if (scores[2 * k + picks[k]] > 0.5) kept++;
        }
        log($"Blended frames: {dropped} mixed fields dropped in {picks.Length} frames" +
            (kept > 0 ? $"; {kept} frames keep a mixed field because both of their fields are mixed" : "") +
            $"; the second field is kept in {picks.Count(p => p == 1) * 100.0 / picks.Length:0}% of frames.");
        await File.WriteAllBytesAsync(cache, picks, ct);
        return picks;
    }

    /// <summary>How much every field (one frame of the double-rate video) looks like a mix of its neighbours, 0-1.</summary>
    static async Task<float[]> ScoreAsync(string ffmpeg, string input, MediaInfo source, FieldPlan fields, Action<string> log,
        IProgress<JobProgress>? progress, CancellationToken ct)
    {
        // Half size: enough to see a mix, and fast.
        int w = Math.Max(2, source.Width / 2), h = Math.Max(2, source.Height / 2);
        string rate = FieldProcessing.MultiplyRate(source.FrameRate, 2, 1);
        var spec = new ProcessSpec
        {
            FileName = ffmpeg,
            Args = ["-hide_banner", "-nostdin", "-loglevel", "error", "-i", input, "-map", "0:v:0", "-an", "-sn", "-dn",
                "-vf", $"{fields.Filter},scale={w}:{h}:flags=area,format=gray", "-fps_mode", "cfr", "-r", rate,
                "-f", "rawvideo", "-pix_fmt", "gray", "pipe:1"],
        };
        log(spec.CommandLine);
        using var dec = PipedProcess.Start(spec, "FFmpeg (find blended frames)", false);
        using var reg = ct.Register(dec.Kill);
        var scorer = new MixScorer(w, h);
        var bytes = new byte[w * h];
        var frames = new List<float[]>(3);
        var scores = new List<float> { 0 };
        long total = Math.Max(1, source.FrameCountEstimate * 2);
        while (await dec.Stdout.ReadAtLeastAsync(bytes, bytes.Length, false, ct) == bytes.Length)
        {
            var f = new float[bytes.Length];
            for (int i = 0; i < f.Length; i++) f[i] = bytes[i];
            frames.Add(f);
            if (frames.Count < 3) continue;
            scores.Add(scorer.Score(frames[0], frames[1], frames[2]));
            frames.RemoveAt(0);
            if (scores.Count % 250 == 0)
                progress?.Report(new(0, $"Finding blended frames ({Math.Min(99, scores.Count * 100 / total)}%)"));
        }
        ct.ThrowIfCancellationRequested();
        await dec.WaitAsync(log);
        if (frames.Count >= 2) scores.Add(0);    // the last field has no neighbour after it
        return [.. scores];
    }

    /// <summary>
    /// For every frame (pair of fields) the field to keep, 0 or 1: the least mixed, where changing sides costs
    /// <see cref="SwitchCost"/>. A trailing field without its pair is ignored.
    /// </summary>
    public static byte[] Choose(IReadOnlyList<float> scores)
    {
        int pairs = scores.Count / 2;
        if (pairs == 0) return [];
        var back = new byte[pairs, 2];
        double c0 = 0, c1 = 0;
        for (int k = 0; k < pairs; k++)
        {
            // Arriving at field 0 from 0 (stay) or from 1 (change), and the same for field 1.
            double to0Stay = c0, to0Change = c1 + SwitchCost, to1Stay = c1, to1Change = c0 + SwitchCost;
            back[k, 0] = (byte)(to0Stay <= to0Change ? 0 : 1);
            back[k, 1] = (byte)(to1Stay <= to1Change ? 1 : 0);
            (c0, c1) = (Math.Min(to0Stay, to0Change) + scores[2 * k], Math.Min(to1Stay, to1Change) + scores[2 * k + 1]);
        }
        var pick = new byte[pairs];
        pick[^1] = (byte)(c1 < c0 ? 1 : 0);
        for (int k = pairs - 1; k > 0; k--) pick[k - 1] = back[k, pick[k]];
        return pick;
    }

    /// <summary>The mix score of one field against the fields before and after it.</summary>
    internal sealed class MixScorer(int w, int h)
    {
        readonly float[] _diff = new float[w * h], _blur = new float[w * h];
        readonly double[] _sums = new double[w];

        /// <summary>
        /// 0 = a picture of its own, 1 = a mix of <paramref name="p"/> and <paramref name="n"/>. Only the parts where the
        /// neighbours differ count, so a still picture scores 0.
        /// </summary>
        public float Score(float[] p, float[] f, float[] n) => TryScore(p, f, n) ?? 0;

        /// <summary>Like <see cref="Score"/>, but null when too little moves between the neighbours to judge.</summary>
        public float? TryScore(float[] p, float[] f, float[] n)
        {
            int len = w * h;
            for (int i = 0; i < len; i++) _diff[i] = MathF.Abs(p[i] - n[i]);
            Blur(_diff, _blur, 4);
            int moving = 0;
            double dd = 0, dt = 0;
            for (int i = 0; i < len; i++)
            {
                if (_blur[i] <= 6) continue;
                moving++;
                double d = p[i] - n[i], t = f[i] - n[i];
                dd += d * d;
                dt += d * t;
            }
            if (moving < 0.002 * len) return null;
            // f = share * p + (1 - share) * n, as near as possible; then what that mix does not explain.
            double share = dt / (dd + 1e-6), rest = 0, toP = 0, toN = 0;
            for (int i = 0; i < len; i++)
            {
                if (_blur[i] <= 6) continue;
                double d = p[i] - n[i], t = f[i] - n[i];
                rest += Math.Abs(t - share * d);
                toP += Math.Abs(f[i] - p[i]);
                toN += Math.Abs(t);
            }
            double near = Math.Min(toP, toN) / moving;
            rest /= moving;
            return (float)(Math.Max(0, 1 - rest / (near + 1e-3)) * Math.Min(1, Math.Max(0, Math.Min(share, 1 - share)) / 0.15));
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

    /// <summary>
    /// Passes on only the picked field of every pair of double-rate frames written to it. Writes may be any size;
    /// <paramref name="firstPair"/> is the frame (pair) number of the first frame written.
    /// </summary>
    public sealed class PickStream(Stream inner, int frameBytes, byte[] picks, long firstPair) : Stream
    {
        long _field = 2 * firstPair;
        int _pos;

        bool Keep => (int)(_field & 1) == (_field / 2 < picks.Length ? picks[_field / 2] : 0);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            while (buffer.Length > 0)
            {
                int take = Math.Min(buffer.Length, frameBytes - _pos);
                if (Keep) await inner.WriteAsync(buffer[..take], ct);
                buffer = buffer[take..];
                if ((_pos += take) == frameBytes) { _pos = 0; _field++; }
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count, default).GetAwaiter().GetResult();
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
