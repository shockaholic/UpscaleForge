using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using UpscaleForge.Core.Media;
using UpscaleForge.Core.Processes;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.Core.Pipeline;

/// <summary>
/// Film grain added to the finished frames. Strengths are the grain's standard deviation in 8-bit levels (0-255);
/// sizes are pixels at 1080p and grow with the output size, so a look is the same at 1080p and 4K.
/// </summary>
public sealed class GrainSettings
{
    public bool Enabled { get; set; }
    /// <summary>Only add grain: no upscaling and no resize (for files that are already upscaled).</summary>
    public bool Only { get; set; }
    /// <summary>A <see cref="FilmGrain.Looks"/> id, or "custom" once a value below was changed by hand.</summary>
    public string Look { get; set; } = FilmGrain.DefaultLook;
    /// <summary>Percent applied to all three strengths.</summary>
    public int Amount { get; set; } = 100;
    public double ShadowStrength { get; set; } = 2.8;
    public double MidStrength { get; set; } = 2.4;
    public double HighlightStrength { get; set; } = 1.4;
    public double ShadowSize { get; set; } = 1.3;
    public double MidSize { get; set; } = 1.2;
    public double HighlightSize { get; set; } = 1.0;
    /// <summary>Brightness (0-255) where shadow grain starts and finishes turning into midtone grain.</summary>
    public int ShadowMixStart { get; set; } = 24;
    public int ShadowMixEnd { get; set; } = 56;
    /// <summary>Brightness where midtone grain starts and finishes turning into highlight grain.</summary>
    public int HighlightMixStart { get; set; } = 128;
    public int HighlightMixEnd { get; set; } = 160;
    /// <summary>0 = monochrome grain (brightness only), 100 = independent grain in red, green and blue.</summary>
    public int Color { get; set; }
    /// <summary>Another number gives another grain pattern with the same look.</summary>
    public int Seed { get; set; }

    /// <summary>True when the settings change any pixel.</summary>
    public bool HasEffect => Enabled && Amount > 0 && (ShadowStrength > 0 || MidStrength > 0 || HighlightStrength > 0);
    /// <summary>Grain on its own, without upscaling.</summary>
    public bool OnlyGrain => Enabled && Only;
}

/// <summary>A ready-made grain: strength and size for shadows, midtones and highlights. <paramref name="BestFor"/> is shown in the list of looks.</summary>
public sealed record GrainLook(string Id, string Label, string BestFor, string Description,
    double ShadowStrength = 0, double MidStrength = 0, double HighlightStrength = 0,
    double ShadowSize = 1, double MidSize = 1, double HighlightSize = 1, int Color = 0)
{
    public override string ToString() => Label;
}

/// <summary>The grain textures of one job (raw 16-bit frames in the work folder), at the job's final size.</summary>
public sealed record GrainPlates(string[] Files, int Width, int Height, GrainSettings Settings)
{
    public bool Rgb => Settings.Color > 0;
}

/// <summary>
/// Film grain with FFmpeg's own filters, so it works with every engine and codec and on every platform. It is the last
/// step before the encoder: after upscaling, interpolation (which would smear it) and the resize (which would soften it).
/// <list type="bullet">
/// <item>The app writes one texture of Gaussian noise per brightness zone, a little larger than the picture, with the
/// zone's strength and grain size baked in.</item>
/// <item>For every frame FFmpeg cuts the picture size out of the textures at a pseudo-random position that depends only
/// on the frame number, so a resumed job gets exactly the same grain as one that ran through.</item>
/// <item>The zones are blended by the picture's brightness (as GrainFactory3 does) and added in 16 bits. The grain fades
/// out over the last 8 levels before pure black and pure white, which keeps letterbox bars clean.</item>
/// </list>
/// </summary>
public static class FilmGrain
{
    public const string DefaultLook = "35mm", CustomLook = "custom";

    /// <summary>The textures are this much larger than the picture on each axis: 257 x 257 positions.</summary>
    const int Margin = 256;

