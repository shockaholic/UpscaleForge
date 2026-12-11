namespace UpscaleForge.Core.Pipeline;

/// <summary>
/// Smooths stair-stepped outlines before upscaling. Some tape-mastered cartoons (Tales from the Cryptkeeper) store thin,
/// shallow lines as a short dash on each picture line; models sharpen those into saw teeth. Each field is rebuilt with
/// FFmpeg's edge-following interpolation (estdif) and the two results are averaged, which joins the dashes into a line.
/// Fine detail gets a little softer, so it is an option.
/// </summary>
public static class LineSmoother
{
    /// <summary>FFmpeg filters (one input, one output) for the decoder's frames; the result is marked progressive.</summary>
    public const string Filter =
        "split[uf_s0][uf_s1];" +
        "[uf_s0]setfield=tff,estdif=mode=frame:parity=tff:deint=all[uf_t];" +
        "[uf_s1]setfield=bff,estdif=mode=frame:parity=bff:deint=all[uf_b];" +
        "[uf_t][uf_b]blend=all_mode=average,setfield=prog";
}
