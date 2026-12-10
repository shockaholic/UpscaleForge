using System.Runtime.InteropServices;
using UpscaleForge.Core.Media;

namespace UpscaleForge.Core.Pipeline;

/// <summary>
/// Removes the shimmering rainbow colours (cross-colour) of PAL DVDs that were made from an NTSC composite master, before
/// upscaling. On such discs a rainbow's colour reverses every 4 fields, so averaging a frame's colour with that of the
/// frames 4 fields before and after cancels it. Only done where the picture is still: moving parts keep their own colour
/// (and their rainbows). Brightness is never touched, so lines stay as sharp as they were.
/// Every output frame depends only on the frames <see cref="Step"/> before and after it, so a resumed job that starts
/// decoding that much earlier gives exactly the same frames.
/// </summary>
public sealed class RainbowFilter
{
    /// <summary>
    /// How many frames 4 fields are after <paramref name="fields"/> ran on <paramref name="source"/> (as probed);
    /// 0 = the rhythm is not known for this video, so the filter cannot be used.
    /// </summary>
    public static int StepFor(MediaInfo source, FieldPlan fields) => fields.Mode switch
    {
        FieldMode.DeinterlaceDouble when IsRate(source, 25) => 4,
        FieldMode.Deinterlace when IsRate(source, 25) => 2,
        FieldMode.Off when IsRate(source, 50) => 4,     // already deinterlaced to double rate
        _ => 0,
    };

    static bool IsRate(MediaInfo m, double fps) => Math.Abs(m.Fps - fps) < 0.02;

    /// <summary>YUV format the filter works on: the source's chroma resolution, in 10 bits so averages are not rounded away.</summary>
    public static string PixelFormat(MediaInfo m) => m.PixFmt.Contains("444") ? "yuv444p10le" : m.PixFmt.Contains("422") ? "yuv422p10le" : "yuv420p10le";

    /// <summary>Bytes of one raw frame in <paramref name="pixelFormat"/> (one of <see cref="PixelFormat"/>'s).</summary>
    public static int FrameSize(int width, int height, string pixelFormat)
    {
        var (sx, sy) = pixelFormat switch { "yuv420p10le" => (2, 2), "yuv422p10le" => (2, 1), "yuv444p10le" => (1, 1), _ => throw new ArgumentException(pixelFormat) };
        return (width * height + 2 * ((width + sx - 1) / sx) * ((height + sy - 1) / sy)) * 2;
    }

    sealed class Frame
    {
        public required byte[] Data;
        /// <summary>8-bit levels: luma at chroma size, U and V, and U and V blurred widely.</summary>
        public required float[] Luma, U, V, WideU, WideV;
        /// <summary>Where this frame shows the same picture as the one Step later (0-1).</summary>
        public float[]? StillNext;
    }

    readonly int _w, _h, _cw, _ch, _sx, _sy;
    readonly float[] _a, _b;

    public int Step { get; }
    public int FrameBytes { get; }

    public RainbowFilter(int width, int height, string pixelFormat, int step)
    {
        (_w, _h, Step) = (width, height, step);
        (_sx, _sy) = pixelFormat switch { "yuv420p10le" => (2, 2), "yuv422p10le" => (2, 1), "yuv444p10le" => (1, 1), _ => throw new ArgumentException(pixelFormat) };
        (_cw, _ch) = ((width + _sx - 1) / _sx, (height + _sy - 1) / _sy);
        FrameBytes = FrameSize(width, height, pixelFormat);
        (_a, _b) = (new float[_cw * _ch], new float[_cw * _ch]);
    }

    /// <summary>
    /// Filters raw frames from <paramref name="input"/> to <paramref name="output"/> until the input ends. The first
    /// <paramref name="skip"/> frames are only there as context for the ones after them and are not written.
    /// </summary>
    public async Task RunAsync(Stream input, Stream output, long skip, CancellationToken ct)
    {
        var window = new List<Frame>(2 * Step + 1);     // consecutive frames; the next to write is window[at]
        int at = 0;
        long index = 0;
        var result = new byte[FrameBytes];

        async Task WriteNextAsync()
        {
            var now = window[at];
            var before = at >= Step ? window[at - Step] : null;
            var after = at + Step < window.Count ? window[at + Step] : null;
            if (index++ >= skip)
            {
                Clean(now, before, after, result);
                await output.WriteAsync(result, ct);
            }
            if (at == Step) window.RemoveAt(0); else at++;
        }

        while (true)
        {
            var data = new byte[FrameBytes];
            if (await input.ReadAtLeastAsync(data, FrameBytes, false, ct) < FrameBytes) break;
            window.Add(Prepare(data));
            if (window.Count > at + Step) await WriteNextAsync();
        }
        while (at < window.Count) await WriteNextAsync();
    }