    public static IReadOnlyList<GrainLook> Looks { get; } =
    [
        new("subtle", "Subtle", "Best for cartoons and anime; barely visible",
            "Very light, fine grain that takes the plastic look off flat colours and skin.", 1.6, 1.4, 0.8),
        new(DefaultLook, "35 mm film", "Best for live action; light film grain",
            "Fine film grain, a little stronger in the shadows. For cartoons if Subtle is too faint.", 2.8, 2.4, 1.4, 1.3, 1.2, 1.0),
        new("16mm", "16 mm film", "For a rough film look; clearly visible",
            "Coarser grain with a little colour, like 16 mm or fast film stock. Usually too much for cartoons.", 5, 4.2, 2.6, 1.9, 1.7, 1.4, 15),
        new("vintage", "Heavy / vintage", "For old or low-light footage; strong",
            "Strong, coarse grain with some colour. Too much for cartoons.", 8, 7, 4.5, 2.4, 2.1, 1.8, 25),
        new("even", "Even noise", "Closest to Hybrid's Add Grain",
            "The same fine noise at every brightness, so it shows more in bright, flat areas than the film looks.", 2.5, 2.5, 2.5),
        new(CustomLook, "Custom", "Your own values, set under Fine-tune", "Your own values."),
    ];

    public static GrainLook Get(string id) => Looks.FirstOrDefault(l => l.Id == id) ?? Looks.First(l => l.Id == DefaultLook);

    /// <summary>Copies a look's values into the settings; "custom" keeps the current ones.</summary>
    public static void ApplyLook(GrainSettings s, string id)
    {
        var l = Get(id);
        s.Look = l.Id;
        if (l.Id == CustomLook) return;
        (s.ShadowStrength, s.MidStrength, s.HighlightStrength) = (l.ShadowStrength, l.MidStrength, l.HighlightStrength);
        (s.ShadowSize, s.MidSize, s.HighlightSize) = (l.ShadowSize, l.MidSize, l.HighlightSize);
        s.Color = l.Color;
        (s.ShadowMixStart, s.ShadowMixEnd, s.HighlightMixStart, s.HighlightMixEnd) = (24, 56, 128, 160);
    }

