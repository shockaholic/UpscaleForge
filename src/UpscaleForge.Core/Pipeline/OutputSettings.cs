using UpscaleForge.Core.Media;

namespace UpscaleForge.Core.Pipeline;

public enum VideoCodec { ProRes422HQ, ProRes4444, FFV1, HevcLossless }
public enum VideoContainer { Mkv, Mov }
public enum ImageFormat { Png, Webp, Jpg }

public sealed class OutputSettings
{
    public ImageFormat ImageFormat { get; set; } = ImageFormat.Png;
    public VideoCodec VideoCodec { get; set; } = VideoCodec.ProRes422HQ;
    public VideoContainer Container { get; set; } = VideoContainer.Mkv;
    /// <summary>Frames per chunk for the ncnn engines; 0 = automatic (about 2 GB of frames on disk per stage).</summary>
    public int ChunkFrames { get; set; }
    /// <summary>Open finished videos in Vidz for the x265 / AV1 encode.</summary>
    public bool SendToVidz { get; set; }
    /// <summary>Final size: an <see cref="OutputResolution.Options"/> id ("model" = whatever the engine outputs).</summary>
    public string Resolution { get; set; } = OutputResolution.Model;
    public int CustomWidth { get; set; } = 1920;
    public int CustomHeight { get; set; } = 1080;
    public ResizeFit Fit { get; set; } = ResizeFit.Fit;
    /// <summary>Deinterlacing / inverse telecine before upscaling (videos only).</summary>
    public FieldMode Fields { get; set; } = FieldMode.Auto;
    /// <summary>Cancel shimmering rainbow colours before upscaling (see <see cref="RainbowFilter"/>; PAL video only).</summary>
    public bool RemoveRainbows { get; set; }
    /// <summary>Keep the clean field of each frame of PAL DVDs converted from NTSC by mixing fields (see <see cref="BlendRemover"/>).</summary>
    public bool RemoveBlends { get; set; }
    /// <summary>Join stair-stepped outlines into smooth lines before upscaling (see <see cref="LineSmoother"/>; videos only).</summary>
    public bool SmoothLines { get; set; }
    /// <summary>Videos: only the clean-up steps (fields, rainbows, blended frames, jagged lines) run, no upscaling; the result
    /// keeps the source's size and pixel aspect, ready for another upscaler.</summary>
    public bool CleanupOnly { get; set; }
    /// <summary>Film grain, added last (after upscaling, interpolation and the resize).</summary>
    public GrainSettings Grain { get; set; } = new();

    /// <summary>FFV1 and lossless HEVC are stored in MKV; MOV is only offered for ProRes.</summary>
    public VideoContainer EffectiveContainer => VideoCodec is VideoCodec.ProRes422HQ or VideoCodec.ProRes4444 ? Container : VideoContainer.Mkv;

    public string VideoExtension => EffectiveContainer == VideoContainer.Mov ? ".mov" : ".mkv";

    public string ImageExtension => ImageFormat switch { ImageFormat.Webp => ".webp", ImageFormat.Jpg => ".jpg", _ => ".png" };

    /// <summary>The -f value of the ncnn engines.</summary>
    public string EngineImageFormat => ImageFormat switch { ImageFormat.Webp => "webp", ImageFormat.Jpg => "jpg", _ => "png" };
}

/// <summary>Film grain for one segment: the job's textures, the output frame rate and the segment's first output frame.</summary>
public sealed record SegmentGrain(GrainPlates Plates, string FrameRate, long FirstFrame, int MaxFrames = -1);

public static class VideoCodecs
{
    public static string Label(VideoCodec c) => c switch
    {
        VideoCodec.ProRes422HQ => "ProRes 422 HQ (10-bit)",
        VideoCodec.ProRes4444 => "ProRes 4444 (10-bit)",
        VideoCodec.FFV1 => "FFV1 (lossless RGB)",
        VideoCodec.HevcLossless => "HEVC lossless (x265, RGB)",
        _ => c.ToString(),
    };

    /// <summary>True when the codec stores the engine's RGB frames as they are (no conversion to YUV).</summary>
    public static bool IsRgb(VideoCodec c) => c is VideoCodec.FFV1 or VideoCodec.HevcLossless;

    /// <summary>
    /// Pixel format of the lossless RGB codecs. 8-bit FFV1 is stored with an (opaque) fourth channel: without one it
    /// decodes to bgr0, which VLC 3 shows with its colour channels swapped, a green tint over the whole video. The RGB
    /// values are the same and the file grows by 2-3%. HEVC decodes to gbrp, which VLC shows correctly.
    /// </summary>
    public static string RgbFormat(VideoCodec codec, bool highBitDepth) =>
        highBitDepth ? "gbrp10le" : codec == VideoCodec.FFV1 ? "bgra" : "gbrp";

