using UpscaleForge.Core;
using UpscaleForge.Core.Engines;
using UpscaleForge.Core.Hardware;
using UpscaleForge.Core.Media;
using UpscaleForge.Core.Pipeline;
using UpscaleForge.Core.Tools;

// Command-line harness for CI and local GPU tests.
//   --selftest                         checks that need no tools
//   --install                          installs FFmpeg and every engine (prints PASS/FAIL per tool)
//   --upscale <input> key=value...     runs one file through the real pipeline (prints DONE or FAILED)
//        engine=RealEsrgan|RealCugan|Waifu2x model=... scale=2 noise=-1 gpu=auto|cpu|0 tile=0
//        codec=ProRes422HQ|ProRes4444|FFV1|HevcLossless container=Mkv|Mov format=Png|Webp|Jpg chunk=0 out=<folder>
//        stopafter=<seconds>  cancels the job after that long (resume test)
//   --probe <file>                     prints what the app sees in a file

Console.WriteLine($"Mac: {MacHardware.Summary}");
Console.WriteLine($"Data folder: {AppPaths.Root}");

if (args.Length > 0 && args[0] == "--selftest") return SelfTest();
if (args.Length > 0 && args[0] == "--install") return await InstallAsync();
if (args.Length > 1 && args[0] == "--upscale") return await UpscaleAsync(args[1], args[2..]);
if (args.Length > 0 && args[0] == "--pngcheck") return await PngCheckAsync();
if (args.Length > 1 && args[0] == "--probe")
{
    var m = await MediaProbe.ProbeAsync(args[1]);
    Console.WriteLine($"{m.Summary}; codec {m.VideoCodec} {m.PixFmt}; frames {m.FrameCountEstimate}; rate {m.FrameRate}; " +
                      $"audio [{string.Join(",", m.AudioCodecs)}]; subs [{string.Join(",", m.Subtitles.Select(s => s.Codec))}]; " +
                      $"chapters {m.ChapterCount}; attachments {m.AttachmentCount}; color {m.ColorSpace}/{m.ColorPrimaries}/{m.ColorTransfer}");
    return 0;
}
Console.WriteLine("usage: --selftest | --install | --upscale <file> key=value... | --probe <file>");
return 2;

static int SelfTest()
{
    int fails = 0;
    void Check(string what, bool ok) { Console.WriteLine((ok ? "PASS " : "FAIL ") + what); if (!ok) fails++; }

    var s = new EngineSettings { Engine = EngineKind.RealEsrgan, Model = "realesrgan-x4plus", Scale = 2 };
    EngineCatalog.Normalize(s);
    Check("x4plus forces scale 4", s.Scale == 4 && s.Noise == -1);
    s = new EngineSettings { Engine = EngineKind.RealCugan, Model = "models-pro", Scale = 4, Noise = 2 };
    EngineCatalog.Normalize(s);
    Check("cugan pro: no 4x, noise 2 invalid", s.Scale == 3 && s.Noise == -1);
    s = new EngineSettings { Engine = EngineKind.RealCugan, Model = "models-nose", Scale = 2, Noise = -1 };
    EngineCatalog.Normalize(s);
    Check("cugan nose: only no-denoise", s.Noise == 0);
    s = new EngineSettings { Engine = EngineKind.RealEsrgan, Gpu = "cpu" };
    EngineCatalog.Normalize(s);
    Check("Real-ESRGAN has no CPU mode", s.Gpu == "auto");
    Check("cugan noise label", EngineCatalog.NoiseLabel(EngineKind.RealCugan, -1) == "Conservative");
    Check("tag", EngineCatalog.Tag(new EngineSettings { Engine = EngineKind.RealCugan, Model = "models-se", Scale = 2, Noise = 1 }) == "realcugan-se-x2-n1");

    Check("chunk 1080p->4K", VideoUpscaler.AutoChunkFrames(3840, 2160) == 80);
    Check("chunk small clamps to 600", VideoUpscaler.AutoChunkFrames(640, 360) == 600);
    Check("chunk 8K clamps to 24", VideoUpscaler.AutoChunkFrames(15360, 8640) == 24);

    var o = new OutputSettings { VideoCodec = VideoCodec.FFV1, Container = VideoContainer.Mov };
    Check("FFV1 forces MKV", o.VideoExtension == ".mkv");
    o.VideoCodec = VideoCodec.ProRes4444;
    Check("ProRes may use MOV", o.VideoExtension == ".mov");

    var sd = new MediaInfo { Width = 720, Height = 480 };
    var hd = new MediaInfo { Width = 1920, Height = 1080, ColorSpace = "bt709" };
    Check("untagged SD is BT.601", VideoCodecs.SourceMatrix(sd) == "bt601");
    Check("SD upscale is tagged BT.709", VideoCodecs.OutputMatrix(sd) == "bt709");
    Check("ProRes HQ args", string.Join(' ', VideoCodecs.EncodeArgs(VideoCodec.ProRes422HQ, hd)).Contains("-profile:v 3"));
    Check("FFV1 keeps RGB", string.Join(' ', VideoCodecs.EncodeArgs(VideoCodec.FFV1, hd)).Contains("format=gbrp"));

    var probe = MediaProbe.Parse("x.mkv", """
        {"streams":[{"index":0,"codec_type":"video","codec_name":"h264","width":1080,"height":1920,"avg_frame_rate":"24000/1001",
          "side_data_list":[{"rotation":-90}],"sample_aspect_ratio":"1:1"},
          {"index":1,"codec_type":"audio","codec_name":"aac"},{"index":2,"codec_type":"subtitle","codec_name":"hdmv_pgs_subtitle"},
          {"index":3,"codec_type":"subtitle","codec_name":"subrip"}],
         "format":{"duration":"10.010"},"chapters":[{},{}]}
        """);
    Check("probe: rotation swaps size", probe.Width == 1920 && probe.Height == 1080);
    Check("probe: frame estimate", probe.FrameCountEstimate == 240);
    Check("probe: text vs bitmap subs", probe.Subtitles.Count(x => x.IsText) == 1 && probe.ChapterCount == 2);

    var dir = Path.Combine(Path.GetTempPath(), "uf-selftest");
    Directory.CreateDirectory(dir);
    var first = Upscaler.OutputPath(Path.Combine(dir, "clip.mkv"), "", "tag", ".mov");
    File.WriteAllText(first, "");
    var second = Upscaler.OutputPath(Path.Combine(dir, "clip.mkv"), "", "tag", ".mov");
    Check("no overwrite", Path.GetFileName(first) == "clip_tag.mov" && Path.GetFileName(second) == "clip_tag (2).mov");
    Directory.Delete(dir, true);

    Console.WriteLine(fails == 0 ? "ALL PASS" : $"{fails} FAILED");
    return fails == 0 ? 0 : 1;
}

