using System.Globalization;
using System.Text.Json;
using UpscaleForge.Core.Processes;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.Core.Media;

public enum MediaKind { Image, Video, Unknown }

public sealed class SubtitleInfo
{
    public int Index { get; init; }          // absolute stream index in the source
    public string Codec { get; init; } = "";
    /// <summary>Text subtitles can be converted to mov_text; bitmap ones (PGS, VobSub) cannot go into MOV.</summary>
    public bool IsText => Codec is "subrip" or "srt" or "ass" or "ssa" or "mov_text" or "webvtt" or "text";
}

public sealed class MediaInfo
{
    public string Path { get; init; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    /// <summary>Frame rate as a rational string for FFmpeg ("24000/1001").</summary>
    public string FrameRate { get; set; } = "25/1";
    public double Fps { get; set; } = 25;
    /// <summary>ffprobe's r_frame_rate (the field or base rate); differs from <see cref="FrameRate"/> for soft telecine.</summary>
    public string RFrameRate { get; set; } = "";
    /// <summary>The rate came from the MKV's frame count tags, because ffprobe reported the field rate (see MediaProbe).</summary>
    public bool RateFromTags { get; set; }
    public double Duration { get; set; }
    public long FrameCountEstimate { get; set; }
    public string PixFmt { get; set; } = "";
    public string ColorSpace { get; set; } = "";
    public string ColorTransfer { get; set; } = "";
    public string ColorPrimaries { get; set; } = "";
    public string SampleAspect { get; set; } = "1:1";
    /// <summary>Where the colour samples sit (ffprobe's chroma_location: left, center...), or empty when the stream does not say.</summary>
    public string ChromaLocation { get; set; } = "";
    /// <summary>ffprobe's field_order: progressive, tt, bb, tb, bt, or empty when the stream does not say.</summary>
    public string FieldOrder { get; set; } = "";
    /// <summary>Container (ffprobe format_name, e.g. "mov,mp4,m4a,3gp,3g2,mj2", "matroska,webm", "mpeg").</summary>
    public string FormatName { get; set; } = "";
    /// <summary>The container's and the video stream's first timestamp; FFmpeg seeks relative to the container's.</summary>
    public double FormatStart { get; set; }
    public double VideoStart { get; set; }
    /// <summary>MP4/MOV and MKV have an index, so FFmpeg's input seek lands on the exact frame; others (MPEG-PS/TS, AVI...) are approximate.</summary>
    public bool ExactSeek => FormatName.StartsWith("mov,") || FormatName.StartsWith("matroska");
    public bool IsInterlaced => FieldOrder is "tt" or "bb" or "tb" or "bt";

    /// <summary>Width / height of one pixel (DVD and DV sources are not square).</summary>
    public double PixelAspect => MediaProbe.Rate(SampleAspect.Replace(':', '/')) ?? 1;

    public string ScanLabel => FieldOrder switch
    {
        "tt" or "tb" => "interlaced, top field first",
        "bb" or "bt" => "interlaced, bottom field first",
        "progressive" => "progressive",
        _ => "scan type not flagged",
    };
    public string VideoCodec { get; set; } = "";
    public List<string> AudioCodecs { get; } = [];
    public List<SubtitleInfo> Subtitles { get; } = [];
    public int AttachmentCount { get; set; }
    public int ChapterCount { get; set; }

    public bool IsHdr => ColorTransfer is "smpte2084" or "arib-std-b67";

    /// <summary>A shallow copy (the track lists are shared), for describing the frames after deinterlacing / IVTC.</summary>
    public MediaInfo Copy() => (MediaInfo)MemberwiseClone();

    public string Summary =>
        $"{Width}x{Height}" + (Duration > 0 ? $", {Fps:0.###} fps, {TimeSpan.FromSeconds(Duration):hh\\:mm\\:ss}" : "")
        + (AudioCodecs.Count > 0 ? $", {AudioCodecs.Count} audio" : "")
        + (Subtitles.Count > 0 ? $", {Subtitles.Count} subs" : "")
        + (ChapterCount > 0 ? $", {ChapterCount} chapters" : "");
}

public static class MediaProbe
{
    static readonly string[] ImageExt = [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tga", ".tif", ".tiff", ".heic", ".gif"];
    static readonly string[] VideoExt = [".mp4", ".mkv", ".mov", ".m4v", ".avi", ".webm", ".ts", ".m2ts", ".mts", ".mpg", ".mpeg", ".wmv", ".flv", ".vob", ".y4m"];

    /// <summary>Image formats the ncnn engines read directly; others are converted to PNG first.</summary>
    public static bool EngineReadsDirectly(string path) =>
        System.IO.Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp";

    public static MediaKind KindOf(string path)
    {
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (ImageExt.Contains(ext)) return MediaKind.Image;
        if (VideoExt.Contains(ext)) return MediaKind.Video;
        return MediaKind.Unknown;
    }

    public static bool IsSupported(string path) => KindOf(path) != MediaKind.Unknown;

    public static async Task<MediaInfo> ProbeAsync(string path, CancellationToken ct = default)
    {
        var ffprobe = ToolManager.FFprobePath() ?? throw new FileNotFoundException("ffprobe is not installed. Open Tools and install FFmpeg.");
        path = System.IO.Path.GetFullPath(path);
        var r = await ProcessRunner.CaptureAsync(new()
        {
            FileName = ffprobe,
            Args = ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", "-show_chapters", path],
        }, ct, 60_000);
        if (!r.Success) throw new InvalidOperationException("ffprobe could not read the file:\n" + r.Output.Trim());
        // stdout (the JSON) comes first; decoder warnings some DVDs cause ("ignoring pic cod ext") follow it.
        var json = r.Output[r.Output.IndexOf('{')..(r.Output.LastIndexOf('}') + 1)];
        var info = Parse(path, json);
        // The same MKV misreading as FrameRateFromTags corrects, in files without the muxer's tags: count the frames instead.
        if (info is { RateFromTags: false, VideoCodec: "mpeg2video", Duration: > 0 } && info.FormatName.StartsWith("matroska")
            && info.FrameRate.Split('/') is not [_, "1" or "1001"] && await MeasureFpsAsync(path, 0, ct) is { } real
            && Math.Abs(info.Fps / real - 2) < 0.02 && StandardRates.FirstOrDefault(r => Math.Abs(r.Fps - real) < 0.1) is { Rate: not null } std)
        {
            (info.FrameRate, info.Fps, info.RateFromTags) = (std.Rate, std.Fps, true);
            info.FrameCountEstimate = (long)Math.Round(info.Duration * std.Fps);
        }
        return info;
    }

    /// <summary>Frames per second counted over 20 seconds from <paramref name="start"/>, whatever the headers say (null when it cannot be told).</summary>
    public static async Task<double?> MeasureFpsAsync(string path, double start, CancellationToken ct = default)
    {
        if (ToolManager.FFprobePath() is not { } ffprobe) return null;
        var r = await ProcessRunner.CaptureAsync(new()
        {
            FileName = ffprobe,
            Args = ["-v", "error", "-select_streams", "v:0", "-read_intervals", $"{Math.Max(0, start).ToString("0.###", CultureInfo.InvariantCulture)}%+20",
                "-show_entries", "packet=pts_time", "-of", "csv=p=0", path],
        }, ct, 60_000);
        return CountFps(r.Output);
    }

    /// <summary>The rate of a list of timestamps, one per line. Out-of-order ones (B-frames) are fine.</summary>
    public static double? CountFps(string lines)
    {
        var t = lines.Split('\n').Select(l => double.TryParse(l.Trim().TrimEnd(','), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN)
            .Where(v => !double.IsNaN(v)).ToList();
        if (t.Count < 48) return null;
        double span = t.Max() - t.Min();
        return span > 1 ? (t.Count - 1) / span : null;
    }

    public static MediaInfo Parse(string path, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var info = new MediaInfo { Path = path };
        bool haveVideo = false;
        if (root.TryGetProperty("streams", out var streams))
            foreach (var s in streams.EnumerateArray())
            {
                var type = Str(s, "codec_type");
                var codec = Str(s, "codec_name");
                int index = s.TryGetProperty("index", out var ix) ? ix.GetInt32() : 0;
                bool attachedPic = s.TryGetProperty("disposition", out var d) && d.TryGetProperty("attached_pic", out var ap) && ap.GetInt32() == 1;
                switch (type)
                {
                    case "video" when !haveVideo && !attachedPic:
                        haveVideo = true;
                        info.VideoCodec = codec;
                        info.Width = Int(s, "width");
                        info.Height = Int(s, "height");
                        info.PixFmt = Str(s, "pix_fmt");
                        info.ColorSpace = Str(s, "color_space");
                        info.ColorTransfer = Str(s, "color_transfer");
                        info.ColorPrimaries = Str(s, "color_primaries");
                        info.ChromaLocation = Str(s, "chroma_location");
                        info.FieldOrder = Str(s, "field_order");
                        if (Dbl(s, "start_time") is { } vs) info.VideoStart = vs;
                        if (Str(s, "sample_aspect_ratio") is { Length: > 0 } sar && sar != "0:1") info.SampleAspect = sar;
                        info.RFrameRate = Str(s, "r_frame_rate");
                        var rate = Str(s, "avg_frame_rate");
                        if (Rate(rate) is not > 0) rate = Str(s, "r_frame_rate");
                        if (Rate(rate) is > 0 and var fps) { info.FrameRate = rate; info.Fps = fps; }
                        if (Rotation(s) is 90 or 270 or -90 or -270) (info.Width, info.Height) = (info.Height, info.Width);
                        if (long.TryParse(Str(s, "nb_frames"), out var nb) && nb > 0) info.FrameCountEstimate = nb;
                        if (double.TryParse(Str(s, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var vd)) info.Duration = vd;
                        if (SoftTelecineFromTags(codec, info.RFrameRate, s) is { } film)
                        {
                            (info.FrameRate, info.Fps, info.FrameCountEstimate) = ("24000/1001", 24000 / 1001.0, film.Frames);
                            if (info.Duration <= 0) info.Duration = film.Seconds;
                        }
                        else if (FrameRateFromTags(info.Fps, s) is { } tagged)
                        {
                            (info.FrameRate, info.Fps, info.FrameCountEstimate) = (tagged.Rate, tagged.Fps, tagged.Frames);
                            info.RateFromTags = true;
                            if (info.Duration <= 0) info.Duration = tagged.Seconds;
                        }
                        break;
                    case "audio":
                        info.AudioCodecs.Add(codec);
                        break;
                    case "subtitle":
                        info.Subtitles.Add(new SubtitleInfo { Index = index, Codec = codec });
                        break;
                    case "attachment":
                        info.AttachmentCount++;
                        break;
                }
            }
        if (root.TryGetProperty("format", out var f0))
        {
            info.FormatName = Str(f0, "format_name");
            info.FormatStart = Dbl(f0, "start_time") ?? 0;
        }
        if (info.Duration <= 0 && root.TryGetProperty("format", out var fmt)
            && double.TryParse(Str(fmt, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var fd))
            info.Duration = fd;
        if (info.FrameCountEstimate <= 0 && info.Duration > 0)
            info.FrameCountEstimate = (long)Math.Round(info.Duration * info.Fps);
        if (root.TryGetProperty("chapters", out var ch)) info.ChapterCount = ch.GetArrayLength();
        return info;
    }

    /// <summary>
    /// MPEG-2 film with pulldown flags, remuxed to MKV (MakeMKV, mkvmerge): ffprobe reports 29.97 fps for both rates
    /// because each frame keeps its repeat-field duration, but the muxer's statistics tags count the frames, which
    /// average 23.976 per second. Null when the tags are missing or say otherwise.
    /// </summary>
    static (long Frames, double Seconds)? SoftTelecineFromTags(string codec, string rRate, JsonElement s)
    {
        if (codec is not ("mpeg2video" or "mpeg1video") || Rate(rRate) is not { } r || Math.Abs(r - 30000 / 1001.0) > 0.01
            || TagCount(s) is not { } t) return null;
        return Math.Abs(t.Frames / t.Seconds - 24000 / 1001.0) < 0.05 ? t : null;
    }

    static readonly (string Rate, double Fps)[] StandardRates =
        [("24000/1001", 24000 / 1001.0), ("24/1", 24), ("25/1", 25), ("30000/1001", 30000 / 1001.0), ("30/1", 30),
         ("50/1", 50), ("60000/1001", 60000 / 1001.0), ("60/1", 60)];

    /// <summary>
    /// An MKV remux whose timestamps make ffprobe report the field rate (WKRP's DVD remux: 59.94 for 29.97 interlaced
    /// frames, 1798 frames a minute). The muxer's statistics tags count the frames; when they average half the reported
    /// rate and land on a standard rate, that is the frame rate. Without this the output is padded to twice the frames.
    /// </summary>
    static (string Rate, double Fps, long Frames, double Seconds)? FrameRateFromTags(double reported, JsonElement s)
    {
        if (reported <= 0 || TagCount(s) is not { } t) return null;
        double tagged = t.Frames / t.Seconds;
        if (Math.Abs(reported / tagged - 2) > 0.02) return null;
        foreach (var (rate, fps) in StandardRates)
            if (Math.Abs(tagged - fps) < 0.05) return (rate, fps, t.Frames, t.Seconds);
        return null;
    }

    /// <summary>The frame count and duration from mkvmerge's statistics tags, or null when they are missing.</summary>
    static (long Frames, double Seconds)? TagCount(JsonElement s)
    {
        if (!s.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object) return null;
        string? frames = null, duration = null;
        foreach (var t in tags.EnumerateObject())
        {
            // "NUMBER_OF_FRAMES-eng", "DURATION-eng" (the language suffix varies, or is missing).
            var name = t.Name.Split('-')[0].ToUpperInvariant();
            if (name == "NUMBER_OF_FRAMES") frames ??= t.Value.GetString();
            else if (name == "DURATION") duration ??= t.Value.GetString();
        }
        if (!long.TryParse(frames, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n <= 0
            || !TimeSpan.TryParse(duration?.Length > 16 ? duration[..16] : duration, CultureInfo.InvariantCulture, out var d) || d.TotalSeconds <= 0) return null;
        return (n, d.TotalSeconds);
    }

    static int Rotation(JsonElement s)
    {
        if (s.TryGetProperty("side_data_list", out var sd))
            foreach (var e in sd.EnumerateArray())
                if (e.TryGetProperty("rotation", out var rot) && rot.ValueKind == JsonValueKind.Number) return rot.GetInt32();
        if (s.TryGetProperty("tags", out var tags) && int.TryParse(Str(tags, "rotate"), out var r)) return r;
        return 0;
    }

    public static double? Rate(string r)
    {
        var parts = r.Split('/');
        if (parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 && n > 0)
            return n / d;
        return double.TryParse(r, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;
    }

    static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString() : "";

    static double? Dbl(JsonElement e, string name) =>
        double.TryParse(Str(e, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    static int Int(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : 0;
}
