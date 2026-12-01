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
    public double Duration { get; set; }
    public long FrameCountEstimate { get; set; }
    public string PixFmt { get; set; } = "";
    public string ColorSpace { get; set; } = "";
    public string ColorTransfer { get; set; } = "";
    public string ColorPrimaries { get; set; } = "";
    public string SampleAspect { get; set; } = "1:1";
    public string VideoCodec { get; set; } = "";
    public List<string> AudioCodecs { get; } = [];
    public List<SubtitleInfo> Subtitles { get; } = [];
    public int AttachmentCount { get; set; }
    public int ChapterCount { get; set; }

    public bool IsHdr => ColorTransfer is "smpte2084" or "arib-std-b67";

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
        var json = r.Output[r.Output.IndexOf('{')..];
        return Parse(path, json);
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
                        if (Str(s, "sample_aspect_ratio") is { Length: > 0 } sar && sar != "0:1") info.SampleAspect = sar;
                        var rate = Str(s, "avg_frame_rate");
                        if (Rate(rate) is not > 0) rate = Str(s, "r_frame_rate");
                        if (Rate(rate) is > 0 and var fps) { info.FrameRate = rate; info.Fps = fps; }
                        if (Rotation(s) is 90 or 270 or -90 or -270) (info.Width, info.Height) = (info.Height, info.Width);
                        if (long.TryParse(Str(s, "nb_frames"), out var nb) && nb > 0) info.FrameCountEstimate = nb;
                        if (double.TryParse(Str(s, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var vd)) info.Duration = vd;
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
        if (info.Duration <= 0 && root.TryGetProperty("format", out var fmt)
            && double.TryParse(Str(fmt, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var fd))
            info.Duration = fd;
        if (info.FrameCountEstimate <= 0 && info.Duration > 0)
            info.FrameCountEstimate = (long)Math.Round(info.Duration * info.Fps);
        if (root.TryGetProperty("chapters", out var ch)) info.ChapterCount = ch.GetArrayLength();
        return info;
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

    static int Int(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : 0;
}