// Writes an odd-sized frame (and one over 64 KB per zlib block) with PngWriter and decodes it with FFmpeg.
static async Task<int> PngCheckAsync()
{
    int fails = 0;
    foreach (var (w, h) in new[] { (7, 5), (333, 211), (1920, 1080) })
    {
        var rgb = new byte[w * h * 3];
        new Random(w * 31 + h).NextBytes(rgb);
        var file = Path.Combine(Path.GetTempPath(), $"uf-png-{w}x{h}.png");
        await new PngWriter(w, h).WriteAsync(file, rgb, CancellationToken.None);
        var r = await UpscaleForge.Core.Processes.ProcessRunner.CaptureAsync(new()
        {
            FileName = "/bin/sh",
            Args = ["-c", "\"$0\" -v error -i \"$1\" -f rawvideo -pix_fmt rgb24 - | /usr/bin/shasum -a 256", ToolManager.Require(ToolCatalog.FFmpeg), file],
        });
        var want = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(rgb)).ToLowerInvariant();
        bool ok = r.Output.StartsWith(want);
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} PNG {w}x{h} decodes bit-exact" + (ok ? "" : ": " + r.Output.Trim()));
        if (!ok) fails++;
        File.Delete(file);
    }
    return fails == 0 ? 0 : 1;
}

static async Task<int> InstallAsync()
{
    var settings = new AppSettings();
    var tm = new ToolManager(settings);
    int fails = 0;
    foreach (var st in tm.GetStatuses())
    {
        try
        {
            await tm.InstallAsync(st, null, CancellationToken.None);
            var path = ToolManager.PathOf(st.Definition.Id);
            Console.WriteLine($"PASS {st.Definition.Name} {st.Installed?.Version} -> {path}");
            Console.WriteLine("     " + await ToolManager.ProbeVersionAsync(st.Definition.Id));
        }
        catch (Exception ex)
        {
            fails++;
            Console.WriteLine($"FAIL {st.Definition.Name}: {ex.Message}");
        }
    }
    return fails == 0 ? 0 : 1;
}

static async Task<int> UpscaleAsync(string input, string[] opts)
{
    var kv = opts.Select(o => o.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
    string Get(string k, string d) => kv.TryGetValue(k, out var v) ? v : d;
    var engine = new EngineSettings
    {
        Engine = Enum.Parse<EngineKind>(Get("engine", "RealEsrgan"), true),
        Scale = int.Parse(Get("scale", "2")),
        Noise = int.Parse(Get("noise", "-1")),
        Gpu = Get("gpu", "auto"),
        TileSize = int.Parse(Get("tile", "0")),
        Tta = Get("tta", "0") == "1",
    };
    engine.Model = Get("model", EngineCatalog.Get(engine.Engine).Models[0].Id);
    var output = new OutputSettings
    {
        VideoCodec = Enum.Parse<VideoCodec>(Get("codec", "ProRes422HQ"), true),
        Container = Enum.Parse<VideoContainer>(Get("container", "Mkv"), true),
        ImageFormat = Enum.Parse<ImageFormat>(Get("format", "Png"), true),
        ChunkFrames = int.Parse(Get("chunk", "0")),
    };
    using var cts = new CancellationTokenSource();
    if (int.TryParse(Get("stopafter", ""), out var stopAfter)) cts.CancelAfter(TimeSpan.FromSeconds(stopAfter));
    string lastStage = "";
    var ctx = new UpscaleContext
    {
        Engine = engine,
        Output = output,
        TempRoot = new AppSettings().ResolveTemp(),
        OutputDirectory = Get("out", ""),
        Log = l => Console.WriteLine("  " + l),
        Progress = new SyncProgress(p =>
        {
            var stage = p.Stage.Split(" (")[0];
            if (stage != lastStage) { Console.WriteLine($"  [{p.Fraction:P0}] {p.Stage}"); lastStage = stage; }
        }),
    };
    var sw = System.Diagnostics.Stopwatch.StartNew();
    try
    {
        var result = await Upscaler.RunAsync(input, ctx, cts.Token);
        Console.WriteLine($"DONE {result} in {sw.Elapsed.TotalSeconds:0.0}s");
        return 0;
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine($"STOPPED after {sw.Elapsed.TotalSeconds:0.0}s");
        return 3;
    }
    catch (Exception ex)
    {
        Console.WriteLine("FAILED " + ex.Message);
        return 1;
    }
}

sealed class SyncProgress(Action<JobProgress> action) : IProgress<JobProgress>
{
    public void Report(JobProgress value) => action(value);
}
