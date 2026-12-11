using UpscaleForge.Core.Media;
using UpscaleForge.Core.Processes;

namespace UpscaleForge.Core.Pipeline;

/// <summary>
/// The source as raw RGB frames at a constant rate, from a chosen frame on: one FFmpeg, or with rainbow removal
/// FFmpeg (decode + field filter, YUV) -> <see cref="RainbowFilter"/> -> FFmpeg (to RGB). Blended-frame removal
/// takes the same route, keeping one of every two frames before the conversion (<see cref="BlendRemover.PickStream"/>).
/// Disposing it stops the processes.
/// </summary>
public sealed class SourceDecoder : IDisposable
{
    readonly PipedProcess _decode;
    readonly PipedProcess? _convert;
    readonly Task _filter = Task.CompletedTask;

    /// <summary>The frames (read to the end, then call <see cref="WaitAsync"/>).</summary>
    public PipedProcess Output => _convert ?? _decode;

    /// <param name="src">The source after <paramref name="fields"/>: frame numbers and the rate are the filter's output.</param>
    /// <param name="fields">Deinterlace / IVTC filter, run first on the decoder's YUV fields; null = none.</param>
    /// <param name="rainbowStep">See <see cref="RainbowFilter.StepFor"/>; 0 = no rainbow removal.</param>
    /// <param name="picks">
    /// Blended-frame removal (see <see cref="BlendRemover"/>): <paramref name="fields"/> gives one frame per field and
    /// the picked field of each pair is kept; <paramref name="src"/> and <paramref name="startFrame"/> count the kept frames.
    /// </param>
    /// <param name="smooth">Run <see cref="LineSmoother"/> on the frames, last before the conversion to RGB.</param>
    public SourceDecoder(string ffmpeg, string input, MediaInfo src, string? fields, int rainbowStep, byte[]? picks, bool smooth, long startFrame, string pixFmt,
        Action<string> log, CancellationToken ct)
    {
        var toRgb = (smooth ? LineSmoother.Filter + "," : "") + $"scale=in_color_matrix={VideoCodecs.SourceMatrix(src)}:flags=accurate_rnd+full_chroma_int,format={pixFmt}";
        if (rainbowStep == 0 && picks is null)
        {
            _decode = Start(DecodeSpec(ffmpeg, input, src, fields, startFrame, toRgb, pixFmt), "FFmpeg (decode)", false);
            return;
        }
        var yuv = RainbowFilter.PixelFormat(src);
        var filter = rainbowStep > 0 ? new RainbowFilter(src.Width, src.Height, yuv, rainbowStep) : null;
        // With blended-frame removal the field filter gives two frames per output frame; the rainbow filter runs on those.
        var fieldRate = src;
        long first = startFrame;
        if (picks is not null)
        {
            fieldRate = src.Copy();
            fieldRate.FrameRate = FieldProcessing.MultiplyRate(src.FrameRate, 2, 1);
            fieldRate.Fps = src.Fps * 2;
            fieldRate.FrameCountEstimate = src.FrameCountEstimate * 2;
            first = 2 * startFrame;
        }
        // The first frame wanted needs the frames before it as well.
        long from = Math.Max(0, first - rainbowStep);
        _decode = Start(DecodeSpec(ffmpeg, input, fieldRate, fields, from, $"scale=out_range=tv:flags=accurate_rnd+full_chroma_int,format={yuv}", yuv), "FFmpeg (decode)", false);
        // Raw frames lose the position of the colour samples; without it they would be up to half a pixel off.
        var siting = src.ChromaLocation is "left" or "center" or "topleft" or "top" or "bottomleft" or "bottom" ? $"setparams=chroma_location={src.ChromaLocation}," : "";
        try
        {
            _convert = Start(new ProcessSpec
            {
                FileName = ffmpeg,
                Args = ["-hide_banner", "-nostdin", "-loglevel", "error", "-f", "rawvideo", "-pix_fmt", yuv, "-color_range", "tv",
                    "-s", $"{src.Width}x{src.Height}", "-framerate", src.FrameRate, "-i", "pipe:0", "-vf", siting + toRgb,
                    "-f", "rawvideo", "-pix_fmt", pixFmt, "pipe:1"],
            }, "FFmpeg (convert to RGB)", true);
        }
        catch { _decode.Dispose(); throw; }
        _filter = Task.Run(async () =>
        {
            try
            {
                var to = picks is null ? _convert.Stdin
                    : new BlendRemover.PickStream(_convert.Stdin, RainbowFilter.FrameSize(src.Width, src.Height, yuv), picks, startFrame);
                if (filter is not null) await filter.RunAsync(_decode.Stdout, to, first - from, ct);
                else await _decode.Stdout.CopyToAsync(to, 1 << 20, ct);
            }
            catch (IOException) { }     // one of the two died; its own exit code says why
            finally { _convert.CloseStdin(); }
        }, CancellationToken.None);

        PipedProcess Start(ProcessSpec spec, string name, bool stdin)
        {
            log(spec.CommandLine);
            return PipedProcess.Start(spec, name, stdin);
        }
    }

    static ProcessSpec DecodeSpec(string ffmpeg, string input, MediaInfo src, string? fields, long startFrame, string convert, string pixFmt)
    {
        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error" };
        string? trim = null;
        if (startFrame > 0)
        {
            // Resume: start exactly at the first frame of the next chunk (see FrameReader.Seek). After a field filter
            // the cut is made on its output frames (an input seek would land on a source frame, not on a field).
            (var seek, trim) = FrameReader.Seek(src, startFrame, inputSeek: fields is null);
            args.AddRange(seek);
        }
        args.AddRange(["-i", input, "-map", "0:v:0", "-an", "-sn", "-dn",
            "-vf", (fields is null ? "" : fields + ",") + (trim is null ? "" : trim + ",") + convert,
            "-fps_mode", "cfr", "-r", src.FrameRate,
            "-f", "rawvideo", "-pix_fmt", pixFmt, "pipe:1"]);
        return new ProcessSpec { FileName = ffmpeg, Args = args };
    }

    /// <summary>Waits for a clean end and throws when any part failed, so a decode that broke off is not taken for the whole video.</summary>
    public async Task WaitAsync(Action<string>? log = null)
    {
        await _filter;
        // The converter first: when it dies, the decoder is left waiting for someone to read its frames.
        if (_convert is not null) await _convert.WaitAsync(log);
        await _decode.WaitAsync(log);
    }

    public void Kill()
    {
        _decode.Kill();
        _convert?.Kill();
    }

    public void Dispose()
    {
        _decode.Dispose();
        _convert?.Dispose();
    }
}