    Frame Prepare(byte[] data)
    {
        var px = MemoryMarshal.Cast<byte, ushort>(data);
        int n = _cw * _ch;
        var f = new Frame { Data = data, Luma = new float[n], U = new float[n], V = new float[n], WideU = new float[n], WideV = new float[n] };
        for (int y = 0; y < _ch; y++)
            for (int x = 0; x < _cw; x++)
            {
                int sum = 0;
                for (int j = 0; j < _sy; j++)
                    for (int i = 0; i < _sx; i++)
                        sum += px[Math.Min(y * _sy + j, _h - 1) * _w + Math.Min(x * _sx + i, _w - 1)];
                f.Luma[y * _cw + x] = sum / (4f * _sx * _sy);
            }
        var chroma = px[(_w * _h)..];
        for (int i = 0; i < n; i++) (f.U[i], f.V[i]) = (chroma[i] / 4f, chroma[n + i] / 4f);
        Blur(f.U, f.WideU, 10, 5);
        Blur(f.V, f.WideV, 10, 5);
        return f;
    }

    void Clean(Frame now, Frame? before, Frame? after, byte[] result)
    {
        Buffer.BlockCopy(now.Data, 0, result, 0, FrameBytes);
        if (after is not null) now.StillNext = Stillness(now, after);
        var wb = before is null ? null : before.StillNext ??= Stillness(before, now);
        var wa = after is null ? null : now.StillNext;
        if (wb is null && wa is null) return;
        int n = _cw * _ch;
        var chroma = MemoryMarshal.Cast<byte, ushort>(result.AsSpan())[(_w * _h)..];
        for (int i = 0; i < n; i++)
        {
            float b = wb?[i] ?? 0, a = wa?[i] ?? 0;
            // Both neighbours still: a quarter each. Only one: half, which cancels the rainbow as well.
            float share = 0.5f / Math.Max(a + b, 1);
            float u = now.U[i], v = now.V[i], du = 0, dv = 0;
            if (b > 0) { du += b * (before!.U[i] - u); dv += b * (before.V[i] - v); }
            if (a > 0) { du += a * (after!.U[i] - u); dv += a * (after.V[i] - v); }
            chroma[i] = (ushort)MathF.Round((u + share * du) * 4);
            chroma[n + i] = (ushort)MathF.Round((v + share * dv) * 4);
        }
    }

    /// <summary>1 where two frames show the same picture, 0 where something moved, with soft borders.</summary>
    float[] Stillness(Frame p, Frame q)
    {
        int n = _cw * _ch;
        for (int i = 0; i < n; i++) _a[i] = MathF.Abs(p.Luma[i] - q.Luma[i]);
        Blur(_a, _b, 2, 2);
        for (int i = 0; i < n; i++)
        {
            // Colour that moves at the same brightness is judged on the wide blur, where the rainbows themselves average out.
            float colour = Math.Max(MathF.Abs(p.WideU[i] - q.WideU[i]), MathF.Abs(p.WideV[i] - q.WideV[i]));
            _a[i] = Math.Clamp(Math.Max((_b[i] - 2.5f) / 3, (colour - 4) / 4), 0, 1);
        }
        Grow(_a, _b, 2);
        var still = new float[n];
        Blur(_b, still, 1, 1);
        for (int i = 0; i < n; i++) still[i] = Math.Clamp(1 - still[i], 0, 1);
        return still;
    }

    /// <summary>Position mirrored at the picture's edge.</summary>
    static int Mirror(int i, int n)
    {
        if (n == 1) return 0;
        while (i < 0 || i >= n) i = i < 0 ? -i : 2 * n - 2 - i;
        return i;
    }

    /// <summary>Average over a (2 rx + 1) x (2 ry + 1) box.</summary>
    void Blur(float[] src, float[] dst, int rx, int ry)
    {
        var sums = new double[_cw];
        for (int y = -ry; y <= ry; y++)
        {
            int row = Mirror(y, _ch) * _cw;
            for (int x = 0; x < _cw; x++) sums[x] += src[row + x];
        }
        double scale = 1.0 / ((2 * rx + 1) * (2 * ry + 1));
        for (int y = 0; y < _ch; y++)
        {
            double sum = 0;
            for (int x = -rx; x <= rx; x++) sum += sums[Mirror(x, _cw)];
            for (int x = 0; x < _cw; x++)
            {
                dst[y * _cw + x] = (float)(sum * scale);
                sum += sums[Mirror(x + rx + 1, _cw)] - sums[Mirror(x - rx, _cw)];
            }
            int add = Mirror(y + ry + 1, _ch) * _cw, drop = Mirror(y - ry, _ch) * _cw;
            for (int x = 0; x < _cw; x++) sums[x] += src[add + x] - src[drop + x];
        }
    }

    /// <summary>The largest value within <paramref name="r"/> pixels each way.</summary>
    void Grow(float[] src, float[] dst, int r)
    {
        var rows = new float[src.Length];
        for (int y = 0; y < _ch; y++)
            for (int x = 0; x < _cw; x++)
            {
                float m = 0;
                for (int i = Math.Max(0, x - r); i <= Math.Min(_cw - 1, x + r); i++) m = Math.Max(m, src[y * _cw + i]);
                rows[y * _cw + x] = m;
            }
        Array.Clear(dst);
        for (int y = 0; y < _ch; y++)
            for (int j = Math.Max(0, y - r); j <= Math.Min(_ch - 1, y + r); j++)
                for (int x = 0; x < _cw; x++) dst[y * _cw + x] = Math.Max(dst[y * _cw + x], rows[j * _cw + x]);
    }
}