    /// <summary>YUV matrix of the source as an FFmpeg scale-filter name. Untagged video: HD and up is BT.709, SD is BT.601.</summary>
    public static string SourceMatrix(MediaInfo m) => m.ColorSpace switch
    {
        "bt709" => "bt709",
        "smpte170m" or "bt470bg" => "bt601",
        "bt2020nc" or "bt2020c" => "bt2020",
        _ => m.Height >= 720 || m.Width >= 1280 ? "bt709" : "bt601",
    };

    /// <summary>Matrix for the upscaled output: BT.2020 sources stay BT.2020, everything else becomes HD (BT.709).</summary>
    public static string OutputMatrix(MediaInfo m) => SourceMatrix(m) == "bt2020" ? "bt2020" : "bt709";

    /// <summary>
    /// Video filter + encoder options for one segment, reading the engine's RGB frames. With
    /// <paramref name="highBitDepth"/> (PyTorch's 16-bit output) the lossless RGB codecs store 10 bits per channel.
    /// With <paramref name="grain"/> the options start with the grain textures as extra inputs, so they must come right
    /// after the main input. <paramref name="head"/> are filters that run before everything else.
    /// With <paramref name="keepSdColour"/> (clean up only: the output stays SD) a BT.601 source keeps BT.601 and its own
    /// primaries, so programs that ignore the tags and assume BT.601 for SD still show the right colours.
    /// </summary>
    public static List<string> EncodeArgs(VideoCodec codec, MediaInfo src, bool highBitDepth = false,
        ResizePlan? resize = null, int inW = 0, int inH = 0, SegmentGrain? grain = null, string head = "", string transfer = "bt709",
        bool keepSdColour = false)
    {
        var matrix = OutputMatrix(src);
        var tag = matrix == "bt2020" ? "bt2020nc" : "bt709";
        var prim = matrix == "bt2020" ? "bt2020" : "bt709";
        if (keepSdColour && SourceMatrix(src) == "bt601")
        {
            bool pal = src.Height == 576 || src.Height != 480 && Math.Abs(src.Fps - 25) < 0.05;
            matrix = "bt601";
            tag = src.ColorSpace is "bt470bg" or "smpte170m" ? src.ColorSpace : pal ? "bt470bg" : "smpte170m";
            prim = Known(src.ColorPrimaries) ?? (pal ? "bt470bg" : "smpte170m");
            transfer = Known(src.ColorTransfer) ?? "smpte170m";
        }
        var sar = resize is { SquarePixels: true } ? "1" : src.SampleAspect.Replace(':', '/');
        var pre = resize?.Filter(inW, inH) is { } rf ? rf + "," : "";
        if (head.Length > 0) pre = head + "," + pre;
        var args = new List<string>();
        void Filters(string tail)
        {
            // Tags on the frames win over the encoder options below (PNG frames say sRGB, raw ones nothing), so set both.
            tail += $",setparams=color_primaries={prim}:color_trc={transfer}";
            if (grain is null) { args.AddRange(["-vf", pre + tail]); return; }
            args.AddRange(FilmGrain.Inputs(grain.Plates, grain.FrameRate));
            args.AddRange(["-filter_complex", FilmGrain.Graph(grain.Plates, pre, tail, grain.FirstFrame, grain.MaxFrames), "-map", "[vout]"]);
        }
        if (IsRgb(codec))
        {
            Filters($"setsar={sar},format={RgbFormat(codec, highBitDepth)}");
            args.AddRange(codec == VideoCodec.FFV1
                ? ["-c:v", "ffv1", "-level", "3", "-g", "1", "-slices", "16", "-slicecrc", "1"]
                : ["-c:v", "libx265", "-preset", "medium", "-x265-params", "lossless=1:log-level=error"]);
            args.AddRange(["-color_primaries", prim, "-color_trc", transfer, "-colorspace", "rgb"]);
        }
        else
        {
            bool hq = codec == VideoCodec.ProRes422HQ;
            Filters($"scale=out_color_matrix={matrix}:out_range=tv:flags=accurate_rnd+full_chroma_int,setsar={sar},format={(hq ? "yuv422p10le" : "yuv444p10le")}");
            args.AddRange(["-c:v", "prores_ks", "-profile:v", hq ? "3" : "4", "-vendor", "apl0"]);
            args.AddRange(["-color_primaries", prim, "-color_trc", transfer, "-colorspace", tag, "-color_range", "tv"]);
        }
        return args;
    }

    static string? Known(string tag) => tag is { Length: > 0 } and not "unknown" and not "unspecified" ? tag : null;
}
