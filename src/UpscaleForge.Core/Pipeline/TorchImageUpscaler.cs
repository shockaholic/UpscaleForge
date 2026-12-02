using UpscaleForge.Core.Engines;
using UpscaleForge.Core.Media;
using UpscaleForge.Core.Processes;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.Core.Pipeline;

/// <summary>
/// One image through the PyTorch worker, all in memory:
///   FFmpeg decodes to 16-bit RGB -> worker -> FFmpeg writes PNG / WebP / JPEG.
/// Transparency is not seen by the models; FFmpeg upscales the alpha plane with Lanczos and merges it back.
/// </summary>
public static class TorchImageUpscaler
{
    public static async Task<string> RunAsync(string input, string output, TorchModelInfo model, UpscaleContext ctx, CancellationToken ct)
    {
        var ffmpeg = ToolManager.Require(ToolCatalog.FFmpeg);
        var src = await MediaProbe.ProbeAsync(input, ct);
        if (src.Width <= 0 || src.Height <= 0) throw new InvalidOperationException("FFmpeg cannot read this image.");
        int outW = src.Width * model.Scale, outH = src.Height * model.Scale;
        bool alpha = HasAlpha(src.PixFmt);
        bool deep = IsDeep(src.PixFmt);
        var format = ctx.Output.ImageFormat;
        if (alpha && format == ImageFormat.Jpg)
        {
            format = ImageFormat.Png;
            output = Path.ChangeExtension(output, null) + ".png";
            for (int i = 2; File.Exists(output); i++) output = Path.ChangeExtension(output, null) + $" ({i}).png";
            ctx.Log("The image has transparency, so the result is saved as PNG.");
        }
        ctx.Log($"Source: {src.Width}x{src.Height} {src.PixFmt} -> {outW}x{outH}" + (alpha ? " (alpha upscaled with Lanczos)" : ""));

        var tmp = output + ".part" + Path.GetExtension(output);
        var decode = new ProcessSpec
        {
            FileName = ffmpeg,
            Args = ["-hide_banner", "-nostdin", "-loglevel", "error", "-i", input, "-map", "0:v:0", "-frames:v", "1",
                "-f", "rawvideo", "-pix_fmt", "rgb48le", "pipe:1"],
        };
        var encArgs = new List<string>
        {
            "-hide_banner", "-nostdin", "-loglevel", "error",
            "-f", "rawvideo", "-pix_fmt", "rgb48le", "-s", $"{outW}x{outH}", "-i", "pipe:0",
        };
        string pixFmt = format switch
        {
            ImageFormat.Jpg => "yuvj444p",
            ImageFormat.Webp => "bgra",
            _ => alpha ? (deep ? "rgba64be" : "rgba") : (deep ? "rgb48be" : "rgb24"),
        };
        if (alpha)
        {
            encArgs.AddRange(["-i", input, "-filter_complex",
                $"[1:v]format=rgba64le,alphaextract,scale={outW}:{outH}:flags=lanczos[a];[0:v]format=rgba64le[c];[c][a]alphamerge,format={pixFmt}[o]",
                "-map", "[o]"]);
        }
        else encArgs.AddRange(["-vf", $"format={pixFmt}"]);
        encArgs.AddRange(["-sws_flags", "accurate_rnd+full_chroma_int", "-frames:v", "1"]);
        encArgs.AddRange(format switch
        {
            ImageFormat.Jpg => ["-c:v", "mjpeg", "-q:v", "2"],
            ImageFormat.Webp => ["-c:v", "libwebp", "-lossless", "1", "-compression_level", "4"],
            _ => ["-c:v", "png"],
        });
        encArgs.AddRange(["-update", "1", "-y", tmp]);
        var encode = new ProcessSpec { FileName = ffmpeg, Args = encArgs };
        var worker = TorchWorker.StreamSpec(ctx.Engine, src.Width, src.Height);
        ctx.Log(worker.CommandLine);

        ctx.Progress?.Report(new(0.02, "Loading model"));
        try
        {
            using var enc = PipedProcess.Start(encode, "FFmpeg (encode)");
            using var wk = PipedProcess.Start(worker, "PyTorch worker", onLine: l =>
            {
                if (l.StartsWith("READY")) ctx.Progress?.Report(new(0.2, "Upscaling"));
                else if (l.StartsWith("NOTE") || l.StartsWith("WARNING")) ctx.Log(l);
            });
            using var dec = PipedProcess.Start(decode, "FFmpeg (decode)", stdin: false);
            using var reg = ct.Register(() => { dec.Kill(); wk.Kill(); enc.Kill(); });
            var a = PipedProcess.PumpAsync(dec, wk, ct);
            var b = PipedProcess.PumpAsync(wk, enc, ct);
            await Task.WhenAll(a, b);
            ct.ThrowIfCancellationRequested();
            await wk.WaitAsync(ctx.Log);
            await dec.WaitAsync(ctx.Log);
            await enc.WaitAsync(ctx.Log);
            if (!File.Exists(tmp) || new FileInfo(tmp).Length == 0)
                throw new InvalidOperationException("The PyTorch worker finished but no image was written. Check the log above.");
            File.Move(tmp, output);
        }
        catch when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
        ctx.Progress?.Report(new(1, "Done"));
        return output;
    }

    public static bool HasAlpha(string pixFmt) =>
        pixFmt.Contains("rgba") || pixFmt.Contains("bgra") || pixFmt.Contains("argb") || pixFmt.Contains("abgr")
        || pixFmt.StartsWith("ya") || pixFmt.StartsWith("yuva") || pixFmt.StartsWith("gbrap") || pixFmt == "pal8";

    /// <summary>More than 8 bits per channel (16-bit PNG, 10/12-bit HEIC/AVIF...): keep 16-bit PNG output.</summary>
    public static bool IsDeep(string pixFmt) =>
        pixFmt.Contains("48") || pixFmt.Contains("64") || pixFmt.Contains("16") || pixFmt.Contains("10") || pixFmt.Contains("12");
}