    static string Num(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>File name tag: "grain-35mm", "grain-35mm-150" (amount), "grain-4-3-2" (custom strengths).</summary>
    public static string Tag(GrainSettings s)
    {
        if (s.Look != CustomLook) return $"grain-{s.Look}" + (s.Amount == 100 ? "" : $"-{s.Amount}");
        string N(double v) => (v * s.Amount / 100).ToString("0.#", CultureInfo.InvariantCulture);
        return $"grain-{N(s.ShadowStrength)}-{N(s.MidStrength)}-{N(s.HighlightStrength)}";
    }

    public static string Describe(GrainSettings s)
    {
        string N(double v) => Num(v * s.Amount / 100);
        return $"{Get(s.Look).Label}, {s.Amount}%: shadows / midtones / highlights strength {N(s.ShadowStrength)} / {N(s.MidStrength)} / {N(s.HighlightStrength)}, " +
               $"size {Num(s.ShadowSize)} / {Num(s.MidSize)} / {Num(s.HighlightSize)}" + (s.Color > 0 ? $", colour {s.Color}%" : "");
    }

    // ------------------------------------------------------------------ textures

    /// <summary>Output size relative to 1080p. Wide pictures count by their width (3840x1600 is 4K), portrait ones by the short side.</summary>
    public static double SizeFactor(int w, int h) => Math.Max(Math.Min(w, h), Math.Max(w, h) * 9 / 16.0) / 1080;

    /// <summary>Gaussian blur (standard deviation in pixels) that turns single-pixel noise into grains about <paramref name="size"/> pixels wide.</summary>
    public static double BlurFor(double size) => size <= 1 ? 0 : 0.5 * Math.Sqrt(size * size - 1);

    /// <summary>Writes the textures for a <paramref name="w"/> x <paramref name="h"/> output into <paramref name="dir"/>; null when the grain has no effect.</summary>
    public static async Task<GrainPlates?> PrepareAsync(GrainSettings s, int w, int h, string dir, CancellationToken ct)
    {
        if (!s.HasEffect) return null;
        var zones = new[] { (s.ShadowStrength, s.ShadowSize), (s.MidStrength, s.MidSize), (s.HighlightStrength, s.HighlightSize) };
        var files = new string[3];
        var written = new Dictionary<(double, double), string>();
        for (int i = 0; i < 3; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (!written.TryGetValue(zones[i], out var file))
            {
                file = Path.Combine(dir, $"grain-{i}.raw");
                var (strength, size) = zones[i];
                var data = await Task.Run(() => Texture(w + Margin, h + Margin, strength * s.Amount / 100, size * SizeFactor(w, h), s.Color, s.Seed), ct);
                await using var f = File.Create(file);
                foreach (var plane in data) f.Write(MemoryMarshal.AsBytes<ushort>(plane));
                written[zones[i]] = file;
            }
            files[i] = file;
        }
        return new GrainPlates(files, w, h, s);
    }

    /// <summary>
    /// One plane (monochrome) or three (green, blue, red) of noise around 32768. Every zone starts from the same
    /// noise, so blending two zones does not average the grain away.
    /// </summary>
    public static ushort[][] Texture(int w, int h, double strength, double size, int color, int seed)
    {
        double blur = BlurFor(size), c = Math.Clamp(color, 0, 100) / 100.0;
        var mono = c < 1 ? Noise(w, h, blur, (ulong)(uint)seed * 8) : [];
        if (c <= 0) return [ToPlane(mono, null, 1, 0, strength)];
        // Shares keep the overall strength per channel whatever the colour amount.
        return Enumerable.Range(1, 3).Select(p =>
            ToPlane(mono, Noise(w, h, blur, (ulong)(uint)seed * 8 + (ulong)p), Math.Sqrt(1 - c * c), c, strength)).ToArray();
    }

    static ushort[] ToPlane(float[] mono, float[]? own, double monoShare, double ownShare, double strength)
    {
        var plane = new ushort[own?.Length ?? mono.Length];
        float a = (float)(monoShare * strength * 257), b = (float)(ownShare * strength * 257);
        Parallel.For(0, (plane.Length + 65535) / 65536, block =>
        {
            int end = Math.Min(plane.Length, (block + 1) * 65536);
            for (int i = block * 65536; i < end; i++)
            {
                float v = (mono.Length > 0 ? mono[i] * a : 0) + (own is null ? 0 : own[i] * b);
                plane[i] = (ushort)Math.Clamp(MathF.Round(32768 + v), 0, 65535);
            }
        });
        return plane;
    }

    /// <summary>Gaussian noise blurred to the grain size, scaled back to mean 0 and standard deviation 1.</summary>
    static float[] Noise(int w, int h, double blur, ulong seed)
    {
        var a = new float[w * h];
        Parallel.For(0, h, y =>
        {
            // SplitMix64 per row: the same noise on every platform and .NET version, whatever the thread count.
            ulong state = (seed + 1) * 0x9E3779B97F4A7C15UL ^ ((ulong)y + 1) * 0xD1B54A32D192ED03UL;
            double Next()
            {
                ulong z = state += 0x9E3779B97F4A7C15UL;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                return ((z ^ (z >> 31)) >> 11) * (1.0 / (1UL << 53));
            }
            var row = a.AsSpan(y * w, w);
            for (int x = 0; x < w; x += 2)
            {
                double r = Math.Sqrt(-2 * Math.Log(1 - Next())), t = 2 * Math.PI * Next();
                row[x] = (float)(r * Math.Cos(t));
                if (x + 1 < w) row[x + 1] = (float)(r * Math.Sin(t));
            }
        });
        if (blur > 0.05) a = Blur(a, w, h, blur);

        var sums = new (double Sum, double Squares)[h];
        Parallel.For(0, h, y =>
        {
            double sum = 0, sq = 0;
            foreach (var v in a.AsSpan(y * w, w)) { sum += v; sq += (double)v * v; }
            sums[y] = (sum, sq);
        });
        double mean = sums.Sum(s => s.Sum) / a.Length, std = Math.Sqrt(Math.Max(1e-12, sums.Sum(s => s.Squares) / a.Length - mean * mean));
        float m = (float)mean, k = (float)(1 / std);
        Parallel.For(0, h, y => { foreach (ref var v in a.AsSpan(y * w, w)) v = (v - m) * k; });
        return a;
    }

    /// <summary>Separable Gaussian blur that wraps around the edges.</summary>
    static float[] Blur(float[] src, int w, int h, double sigma)
    {
        int r = Math.Min((int)Math.Ceiling(sigma * 3), Math.Min(w, h) - 1);
        var kernel = Enumerable.Range(-r, 2 * r + 1).Select(i => (float)Math.Exp(-i * i / (2 * sigma * sigma))).ToArray();

        static void AddScaled(ReadOnlySpan<float> from, Span<float> to, float k)
        {
            int i = 0;
            var vk = new Vector<float>(k);
            for (; i <= to.Length - Vector<float>.Count; i += Vector<float>.Count)
                (new Vector<float>(from[i..]) * vk + new Vector<float>(to[i..])).CopyTo(to[i..]);
            for (; i < to.Length; i++) to[i] += from[i] * k;
        }

        var tmp = new float[src.Length];
        Parallel.For(0, h, () => new float[w + 2 * r], (y, _, pad) =>
        {
            var row = src.AsSpan(y * w, w);
            row[^r..].CopyTo(pad);
            row.CopyTo(pad.AsSpan(r));
            row[..r].CopyTo(pad.AsSpan(r + w));
            for (int i = 0; i < kernel.Length; i++) AddScaled(pad.AsSpan(i, w), tmp.AsSpan(y * w, w), kernel[i]);
            return pad;
        }, _ => { });
        var dst = new float[src.Length];
        Parallel.For(0, h, y =>
        {
            for (int i = 0; i < kernel.Length; i++) AddScaled(tmp.AsSpan((y + i - r + h) % h * w, w), dst.AsSpan(y * w, w), kernel[i]);
        });
        return dst;
    }

    // ------------------------------------------------------------------ FFmpeg

    /// <summary>The textures as FFmpeg inputs 1-3, at the main input's frame rate.</summary>
    public static List<string> Inputs(GrainPlates p, string frameRate) => p.Files.SelectMany(f => new[]
    {
        "-f", "rawvideo", "-pixel_format", p.Rgb ? "gbrp16le" : "gray16le", "-video_size", $"{p.Width + Margin}x{p.Height + Margin}",
        "-framerate", frameRate, "-i", f,
    }).ToList();

    /// <summary>
    /// The filter graph from input 0 to [vout]: <paramref name="head"/> (filters giving the final-size picture, or ""),
    /// the grain, then <paramref name="tail"/> (conversion for the encoder). <paramref name="firstFrame"/> is the output
    /// frame number of the first frame, so every segment continues the grain of the one before. <paramref name="maxFrames"/>
    /// ends the textures after that many frames (-1 = never): with endless ones FFmpeg never stops when input 0 turns out to be empty.
    /// </summary>
    public static string Graph(GrainPlates p, string head, string tail, long firstFrame, int maxFrames = -1)
    {
        var s = p.Settings;
        string Offset(double phase) =>
            $"floor({Margin + 1}*mod(abs(sin((n+{firstFrame})*12.9898+{Num(phase)})*43758.5453),1))";
        string Texture(int i) =>
            $"[{i}:v]loop={maxFrames}:1,setpts=N,crop={p.Width}:{p.Height}:'{Offset(1.3 + s.Seed % 1000)}':'{Offset(7.7 + s.Seed % 1000)}'[p{i}]";
        // Weight of the next zone (0..65535) by brightness in 8-bit levels.
        string planes = p.Rgb ? "gbrp16le" : "gray16le";
        string Mask(string level) => $"lut=c0='65535*clip({level},0,1)'" + (p.Rgb ? "," + ToRgb : "");
        string Ramp(int start, int end) => $"(val/257-{start})/{Math.Max(1, end - start)}";
        if (head.Length > 0 && !head.EndsWith(',')) head += ",";
        return string.Join(';',
            $"[0:v:0]{head}format=gbrp16le,split[main][forluma]",
            "[forluma]colorchannelmixer=gr=.2126:gg=.7152:gb=.0722,extractplanes=g,split=4[l1][l2][l3][l4]",
            $"[l1]{Mask(Ramp(s.ShadowMixStart, s.ShadowMixEnd))}[mid]",
            $"[l2]{Mask(Ramp(s.HighlightMixStart, s.HighlightMixEnd))}[high]",
            $"[l3]{Mask("min(val/257,255-val/257)/8")}[edge]",
            $"[l4]lut=c0=32768{(p.Rgb ? "," + ToRgb : "")}[none]",
            Texture(1), Texture(2), Texture(3),
            "[p1][p2][mid]maskedmerge[g1]",
            "[g1][p3][high]maskedmerge[g2]",
            $"[none][g2][edge]maskedmerge,format={planes}{(p.Rgb ? "" : "," + ToRgb)}[grain]",
            $"[main][grain]blend=all_mode=grainmerge:shortest=1,{tail}[vout]");
    }

    /// <summary>One gray plane copied to green, blue and red (a pixel format conversion could shift the levels).</summary>
    const string ToRgb = "mergeplanes=map0s=0:map0p=0:map1s=0:map1p=0:map2s=0:map2p=0:format=gbrp16le";

    /// <summary>Adds grain to an image: <paramref name="input"/> may be <paramref name="output"/>, whose extension sets the format.</summary>
    public static async Task ApplyToImageAsync(string input, string output, GrainSettings s, string tempRoot, Action<string> log, CancellationToken ct)
    {
        var info = await MediaProbe.ProbeAsync(input, ct);
        if (info.Width <= 0 || info.Height <= 0) throw new InvalidOperationException("FFmpeg cannot read this image.");
        var ext = Path.GetExtension(output).ToLowerInvariant();
        bool alpha = TorchImageUpscaler.HasAlpha(info.PixFmt) && ext is not (".jpg" or ".jpeg");
        bool deep = TorchImageUpscaler.IsDeep(info.PixFmt);
        string pixFmt = ext switch
        {
            ".jpg" or ".jpeg" => "yuvj444p",
            ".webp" => "bgra",
            _ => alpha ? (deep ? "rgba64be" : "rgba") : (deep ? "rgb48be" : "rgb24"),
        };
        var work = AppPaths.Ensure(Path.Combine(tempRoot, "grain-" + Guid.NewGuid().ToString("N")[..10]));
        var tmp = output + ".grain" + ext;
        try
        {
            var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error", "-i", input };
            if (await PrepareAsync(s, info.Width, info.Height, work, ct) is { } plates)
            {
                args.AddRange(Inputs(plates, "25"));
                var graph = alpha
                    // The grain goes on the colours only; the alpha plane is put back as it was.
                    ? Graph(plates, "", $"format={(deep ? "rgba64le" : "rgba")}", 0).Replace("[vout]", "[color]") +
                      $";[0:v:0]format={(deep ? "rgba64le" : "rgba")},alphaextract[alpha];[color][alpha]alphamerge,format={pixFmt}[vout]"
                    : Graph(plates, "", $"format={pixFmt}", 0);
                args.AddRange(["-filter_complex", graph, "-map", "[vout]"]);
                log($"Film grain: {Describe(s)}");
            }
            else args.AddRange(["-map", "0:v:0", "-vf", $"format={pixFmt}"]);
            args.AddRange(["-sws_flags", "accurate_rnd+full_chroma_int", "-frames:v", "1"]);
            args.AddRange(ext switch
            {
                ".jpg" or ".jpeg" => ["-c:v", "mjpeg", "-q:v", "2"],
                ".webp" => ["-c:v", "libwebp", "-lossless", "1", "-compression_level", "4"],
                _ => ["-c:v", "png"],
            });
            args.AddRange(["-update", "1", "-y", tmp]);
            await Upscaler.RunToolAsync(new ProcessSpec { FileName = ToolManager.Require(ToolCatalog.FFmpeg), Args = args }, "FFmpeg (film grain)", log, ct);
            File.Move(tmp, output, true);
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
            try { Directory.Delete(work, true); } catch { }
        }
    }
}
