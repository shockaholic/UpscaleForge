using UpscaleForge.Core;
using UpscaleForge.Core.Engines;
using UpscaleForge.Core.Hardware;
using UpscaleForge.Core.Media;
using UpscaleForge.Core.Pipeline;
using UpscaleForge.Core.Tools;

// Command-line harness for CI and local GPU tests.
//   --selftest                         checks that need no tools
//   --install [id...]                  installs every tool, or only the given ids (prints PASS/FAIL per tool)
//   --upscale <input> key=value...     runs one file through the real pipeline (prints DONE or FAILED)
//        engine=RealEsrgan|RealCugan|Waifu2x|PyTorch model=... scale=2 noise=-1 gpu=auto|cpu|0 tile=0 fp16=1 steady=0 colours=1
//        (PyTorch: model = a file in the Models folder; the scale comes from the model)
//        codec=ProRes422HQ|ProRes4444|FFV1|HevcLossless container=Mkv|Mov format=Png|Webp|Jpg chunk=0 out=<folder>
//        interp=Rife|Cain|Dain imodel=rife-v4.6 mult=2 iskip=1 (interpolate only) igpu=auto|cpu
//        fields=Auto|Off|Deinterlace|DeinterlaceDouble|InverseTelecine (deinterlace / IVTC first; Auto detects)
//        rainbows=1 (remove shimmering rainbow colours; interlaced PAL video)
//        unblend=1 (keep the clean field of each frame of PAL video converted from NTSC; output 25 fps)
//        smooth=1 (join stair-stepped outlines into smooth lines before upscaling)
//        cleanup=1 (only the field handling and clean-up options, no upscaling: source size, for another upscaler)
//        grain=subtle|35mm|16mm|vintage|even|<shadow>/<mid>/<highlight> gamount=100 gcolor=0 gsize=1 gonly=1 (film grain; gonly: no upscaling)
//        stopafter=<seconds>  cancels the job after that long; stopat=<0..1> cancels once that much is done (resume test)
//        preview=<seconds> plen=10  makes a preview encode of plen seconds from that point instead (prints DONE <file>)
//   --grab <video> <frame...>          checks the player's frame seeks: each grabbed frame must equal that frame decoded in order
//   --probe <file>                     prints what the app sees in a file
//   --scan <file...>                   detects progressive / interlaced / telecined video (SCAN <type> <order> <Auto's mode>)
//   --getmodel <openmodeldb id...>     downloads models from OpenModelDB into the Models folder (PASS/FAIL each)
//   --getdiffusion seedvr2/3b ...      downloads diffusion weights (seedvr2/3b, flashvsr/turbo, supir/v0Q...)
//   --omdb                             catalog summary: how many models the app can download and run
//   --models                           inspects and lists the Models folder

Console.WriteLine($"Hardware: {SystemHardware.Summary} (budget {SystemHardware.MemoryGB} GB, PyTorch {SystemHardware.TorchDevice})");
Console.WriteLine($"Data folder: {AppPaths.Root}");

if (args.Length > 0 && args[0] == "--selftest") return SelfTest();
if (args.Length > 0 && args[0] == "--install") return await InstallAsync(args[1..]);
if (args.Length > 1 && args[0] == "--upscale") return await UpscaleAsync(args[1], args[2..]);
if (args.Length > 2 && args[0] == "--grab") return await GrabCheckAsync(args[1], args[2..]);
if (args.Length > 0 && args[0] == "--pngcheck") return await PngCheckAsync();
if (args.Length > 1 && args[0] == "--getmodel") return await GetModelsAsync(args[1..]);
if (args.Length > 1 && args[0] == "--getdiffusion") return await GetDiffusionAsync(args[1..]);
if (args.Length > 0 && args[0] == "--omdb") return await OmdbStatsAsync();
if (args.Length > 1 && args[0] == "--link")
{
    // Same steps as the Models tab's "Add from link".
    var m = await OpenModelDb.ResolveLinkAsync(args[1], CancellationToken.None);
    var file = await OpenModelDb.DownloadAsync(m, null, CancellationToken.None);
    var local = ModelLibrary.Find(file);
    Console.WriteLine($"{file}: {local?.Summary}");
    return local is { Usable: true } ? 0 : 1;
}
if (args.Length > 0 && args[0] == "--presets")
{
    foreach (var p in Presets.All())
        Console.WriteLine($"{p.Name,-42} {p.Engine.Engine,-10} {(p.OmdbModelId.Length > 0 ? p.OmdbModelId : p.Engine.Model),-36} tile {p.Engine.TileSize,4}" +
                          (p.Interpolation.Enabled ? $"  + {p.Interpolation.Model} {p.Interpolation.Multiplier}x" + (p.Interpolation.SkipUpscale ? " only" : "") : ""));
    return 0;
}
if (args.Length > 0 && args[0] == "--models")
{
    await ModelLibrary.ScanAsync(Console.WriteLine, CancellationToken.None);
    foreach (var m in ModelLibrary.List()) Console.WriteLine($"{m.FileName,-50} {m.Size / 1e6,8:0.0} MB  {m.Summary}");
    return 0;
}
if (args.Length > 1 && args[0] == "--probe")
{
    var m = await MediaProbe.ProbeAsync(args[1]);
    Console.WriteLine($"{m.Summary}; codec {m.VideoCodec} {m.PixFmt}; frames {m.FrameCountEstimate}; rate {m.FrameRate}; " +
                      $"audio [{string.Join(",", m.AudioCodecs)}]; subs [{string.Join(",", m.Subtitles.Select(s => s.Codec))}]; " +
                      $"chapters {m.ChapterCount}; attachments {m.AttachmentCount}; color {m.ColorSpace}/{m.ColorPrimaries}/{m.ColorTransfer}");
    return 0;
}
if (args.Length > 1 && args[0] == "--scan")
{
    // One line per file: "SCAN <type> <tff|bff> <mode Auto picks> | <label> | <evidence>"
    foreach (var f in args[1..])
    {
        var m = await MediaProbe.ProbeAsync(f);
        var r = await ScanAnalysis.AnalyzeAsync(m);
        Console.WriteLine($"SCAN {r.Type} {(r.TopFieldFirst ? "tff" : "bff")} {FieldProcessing.Recommend(r, m)} | {r.SourceLabel} | repeats={r.Repeats}{(r.RateWarning is { } w ? $" | RATE {w}" : "")} | {Path.GetFileName(f)}: {r.Label} | {r.Detail}" + (r.Cleanup is { } c ? $" | CLEANUP rainbows={c.Rainbows} ({c.RainbowShare * 1000:0.00}/1000) blends={c.Blends} ({c.BlendShare:P1})" : "") + (r.Shimmer is { } s ? $" | SHIMMER steady={s.Steady} level={s.Level:0.00} still={s.StillShare:P0}" : ""));
    }
    return 0;
}
Console.WriteLine("usage: --selftest | --install | --upscale <file> key=value... | --probe <file> | --scan <file...>");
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
    var palSd = new MediaInfo { Width = 720, Height = 576, Fps = 25 };
    Check("clean up only keeps SD colour: BT.601 matrix and NTSC / PAL tags; HD is unchanged",
        string.Join(' ', VideoCodecs.EncodeArgs(VideoCodec.ProRes422HQ, sd, keepSdColour: true)) is var a601
        && a601.Contains("out_color_matrix=bt601") && a601.Contains("-colorspace smpte170m") && a601.Contains("-color_primaries smpte170m")
        && string.Join(' ', VideoCodecs.EncodeArgs(VideoCodec.ProRes422HQ, palSd, keepSdColour: true)).Contains("-color_primaries bt470bg")
        && string.Join(' ', VideoCodecs.EncodeArgs(VideoCodec.ProRes422HQ, hd, keepSdColour: true)).Contains("out_color_matrix=bt709"));
    Check("ProRes HQ args", string.Join(' ', VideoCodecs.EncodeArgs(VideoCodec.ProRes422HQ, hd)).Contains("-profile:v 3"));
    Check("FFV1 keeps RGB, in a format VLC shows correctly", string.Join(' ', VideoCodecs.EncodeArgs(VideoCodec.FFV1, hd)).Contains("format=bgra"));
    Check("HEVC keeps RGB", string.Join(' ', VideoCodecs.EncodeArgs(VideoCodec.HevcLossless, hd)).Contains("format=gbrp,"));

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

    // PyTorch engine
    Check("torch tag from file name", EngineCatalog.Tag(new EngineSettings { Engine = EngineKind.PyTorch, Model = "4x Foo+Bar_v2.safetensors" }) == "4x-Foo-Bar_v2");
    Check("torch segment = 10 s", VideoUpscaler.StreamChunkFrames(23.976) == 240 && VideoUpscaler.StreamChunkFrames(1) == 24);
    Check("torch RGB codecs store 10-bit", string.Join(' ', VideoCodecs.EncodeArgs(VideoCodec.FFV1, hd, highBitDepth: true)).Contains("format=gbrp10le"));
    Check("alpha pixel formats", TorchImageUpscaler.HasAlpha("rgba") && TorchImageUpscaler.HasAlpha("ya8") && TorchImageUpscaler.HasAlpha("yuva420p")
                                 && !TorchImageUpscaler.HasAlpha("yuvj420p") && !TorchImageUpscaler.HasAlpha("rgb24"));
    Check("16-bit sources stay 16-bit", TorchImageUpscaler.IsDeep("rgb48be") && !TorchImageUpscaler.IsDeep("rgb24"));
    {
        var info = System.Text.Json.JsonSerializer.Deserialize<TorchModelInfo>("""{"frames":5,"architecture":"TemporalSPANv2","architectureId":"TSPANv2","scale":2,"inputChannels":3,"outputChannels":3}""", Json.Options)!;
        var m = new LocalModel { FileName = "t.safetensors", Path = "t.safetensors", Info = info };
        Check("multi-frame model info", info.Frames == 5 && m.Usable && m.Summary == "TemporalSPANv2, 2x, 5 frames");
    }

    // OpenModelDB
    Check("url: mirror before GitHub before Drive", OpenModelDb.PickUrl([
        "https://mega.nz/file/x#y", "https://drive.google.com/file/d/ABC/view", "https://github.com/a/b/releases/download/v1/m.pth",
        "https://objectstorage.us-phoenix-1.oraclecloud.com/n/x/b/y/o/m.pth"])!.Contains("objectstorage"));
    Check("url: browser-only hosts", OpenModelDb.PickUrl(["https://mega.nz/file/x#y", "https://1drv.ms/u/s!x", "https://www.mediafire.com/file/x/m.pth/file"]) is null);
    Check("url: Google Drive file link", OpenModelDb.DirectUrl("https://drive.google.com/file/d/1Lm9-O_x/view?usp=drive_link")
                                          == "https://drive.usercontent.google.com/download?id=1Lm9-O_x&export=download&confirm=t"
                                          && OpenModelDb.DirectUrl("https://drive.google.com/open?id=1ldw").Contains("id=1ldw&"));
    var cat = OpenModelDb.Parse("""
        {"4x-A":{"name":"A","author":["x","y"],"license":null,"tags":["anime"],"description":"d","date":"2024-01-01","architecture":"esrgan",
                 "size":["64nf"],"scale":4,"inputChannels":3,"outputChannels":3,
                 "resources":[{"platform":"pytorch","type":"pth","size":5,"sha256":"AB","urls":["https://github.com/a/b/releases/download/v/a.pth"]},
                              {"platform":"pytorch","type":"safetensors","size":4,"sha256":"cd","urls":["https://github.com/a/b/releases/download/v/a.safetensors"]}]},
         "2x-V":{"name":"V","author":"z","tags":[],"description":"","date":"","architecture":"rife","scale":2,"inputChannels":3,"outputChannels":3,
                 "resources":[{"platform":"pytorch","type":"pth","urls":["https://github.com/a/b/raw/main/v.pth"]}]},
         "1x-G":{"name":"G","author":"z","tags":[],"description":"","date":"","architecture":"compact","scale":1,"inputChannels":1,"outputChannels":1,"resources":[]}}
        """, """{"anime":{"name":"Anime"}}""", """{"esrgan":{"name":"ESRGAN","input":"image"},"rife":{"name":"RIFE","input":"video"}}""", DateTime.UtcNow);
    var a4 = cat.Models.First(m => m.Id == "4x-A");
    Check("omdb: author list, null license, tag search", a4.Author == "x, y" && a4.License == "" && a4.SearchText.Contains("anime"));
    Check("omdb: prefers safetensors", a4.FileName == "4x-A.safetensors" && a4.PyTorch!.Sha256 == "cd");
    Check("omdb: video and 1-channel models flagged", cat.Models.First(m => m.Id == "2x-V").Unsupported!.StartsWith("video")
                                                    && cat.Models.First(m => m.Id == "1x-G").Unsupported is not null);

    // Step 3: interpolation, presets, saved queue.
    Check("interp: rate x2 keeps NTSC denominator", InterpolationCatalog.MultiplyRate("24000/1001", 2) == "48000/1001"
                                                 && InterpolationCatalog.MultiplyRate("25", 3) == "75");
    var ip = new InterpolationSettings { Engine = InterpolatorKind.Cain, Model = "rife-v4.6", Multiplier = 4, Gpu = "cpu" };
    InterpolationCatalog.Normalize(ip);
    Check("interp: CAIN normalizes to 2x on the GPU", ip.Model == "cain" && ip.Multiplier == 2 && ip.Gpu == "auto");
    Check("interp: only RIFE v4 and DAIN take any multiplier",
        InterpolationCatalog.Multipliers(new() { Model = "rife-v4.6" }).Contains(8)
        && InterpolationCatalog.Multipliers(new() { Model = "rife-anime" }).SequenceEqual([2])
        && InterpolationCatalog.Multipliers(new() { Engine = InterpolatorKind.Dain, Model = "best" }).Contains(3));
    Check("presets: transformer tiles by memory", Presets.TorchTile(32, true) == 512 && Presets.TorchTile(64, true) == 768
                                                  && Presets.TorchTile(128, true) == 0 && Presets.TorchTile(16, false) == 0);
    Check("presets: DRCT-L only from 64 GB", !Presets.BuiltIn(32).Any(p => p.Name.Contains("DRCT"))
                                             && Presets.BuiltIn(128).Any(p => p.Name.Contains("DRCT")));
    var ps = new AppSettings();
    ps.Output.CleanupOnly = true;
    var engineRef = ps.Engine;
    Presets.Apply(Presets.BuiltIn(32).First(p => p.Interpolation.Enabled && !p.Interpolation.SkipUpscale), ps);
    Check("presets: apply keeps the bound objects", ReferenceEquals(engineRef, ps.Engine) && ps.Engine.Engine == EngineKind.RealCugan
                                                    && ps.Interpolation.Enabled && ps.Interpolation.Multiplier == 2
                                                    && !ps.Output.CleanupOnly);   // a preset picks an engine, so it has to run

    // Step 4: diffusion engines.
    Check("diffusion: SeedVR2 batch is 4n+1 and fits memory",
        DiffusionCatalog.SeedVr2Batch(32, "3b", 1280, 720) == 17 && DiffusionCatalog.SeedVr2Batch(32, "3b", 1920, 1080) == 5
        && DiffusionCatalog.SeedVr2Batch(128, "7b", 1920, 1080) % 4 == 1 && DiffusionCatalog.SeedVr2Batch(16, "7b", 3840, 2160) == 1);
    Check("diffusion: 7B models only from 64 GB", !DiffusionCatalog.For(EngineKind.SeedVR2, 32).Any(m => m.Id.StartsWith("7b"))
                                                   && DiffusionCatalog.For(EngineKind.SeedVR2, 64).Count() == 3);
    // NVIDIA: a 32 GB card (budget 46) gets 7B (measured on an RTX 5090: 18 GiB at 1080p, batch 5); a 24 GB card does not.
    Check("diffusion: 7B on NVIDIA from 32 GB VRAM", DiffusionCatalog.For(EngineKind.SeedVR2, 46, 32).Count() == 3
                                                   && DiffusionCatalog.For(EngineKind.SeedVR2, 34, 24).Count() == 1
                                                   && Presets.BuiltIn(46, 32).Any(p => p.Engine.Model == "7b")
                                                   && !Presets.BuiltIn(34, 24).Any(p => p.Engine.Model == "7b")
                                                   && DiffusionCatalog.SeedVr2Batch(46, "7b", 1920, 1080) == 5);
    Check("engine: PNG save threads follow the CPU", EngineCatalog.FolderThreads(2) == "1:2:2" && EngineCatalog.FolderThreads(10) == "1:2:5"
                                                      && EngineCatalog.FolderThreads(32) == "1:2:12");
    // Film grain: textures have the requested strength and are reproducible (a resumed job must get the same grain).
    static (double Mean, double Std) Stats(ushort[] p)
    {
        double mean = p.Average(v => (double)v);
        return (mean / 257, Math.Sqrt(p.Average(v => (v - mean) * (v - mean))) / 257);
    }
    var tex = FilmGrain.Texture(401, 300, 3, 2.5, 0, 7);
    var (gMean, gStd) = Stats(tex[0]);
    Check("grain: texture strength", tex.Length == 1 && Math.Abs(gMean - 32768 / 257.0) < 0.02 && Math.Abs(gStd - 3) < 0.02);
    Check("grain: same seed, same texture", FilmGrain.Texture(401, 300, 3, 2.5, 0, 7)[0].SequenceEqual(tex[0])
                                            && !FilmGrain.Texture(401, 300, 3, 2.5, 0, 8)[0].SequenceEqual(tex[0]));
    var rgbTex = FilmGrain.Texture(400, 300, 3, 1, 40, 0);
    Check("grain: colour keeps the strength", rgbTex.Length == 3 && rgbTex.All(p => Math.Abs(Stats(p).Std - 3) < 0.05));
    Check("grain: size follows the output", FilmGrain.SizeFactor(3840, 1600) == 2 && FilmGrain.SizeFactor(1440, 1080) == 1 && FilmGrain.SizeFactor(1080, 1920) == 1);
    var gset = new GrainSettings { Enabled = true };
    FilmGrain.ApplyLook(gset, "16mm");
    Check("grain: tags", FilmGrain.Tag(gset) == "grain-16mm" && FilmGrain.Tag(new() { Look = "subtle", Amount = 150 }) == "grain-subtle-150"
        && FilmGrain.Tag(new() { Look = "custom", ShadowStrength = 4, MidStrength = 3, HighlightStrength = 2, Amount = 50 }) == "grain-2-1.5-1");
    var gapp = new AppSettings();
    gapp.Output.Grain.Enabled = gapp.Output.Grain.Only = true;
    var gpreset = Presets.FromCurrent("g", gapp);
    Presets.Apply(Presets.BuiltIn(128)[0], gapp);
    Check("grain: a built-in preset turns grain-only off, keeps the grain", gapp.Output.Grain is { Enabled: true, Only: false });
    Presets.Apply(gpreset, gapp);
    Check("grain: saved in user presets", gapp.Output.Grain.OnlyGrain && !ReferenceEquals(gapp.Output.Grain, gpreset.Grain));
    Check("hardware: VRAM counts as VRAM / 0.7", (int)Math.Round(32 / 0.7) == 46);
    Check("hardware: nvidia-smi picks the largest GPU",
        SystemHardware.ParseNvidiaSmi("NVIDIA GeForce RTX 4060, 8188\nNVIDIA GeForce RTX 5090, 32607\n") is { Name: "NVIDIA GeForce RTX 5090", Bytes: 32607L * 1024 * 1024 });
    // GB10 (RTX Spark / DGX Spark) shares system memory: nvidia-smi has no memory.total for it.
    Check("hardware: unified-memory GPU kept with 0 bytes",
        SystemHardware.ParseNvidiaSmi("NVIDIA GB10, [N/A]\n") is { Name: "NVIDIA GB10", Bytes: 0 });
    Check("hardware: no GPU lines", SystemHardware.ParseNvidiaSmi("") is null);
    // RTX Spark (Windows on Arm): the GPU reports an 8 GB carve-out and the NVIDIA NPU is listed with [N/A].
    Check("hardware: RTX Spark GPU picked, NPU skipped",
        SystemHardware.ParseNvidiaSmi("NVIDIA RTX Spark N1X (6144-core Blackwell RTX GPU), 8192\nNVIDIA NPU, [N/A]\n")
            is { Name: "NVIDIA RTX Spark N1X (6144-core Blackwell RTX GPU)", Bytes: 8192L * 1024 * 1024 }
        && SystemHardware.ParseNvidiaSmi("NVIDIA NPU, [N/A]\n") is null);
    const long GiB = 1L << 30;
    Check("hardware: unified-memory NVIDIA detection",
        SystemHardware.IsUnifiedNvidia(8 * GiB, arm64: true, windows: true, 118 * GiB)        // RTX Spark carve-out
        && SystemHardware.IsUnifiedNvidia(0, arm64: true, windows: false, 120 * GiB)          // GB10 "[N/A]"
        && SystemHardware.IsUnifiedNvidia(119 * GiB, arm64: true, windows: false, 120 * GiB)  // GB10 reporting RAM
        && !SystemHardware.IsUnifiedNvidia(96 * GiB, arm64: true, windows: false, 480 * GiB)  // Grace Hopper HBM
        && !SystemHardware.IsUnifiedNvidia(32 * GiB, arm64: false, windows: true, 64 * GiB)); // RTX 5090 PC
    const string armIndex = """
        <a href="torch-2.14.0%2Bcu134-cp313-cp313-win_arm64.whl#sha256=1">x</a>
        <a href="torch-2.15.0%2Bcu134-cp313-cp313-win_arm64.whl#sha256=2">x</a>
        <a href="torch-2.15.0+cu135-cp313-cp313-win_arm64.whl#sha256=3">x</a>
        <a href="torch-2.16.0+cu135-cp314-cp314-win_arm64.whl#sha256=4">x</a>
        <a href="torch-2.16.0+cu135-cp313-cp313-win_amd64.whl#sha256=5">x</a>
        """;
    const string armTorch = @"torch-(?<v>\d+\.\d+\.\d+)(\+|%2B)cu(?<cu>\d+)-cp313-cp313-win_arm64\.whl";
    Check("torch: NVIDIA ARM64 index, newest CUDA the driver supports",
        PythonInstaller.PickCudaWheel(armIndex, armTorch, 135) == ("2.15.0", 135)
        && PythonInstaller.PickCudaWheel(armIndex, armTorch, 134) == ("2.15.0", 134)
        && PythonInstaller.PickCudaWheel(armIndex, armTorch, 126) is null);
    // 2026-12-16: torch 2.16.0 was on the index before its release, and cu135 had no torchvision but the one from 2017.
    const string x64Torch = @"torch-(?<v>\d+\.\d+\.\d+)(\+|%2B)cu(?<cu>\d+)-cp313-cp313-win_amd64\.whl";
    const string x64Index = "torch-2.15.0%2Bcu132-cp313-cp313-win_amd64.whl torch-2.15.0%2Bcu134-cp313-cp313-win_amd64.whl "
        + "torch-2.16.0%2Bcu134-cp313-cp313-win_amd64.whl torch-2.16.0%2Bcu135-cp313-cp313-win_amd64.whl";
    var visionTags = PythonInstaller.CudaTags("torchvision-0.2.0-py2.py3-none-any.whl torchvision-0.29.1%2Bcu132-cp313-cp313-win_amd64.whl "
        + "torchvision-0.29.2%2Bcu134-py3-none-win_amd64.whl", "win_amd64");
    Check("torch: no CUDA version without a torchvision, nothing newer than the release",
        visionTags.SetEquals([132, 134])
        && PythonInstaller.PickCudaWheel(x64Index, x64Torch, 135, visionTags, new Version(2, 15, 0)) == ("2.15.0", 134)
        && PythonInstaller.PickCudaWheel(x64Index, x64Torch, 135, visionTags, new Version(2, 16, 0)) == ("2.16.0", 134));
    Check("version: build number from the Git commit, nothing without one",
        AppVersion.Build("0.17.2+309c58dc26ca947a2e9e2c3780f5809d10e02166") == " (build 309c58d)" && AppVersion.Build("0.17.2") == "" && AppVersion.Build(null) == "");
    // DRCT-L on an RTX 5090: 720p -> 4K peaks at 29 GB whole-frame, 19 GB with 768 px tiles; presets use 512 px below 48 GB.
    Check("presets: DRCT-L on NVIDIA from 24 GB VRAM", Presets.BuiltIn(34, 24).Any(p => p.Name.Contains("DRCT"))
                                                     && !Presets.BuiltIn(23, 16).Any(p => p.Name.Contains("DRCT")));
    Check("diffusion: every big file has a hash and a pinned revision", DiffusionCatalog.All.SelectMany(m => m.Files)
        .All(f => f.Revision.Length == 40 && (f.Size < 10_000_000 || f.Sha256.Length == 64)));
    var dsup = new EngineSettings { Engine = EngineKind.Supir, Model = "nope", Scale = 3, Tta = true };
    EngineCatalog.Normalize(dsup);
    if (SystemHardware.MemoryGB >= 24)
        Check("diffusion: SUPIR normalizes to an offered model and scale", dsup.Model == "v0Q" && dsup.Scale is 2 or 4 && !dsup.Tta
                                                                         && EngineCatalog.Tag(dsup).StartsWith("supir-v0Q-x"));
    else
        Check("diffusion: below 24 GB SUPIR falls back to Real-ESRGAN and is not offered", dsup.Engine == EngineKind.RealEsrgan
            && EngineCatalog.Available.All(e => !e.IsDiffusion));

    // player and previews
    var mp4 = new MediaInfo { Path = "a.mp4", Width = 1920, Height = 1080, Fps = 24000 / 1001.0, FormatName = "mov,mp4,m4a,3gp,3g2,mj2", FrameCountEstimate = 1000 };
    var mpg = new MediaInfo { Path = "a.mpg", Width = 720, Height = 480, Fps = 30000 / 1001.0, FormatName = "mpeg", FormatStart = 0.522, VideoStart = 0.533, FrameCountEstimate = 900 };
    var (s0, t0) = FrameReader.Seek(mp4, 0);
    var (s1, t1) = FrameReader.Seek(mp4, 240);
    var (s2, t2) = FrameReader.Seek(mpg, 600);
    Check("player: indexed containers seek directly, MPEG trims on its own timestamps",
        s0.Count == 0 && t0 is null && s1.SequenceEqual(["-ss", "9.999573"]) && t1 is null
        && s2.SequenceEqual(["-copyts", "-ss", "18.011658"]) && t2 == "trim=start=20.544658,setpts=PTS-STARTPTS");
    var (s3, t3) = FrameReader.Seek(mp4, 240, inputSeek: false);
    Check("fields: after a field filter even indexed containers trim on timestamps",
        s3.SequenceEqual(["-copyts", "-ss", "7.999573"]) && t3 == "trim=start=9.999573,setpts=PTS-STARTPTS");

    // fields: idet per-frame output -> scan type
    static List<FieldSample> Frames(string pattern, int n) =>
        Enumerable.Range(0, n).Select(i => pattern[i % pattern.Length]).Select(c => c switch
        {
            'T' => new FieldSample('n', 't'), 'B' => new FieldSample('n', 'b'), 'P' => new FieldSample('n', 'p'),
            'r' => new FieldSample('t', 't'), 's' => new FieldSample('b', 't'), 'R' => new FieldSample('t', 'p'),
            _ => new FieldSample('n', 'u'),
        }).ToList();
    var idet = """
        frame:0    pts:0       pts_time:0
        lavfi.idet.repeated.current_frame=neither
        lavfi.idet.single.current_frame=tff
        lavfi.idet.multiple.current_frame=tff
        frame:1    pts:3003    pts_time:0.0333667
        lavfi.idet.repeated.current_frame=top
        lavfi.idet.single.current_frame=progressive
        """;
    Check("fields: idet lines parsed", ScanAnalysis.ParseIdet(idet) is [{ Repeat: 'n', Single: 't' }, { Repeat: 't', Single: 'p' }]);
    ScanType Scan(string flag, params string[] sections) => ScanAnalysis.Classify(sections.Select(p => (IReadOnlyList<FieldSample>)Frames(p, 400)).ToList(), flag).Type;
    Check("fields: interlaced, telecined, progressive and mixed sections are told apart",
        Scan("tt", "T") == ScanType.Interlaced
        && Scan("", "TTrTs") == ScanType.Telecined            // a repeated field on 2 of every 5 frames
        && Scan("progressive", "TBTBP") == ScanType.Progressive // fine detail fooling idet: both field orders
        && Scan("progressive", "P") == ScanType.Progressive
        && Scan("", "TTrTs", "T", "P") == ScanType.Mixed
        && Scan("tt", "RRRRR") == ScanType.Interlaced           // no motion: the flag decides
        && Scan("progressive", "RRRRR") == ScanType.Progressive
        && Scan("", "TTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTP") == ScanType.Interlaced);
    Check("fields: field order from the frames, else the flag",
        ScanAnalysis.Classify([Frames("B", 400)], "tt").TopFieldFirst == false
        && ScanAnalysis.Classify([Frames("P", 400)], "bb").TopFieldFirst == false
        && ScanAnalysis.Classify([Frames("P", 400)], "").TopFieldFirst);
    // Fields as flat grey images: each parity steps by 10 per frame; a repeated field keeps the last value.
    byte[] Fields(int frames, Func<int, int, bool> repeat)
    {
        int size = ScanAnalysis.CadenceW * ScanAnalysis.CadenceH;
        var data = new byte[2 * frames * size];
        for (int p = 0; p < 2; p++)
        {
            int v = 0;
            for (int i = 0; i < frames; i++)
            {
                if (i > 0 && !repeat(i, p)) v = (v + 10) % 250;
                Array.Fill(data, (byte)v, (2 * i + p) * size, size);
            }
        }
        return data;
    }
    var rnd = new Random(5);
    Check("fields: the 3:2 beat is found field by field; motion or scattered quiet fields are not film",
        ScanAnalysis.FilmBeat(Fields(240, (i, p) => i % 5 == (p == 0 ? 1 : 3))) < 0.1
        && ScanAnalysis.FilmBeat(Fields(240, (i, p) => false)) > 0.95
        && ScanAnalysis.FilmBeat(Fields(240, (i, p) => rnd.Next(10) == 0)) > 0.91
        && ScanAnalysis.FilmBeat(Fields(240, (i, p) => i % 5 == 1), anyOffset: true) < 0.1     // whole frames repeated
        && ScanAnalysis.FilmBeat(Fields(60, (i, p) => i % 5 == 1)) is null                     // too few blocks to tell
        && ScanAnalysis.FilmBeat(Fields(240, (i, p) => true)) is null                          // nothing moves
        && ScanAnalysis.Classify([Frames("T", 240)], "tt", [0.5]).Type == ScanType.Telecined
        && ScanAnalysis.Classify([Frames("T", 240)], "tt", [0.97]).Type == ScanType.Interlaced);
    ScanReport Film(int film, int tape, int unclear = 0) => ScanAnalysis.Classify(
        Enumerable.Repeat((IReadOnlyList<FieldSample>)Frames("T", 240), film + tape + unclear).ToList(), "tt",
        Enumerable.Repeat((double?)0.5, film).Concat(Enumerable.Repeat((double?)0.97, tape)).Concat(Enumerable.Repeat((double?)0.89, unclear)).ToList());
    var ntscRate = new MediaInfo { Fps = 30000 / 1001.0 };
    Check("fields: a mixed show follows its larger part, and unclear sections count for neither",
        Film(1, 11) is { Type: ScanType.Mixed } tape1 && FieldProcessing.Recommend(tape1, ntscRate) == FieldMode.DeinterlaceDouble
        && Film(9, 3) is { Type: ScanType.Mixed } film1 && FieldProcessing.Recommend(film1, ntscRate) == FieldMode.InverseTelecine
        && Film(8, 0, 4) is { Type: ScanType.Telecined, Confidence: < 0.85 and > 0.6 }
        && ScanAnalysis.SectionBeat(Fields(240, (i, p) => i % 5 == 1), combed: false) < 0.1
        && ScanAnalysis.SectionBeat(Fields(240, (i, p) => i % 5 == 1), combed: true) > 0.4
        && ScanAnalysis.Classify([.. Enumerable.Repeat(Frames("P", 240), 12)], "", [0.2, .. Enumerable.Repeat((double?)1, 11)]).Type == ScanType.Progressive
        && ScanAnalysis.Classify([.. Enumerable.Repeat(Frames("P", 240), 12)], "", [.. Enumerable.Repeat((double?)0.2, 12)]).Type == ScanType.Telecined
        && Film(0, 12) is { Type: ScanType.Interlaced, Confidence: 1 });
    byte[] Pictures(int n, Func<int, bool> repeat)
    {
        int size = ScanAnalysis.CadenceW * ScanAnalysis.CadenceH, v = 0;
        var data = new byte[n * size];
        for (int i = 0; i < n; i++) { if (i > 0 && !repeat(i)) v = (v + 10) % 400; Array.Fill(data, (byte)(v < 200 ? v : 400 - v), i * size, size); }
        return data;
    }
    RepeatPattern Repeats(Func<int, bool> repeat) => ScanAnalysis.Agree(ScanAnalysis.FindRepeats(Pictures(240, repeat)));
    var p60 = new MediaInfo { Fps = 60000 / 1001.0, FrameRate = "60000/1001", Duration = 10, FrameCountEstimate = 599 };
    var removed = FieldProcessing.Plan(FieldMode.Auto, p60, new ScanReport(ScanType.Progressive, true, "") { Repeats = RepeatPattern.ThreeTwo });
    Check("repeats: film stored 3 + 2 times and doubled frames are told from real motion, and the rate follows",
        Repeats(i => i % 5 is 1 or 2 or 4) == RepeatPattern.ThreeTwo && Repeats(i => i % 2 == 1) == RepeatPattern.Pairs
        && Repeats(i => i % 5 == 2) == RepeatPattern.OneInFive
        && Repeats(i => (i + i / 60) % 5 is 1 or 2 or 4) == RepeatPattern.ThreeTwo      // a beat that slips
        && Repeats(i => i % 6 != 0) == RepeatPattern.None                              // held drawings fit any pattern
        && Repeats(i => false) == RepeatPattern.None && Repeats(i => rnd.Next(2) == 0) == RepeatPattern.None && Repeats(i => true) == RepeatPattern.None
        && removed.Mode == FieldMode.RemoveRepeats && FieldProcessing.Apply(p60, removed) is { FrameRate: "24000/1001", FrameCountEstimate: 240 });
    Check("rate: counted from timestamps in any order",
        MediaProbe.CountFps(string.Join('\n', Enumerable.Range(0, 300).Select(i => ((i ^ 1) * 1001 / 30000.0).ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture)))) is > 29.9 and < 30.05
        && MediaProbe.CountFps("0.0\n1.0") is null);
    double RainbowShare(Func<int, float> colour)
    {
        const int w = 64, h = 64;
        var counter = new RainbowCounter(w, h);
        var luma = new float[w * h];
        for (int i = 0; i < luma.Length; i++) luma[i] = 60 + (i * 37 % 101);     // a still, detailed picture
        for (int f = 0; f < 60; f++)
        {
            var u = new float[w * h];
            Array.Fill(u, 128 + colour(f));
            counter.Add(luma, u, (float[])u.Clone());
        }
        return counter.Share;
    }
    Check("clean-up scan: colour that reverses every 4 fields is a rainbow; steady or slowly changing colour is not",
        RainbowShare(f => f % 8 < 4 ? 6 : -6) > 0.9
        && RainbowShare(f => 0) == 0
        && RainbowShare(f => f * 0.5f) == 0
        && new CleanupFindings(0.001, 0).Rainbows && !new CleanupFindings(0.0001, 0.01).Any && new CleanupFindings(0, 0.2).Blends);
    var ntsc = new MediaInfo { Path = "a.mpg", Width = 720, Height = 480, FrameRate = "30000/1001", Fps = 30000 / 1001.0, Duration = 10, FrameCountEstimate = 300, FieldOrder = "tt", VideoCodec = "mpeg2video" };
    var pal = new MediaInfo { Path = "b.mpg", Width = 720, Height = 576, FrameRate = "25/1", Fps = 25, Duration = 10, FrameCountEstimate = 250, FieldOrder = "bb" };
    var dbl = FieldProcessing.Plan(FieldMode.DeinterlaceDouble, ntsc, null);
    var ivtc = FieldProcessing.Plan(FieldMode.InverseTelecine, ntsc, null);
    var palDbl = FieldProcessing.Plan(FieldMode.Auto, pal, new ScanReport(ScanType.Interlaced, false, ""));
    Check("fields: filters and the rate after them",
        dbl.Filter == "bwdif=mode=send_field:parity=tff:deint=all"
        && FieldProcessing.Apply(ntsc, dbl) is { FrameRate: "60000/1001", FrameCountEstimate: 599, FieldOrder: "progressive" }
        && ivtc.Filter == "fps=30000/1001,fieldmatch=order=tff:combmatch=full,bwdif=mode=send_frame:parity=tff:deint=interlaced,decimate"
        && FieldProcessing.Apply(ntsc, ivtc) is { FrameRate: "24000/1001", FrameCountEstimate: 240 }
        && palDbl is { Mode: FieldMode.DeinterlaceDouble, Filter: "bwdif=mode=send_field:parity=bff:deint=all" }
        && FieldProcessing.Apply(pal, palDbl).FrameRate == "50/1"
        && FieldProcessing.Plan(FieldMode.Deinterlace, pal, null).Filter == "bwdif=mode=send_frame:parity=bff:deint=all"
        && FieldProcessing.Plan(FieldMode.Auto, ntsc, null).Filter is null
        && FieldProcessing.Plan(FieldMode.Off, ntsc, new ScanReport(ScanType.Interlaced, true, "")).Filter is null
        && FieldProcessing.Apply(ntsc, FieldPlan.None) == ntsc);
    // Shimmer: a still picture whose noise changes every frame by +-1 level measures 2 (the frame-to-frame difference);
    // the same noise frozen measures 0; a picture that keeps moving has no still area to judge.
    ShimmerFindings Shimmer(Func<int, int, float> pixel)
    {
        var meter = new ShimmerMeter(64, 48);
        for (int f = 0; f < 30; f++)
        {
            var y = new float[64 * 48];
            for (int i = 0; i < y.Length; i++) y[i] = pixel(f, i);
            meter.Add(y);
        }
        return meter.Result;
    }
    var noisy = Shimmer((f, i) => 100 + ((f + i) % 2 == 0 ? 1 : -1));
    var frozen = Shimmer((f, i) => 100 + (i % 2 == 0 ? 1 : -1));
    var moving = Shimmer((f, i) => (i % 64 + f * 7) % 32 * 8);
    Check("shimmer scan: changing noise on a still picture counts, frozen noise and motion do not",
        Math.Abs(noisy.Level - 2) < 1e-6 && noisy.StillShare > 0.99 && noisy.Steady
        && frozen.Level == 0 && !frozen.Steady
        && moving.StillShare == 0 && !moving.Steady
        && ShimmerScan.Applies(ntsc) && ShimmerScan.Applies(pal) && !ShimmerScan.Applies(new MediaInfo { Width = 1920, Height = 1080 })
        && ShimmerScan.Filter(pal, new ScanReport(ScanType.Interlaced, false, "")) == "bwdif=mode=send_frame:parity=bff:deint=all"
        && ShimmerScan.Filter(ntsc, new ScanReport(ScanType.Telecined, true, ""))!.Contains("fieldmatch")
        && ShimmerScan.Filter(ntsc, new ScanReport(ScanType.Progressive, true, "")) is null);
    bool palIvtcRefused;
    try { FieldProcessing.Plan(FieldMode.InverseTelecine, pal, null); palIvtcRefused = false; } catch (InvalidOperationException) { palIvtcRefused = true; }
    Check("fields: Auto per scan type; no inverse telecine outside 29.97 / 30 fps", palIvtcRefused
        && FieldProcessing.Recommend(new(ScanType.Telecined, true, ""), ntsc) == FieldMode.InverseTelecine
        && FieldProcessing.Recommend(new(ScanType.Mixed, true, ""), ntsc) == FieldMode.InverseTelecine
        && FieldProcessing.Recommend(new(ScanType.Telecined, true, ""), pal) == FieldMode.DeinterlaceDouble
        && FieldProcessing.Recommend(new(ScanType.SoftTelecine, true, ""), ntsc) == FieldMode.Off
        && FieldProcessing.Recommend(new(ScanType.Progressive, true, ""), ntsc) == FieldMode.Off);
    Check("fields: soft telecine from the rates", ScanAnalysis.IsSoftTelecine(new MediaInfo { VideoCodec = "mpeg2video", RFrameRate = "30000/1001", Fps = 24000 / 1001.0 })
        && !ScanAnalysis.IsSoftTelecine(ntsc) && FieldProcessing.MultiplyRate("25", 2, 1) == "50");
    // A MakeMKV remux of a soft-telecined DVD (Tales from the Cryptkeeper): both rates say 29.97, the tags count film frames.
    MediaInfo Remux(string codec, string frames, string duration) => MediaProbe.Parse("x.mkv", $$$"""
        {"streams":[{"index":0,"codec_name":"{{{codec}}}","codec_type":"video","width":720,"height":480,"r_frame_rate":"30000/1001",
          "avg_frame_rate":"30000/1001","tags":{"language":"eng","NUMBER_OF_FRAMES-eng":"{{{frames}}}","DURATION-eng":"{{{duration}}}"}}],
         "format":{"format_name":"matroska,webm","duration":"1368.116000"}}
        """);
    var film = Remux("mpeg2video", "32808", "00:22:48.116750000");
    var video = Remux("mpeg2video", "41003", "00:22:48.116750000");
    var h264 = Remux("h264", "32808", "00:22:48.116750000");
    Check("fields: soft telecine in an MKV remux, from its frame count tags",
        film.FrameRate == "24000/1001" && film.FrameCountEstimate == 32808 && ScanAnalysis.IsSoftTelecine(film)
        && video.FrameRate == "30000/1001" && !ScanAnalysis.IsSoftTelecine(video)
        && h264.FrameRate == "30000/1001" && !ScanAnalysis.IsSoftTelecine(h264));
    // WKRP's DVD remux: ffprobe says 59.94 (19001/317) for 29.97 interlaced frames; the tags count 44846 in 24:56.
    var wkrp = MediaProbe.Parse("x.mkv", """
        {"streams":[{"index":0,"codec_name":"mpeg2video","codec_type":"video","width":720,"height":480,"field_order":"tt",
          "r_frame_rate":"19001/317","avg_frame_rate":"19001/317","tags":{"NUMBER_OF_FRAMES-eng":"44846","DURATION-eng":"00:24:56.361000000"}}],
         "format":{"format_name":"matroska,webm","duration":"1496.361000"}}
        """);
    var real60 = MediaProbe.Parse("x.mkv", """
        {"streams":[{"index":0,"codec_name":"h264","codec_type":"video","width":1280,"height":720,
          "r_frame_rate":"60000/1001","avg_frame_rate":"60000/1001","tags":{"NUMBER_OF_FRAMES":"89692","DURATION":"00:24:56.361000000"}}],
         "format":{"format_name":"matroska,webm","duration":"1496.361000"}}
        """);
    Check("rate: an MKV remux reported at its field rate takes the frame rate its tags count",
        wkrp.FrameRate == "30000/1001" && wkrp.FrameCountEstimate == 44846 && wkrp.RateFromTags && !ScanAnalysis.IsSoftTelecine(wkrp)
        && FieldProcessing.MultiplyRate(wkrp.FrameRate, 2, 1) is "60000/1001" && real60.FrameRate == "60000/1001");

    Check("resume: segments an older version made at another frame rate are not reused",
        !VideoUpscaler.SameRate(2 * 19001 / 317.0, 60000 / 1001.0) && !VideoUpscaler.SameRate(60000 / 1001.0, 30000 / 1001.0)
        && !VideoUpscaler.SameRate(30000 / 1001.0, 24000 / 1001.0) && !VideoUpscaler.SameRate(0, 25) && !VideoUpscaler.SameRate(25, 24)
        && VideoUpscaler.SameRate(60000 / 1001.0, 60000 / 1001.0) && VideoUpscaler.SameRate(19001 / 317.0, 60000 / 1001.0));

    Check("rainbows: only where 4 fields are a known number of frames",
        RainbowFilter.StepFor(pal, palDbl) == 4 && RainbowFilter.StepFor(pal, FieldProcessing.Plan(FieldMode.Deinterlace, pal, null)) == 2
        && RainbowFilter.StepFor(pal, FieldPlan.None) == 0 && RainbowFilter.StepFor(ntsc, dbl) == 0 && RainbowFilter.StepFor(ntsc, ivtc) == 0
        && RainbowFilter.StepFor(new MediaInfo { Fps = 50 }, FieldPlan.None) == 4);
    // 30 frames of 64x48: grey with stripes of false colour at chroma (4..7, 4..7) that reverse every 4 frames, and a coloured
    // block (chroma 8x8, brighter than the background) that moves 2 chroma pixels per frame along the bottom.
    const int rw = 64, rh = 48, rcw = 32, rch = 24, frames = 30;
    var clip = new ushort[frames * (rw * rh + 2 * rcw * rch)];
    int size = clip.Length / frames;
    for (int f = 0; f < frames; f++)
    {
        var fr = clip.AsSpan(f * size, size);
        fr[..(rw * rh)].Fill(400);
        fr[(rw * rh)..].Fill(512);
        for (int y = 4; y < 8; y++) for (int x = 4; x < 8; x++) fr[rw * rh + y * rcw + x] = (ushort)(512 + ((f / 4 + x / 2) % 2 == 0 ? 60 : -60));
        for (int y = 14; y < 22; y++) for (int x = 0; x < 8; x++)
        {
            int cx = (x + 2 * f) % rcw;
            fr[rw * rh + rcw * rch + y * rcw + cx] = 800;
            for (int k = 0; k < 4; k++) fr[(2 * y + k / 2) * rw + 2 * cx + k % 2] = 700;
        }
    }
    ushort[] Derainbow(int from)
    {
        using var input = new MemoryStream(System.Runtime.InteropServices.MemoryMarshal.AsBytes(clip.AsSpan(Math.Max(0, from - 4) * size)).ToArray());
        using var result = new MemoryStream();
        new RainbowFilter(rw, rh, "yuv420p10le", 4).RunAsync(input, result, Math.Min(4, from), CancellationToken.None).GetAwaiter().GetResult();
        return System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(result.ToArray()).ToArray();
    }
    var clean = Derainbow(0);
    bool calm = true, lumaKept = true, motionKept = true;
    for (int f = 0; f < frames && clean.Length == clip.Length; f++)
    {
        lumaKept &= clean.AsSpan(f * size, rw * rh).SequenceEqual(clip.AsSpan(f * size, rw * rh));
        calm &= Math.Abs(clean[f * size + rw * rh + 5 * rcw + 5] - 512) <= 1;
        int v = f * size + rw * rh + rcw * rch + 18 * rcw;
        for (int x = 0; x < rcw; x++) motionKept &= Math.Abs(clean[v + x] - clip[v + x]) <= 2;
    }
    Check("rainbows: false colour cancelled, every frame kept, brightness and moving colour untouched" + (calm && lumaKept && motionKept ? "" : $" (calm {calm}, brightness {lumaKept}, motion {motionKept})"),
        clean.Length == clip.Length && calm && lumaKept && motionKept);
    Check("rainbows: a resumed job gets the same frames", new[] { 1, 3, 4, 13, 29 }.All(n => Derainbow(n).AsSpan().SequenceEqual(clean.AsSpan(n * size))));

    Check("blends: only interlaced 25 fps video that is deinterlaced here; decoded per field, output at 25 fps",
        BlendRemover.CanUse(pal, palDbl) && BlendRemover.CanUse(pal, FieldProcessing.Plan(FieldMode.Deinterlace, pal, null))
        && !BlendRemover.CanUse(pal, FieldPlan.None) && !BlendRemover.CanUse(ntsc, dbl)
        && BlendRemover.Fields(pal, FieldProcessing.Plan(FieldMode.Deinterlace, pal, null)).Mode == FieldMode.DeinterlaceDouble
        && RainbowFilter.StepFor(pal, BlendRemover.Fields(pal, palDbl)) == 4
        && BlendRemover.Output(pal, BlendRemover.Fields(pal, palDbl)).Fps == pal.Fps);
    // Scene 1 mixes the second field of each frame, scene 2 the first; one noisy frame must not flip the choice.
    var mixScores = new List<float>();
    for (int k = 0; k < 20; k++) mixScores.AddRange(k == 5 ? [0.9f, 0.8f] : [0, 0.9f]);
    for (int k = 0; k < 20; k++) mixScores.AddRange([0.9f, 0]);
    mixScores.Add(0.5f);
    var chosen = BlendRemover.Choose(mixScores);
    Check("blends: the clean field per scene, changing sides only at the cut",
        chosen.Length == 40 && chosen.Take(20).All(p => p == 0) && chosen.Skip(20).All(p => p == 1));
    byte[] PickFrames(byte[] picks, long firstPair, int writeSize)
    {
        // Frames of 3 bytes, each byte = its field number; written in pieces that do not follow the frames.
        var fieldsIn = Enumerable.Range((int)(2 * firstPair), 8).SelectMany(i => new[] { (byte)i, (byte)i, (byte)i }).ToArray();
        using var kept = new MemoryStream();
        var pick = new BlendRemover.PickStream(kept, 3, picks, firstPair);
        for (int at = 0; at < fieldsIn.Length; at += writeSize)
            pick.WriteAsync(fieldsIn.AsMemory(at, Math.Min(writeSize, fieldsIn.Length - at))).AsTask().GetAwaiter().GetResult();
        return kept.ToArray();
    }
    byte[] pairPicks = [0, 1, 1, 0, 1, 0];
    Check("blends: one field per frame kept, also from a resume point",
        PickFrames(pairPicks, 0, 5).SequenceEqual(new byte[] { 0, 0, 0, 3, 3, 3, 5, 5, 5, 6, 6, 6 })
        && PickFrames(pairPicks, 2, 2).SequenceEqual(new byte[] { 5, 5, 5, 6, 6, 6, 9, 9, 9, 10, 10, 10 })
        && PickFrames(pairPicks, 4, 7).SequenceEqual(new byte[] { 9, 9, 9, 10, 10, 10, 12, 12, 12, 14, 14, 14 }));

    Check("player: frames shrink to fit, keeping even sizes", FrameReader.FitSize(mp4, 192, 108) == (192, 108)
        && FrameReader.FitSize(mpg, 0, 0) == (720, 480) && FrameReader.FitSize(mpg, 160, 90) == (136, 90));
    Check("preview: start moves back so the section ends inside the video",
        PreviewEncoder.ClampStart(mp4, 990, 10) == 1000 - 240 && PreviewEncoder.ClampStart(mp4, 5, 10) == 5 && PreviewEncoder.ClampStart(mpg, -3, 30) == 0);
    var pvDir = PreviewEncoder.Folder(Path.Combine(Path.GetTempPath(), "uf-selftest-pv"), "/x/My Film.mkv");
    Directory.CreateDirectory(pvDir);
    File.WriteAllText(Path.Combine(pvDir, "My_Film_f4071_20s_realesrgan-av3-x2_rife-v4.6-2x.mkv"), "");
    File.WriteAllText(Path.Combine(pvDir, "cut_My_Film_f9_10s.mkv"), "");
    var pvs = PreviewEncoder.List(Path.Combine(Path.GetTempPath(), "uf-selftest-pv"), "/x/My Film.mkv");
    Check("preview: finished previews are listed with their section and settings", pvs.Count == 1 && pvs[0].StartFrame == 4071
        && pvs[0].Seconds == 20 && pvs[0].Tag == "realesrgan-av3-x2_rife-v4.6-2x" && pvs[0].Label(24000 / 1001.0) == "2:49 +20s · realesrgan-av3-x2_rife-v4.6-2x");
    Directory.Delete(Path.Combine(Path.GetTempPath(), "uf-selftest-pv"), true);

    // output size
    OutputSettings Res(string id, ResizeFit fit = ResizeFit.Fit, int cw = 0, int ch = 0) => new() { Resolution = id, Fit = fit, CustomWidth = cw, CustomHeight = ch };
    double dvdSar = 8 / 9.0;
    Check("size: engine scale = no plan", OutputResolution.Plan(Res("model"), 720, 480, dvdSar) is null);
    var fhd = OutputResolution.Plan(Res("1920x1080"), 720, 480, dvdSar)!;
    Check("size: anamorphic DVD fits 1080p as 4:3 square pixels", fhd is { Width: 1440, Height: 1080, SquarePixels: true } && Math.Abs(fhd.NeededScale(720, 480) - 2.25) < 1e-9);
    var crop = OutputResolution.Plan(Res("1920x1080", ResizeFit.Crop), 720, 480, dvdSar)!;
    Check("size: crop covers then cuts", crop is { Width: 1920, Height: 1080, ScaledWidth: 1920, ScaledHeight: 1440 }
        && crop.Filter(2160, 1440) == "scale=1920:1440:flags=lanczos+accurate_rnd+full_chroma_int,crop=1920:1080:0:180");
    var pad = OutputResolution.Plan(Res("1920x1080", ResizeFit.Pad), 720, 480, dvdSar)!;
    Check("size: pad centres with even bars", pad.Filter(2160, 1440)!.EndsWith(",pad=1920:1080:240:0:black"));
    Check("size: factor sizes keep the pixel aspect", OutputResolution.Plan(Res("2x"), 720, 480, dvdSar) is { Width: 1440, Height: 960, SquarePixels: false }
        && OutputResolution.Plan(Res("original"), 720, 480, dvdSar)!.Filter(1440, 960) is { } of && of.StartsWith("scale=720:480")
        && OutputResolution.Plan(Res("2x"), 720, 480, dvdSar)!.Filter(1440, 960) is null);
    Check("size: custom with one side follows the aspect", OutputResolution.Plan(Res("custom", cw: 0, ch: 1080), 1920, 800, 1) is { Width: 2592, Height: 1080 }
        && OutputResolution.Plan(Res("custom", cw: 1001, ch: 0), 1920, 1080, 1) is { Width: 1002, Height: 564 });
    var ps2 = new EngineSettings { Engine = EngineKind.RealEsrgan, Model = "realesr-animevideov3", Scale = 2 };
    EngineCatalog.PickScale(ps2, 2.25);
    var ps3 = new EngineSettings { Engine = EngineKind.RealEsrgan, Model = "realesr-animevideov3", Scale = 2 };
    EngineCatalog.PickScale(ps3, 9);
    var ps4 = new EngineSettings { Engine = EngineKind.Waifu2x, Model = "models-cunet", Scale = 2, Noise = -1 };
    EngineCatalog.PickScale(ps4, 1);
    var ps5 = new EngineSettings { Engine = EngineKind.RealCugan, Model = "models-se", Scale = 2, Noise = 1 };
    EngineCatalog.PickScale(ps5, 3);
    Check("size: engine scale = smallest that reaches the size, else the largest", ps2.Scale == 3 && ps3.Scale == 4);
    Check("size: scales without the denoise level are skipped or the level moves", ps4.Scale == 2 && ps4.Noise == -1
        && ps5.Scale == 3 && ps5.Noise is 0 or 3);
    Check("size: resize goes before the colour conversion", string.Join(' ', VideoCodecs.EncodeArgs(VideoCodec.ProRes422HQ, sd, false, fhd, 2160, 1440))
        .Contains("-vf scale=1440:1080:flags=lanczos+accurate_rnd+full_chroma_int,scale=out_color_matrix=bt709"));
    Check("omdb: links resolve to a model file", OpenModelDb.ResolveLinkAsync("https://github.com/a/b/releases/download/v1/4x-Foo.safetensors", CancellationToken.None)
        .GetAwaiter().GetResult() is { Id: "4x-Foo", FileName: "4x-Foo.safetensors", Unsupported: null, DownloadUrl: not null });

    var dir = Path.Combine(Path.GetTempPath(), "uf-selftest");
    Directory.CreateDirectory(dir);
    var png = Path.Combine(dir, "size.png");
    new PngWriter(37, 21).WriteAsync(png, new byte[37 * 21 * 3], CancellationToken.None).GetAwaiter().GetResult();
    Check("png: size read from the header", PngWriter.ReadSize(png) == (37, 21));
    var qfile = Path.Combine(dir, "queue.json");
    var qmedia = Path.Combine(dir, "a.mkv");
    File.WriteAllText(qmedia, "");
    QueueStore.Save([new() { Path = qmedia, State = "Running" }, new() { Path = Path.Combine(dir, "gone.mkv") }], qfile);
    var q = QueueStore.Load(qfile);
    Check("queue: running comes back stopped, missing files dropped", q.Count == 1 && q[0].State == "Stopped" && q[0].Stage.Length > 0);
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
        // FFmpeg decodes the PNG to raw RGB; its SHA-256 must equal the source pixels'.
        var psi = new System.Diagnostics.ProcessStartInfo(ToolManager.Require(ToolCatalog.FFmpeg))
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-v", "error", "-i", file, "-f", "rawvideo", "-pix_fmt", "rgb24", "-" }) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        var errTask = p.StandardError.ReadToEndAsync();
        var got = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(p.StandardOutput.BaseStream)).ToLowerInvariant();
        await p.WaitForExitAsync();
        var want = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(rgb)).ToLowerInvariant();
        bool ok = got == want;
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} PNG {w}x{h} decodes bit-exact" + (ok ? "" : ": " + (await errTask).Trim()));
        if (!ok) fails++;
        File.Delete(file);
    }
    return fails == 0 ? 0 : 1;
}

static async Task<int> InstallAsync(string[] only)
{
    var settings = new AppSettings();
    var tm = new ToolManager(settings);
    int fails = 0;
    // The diffusion engines (several GB of packages and weights, GPU only) are installed only when named.
    foreach (var st in tm.GetStatuses().Where(s => only.Length == 0 ? s.Definition.Category != ToolCategory.Diffusion : only.Contains(s.Definition.Id)))
    {
        try
        {
            string last = "";
            await tm.InstallAsync(st, new SyncInstallProgress(p => { if (p.Stage != last) { last = p.Stage; Console.WriteLine("     " + p.Stage); } }), CancellationToken.None);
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
        Fp16 = Get("fp16", "1") == "1",
        Steady = Get("steady", "0") == "1",
        MatchColours = Get("colours", "1") == "1",
        Steps = int.Parse(Get("steps", "0")),
    };
    engine.Model = Get("model", EngineCatalog.Get(engine.Engine).Models.FirstOrDefault()?.Id ?? "");
    var output = new OutputSettings
    {
        VideoCodec = Enum.Parse<VideoCodec>(Get("codec", "ProRes422HQ"), true),
        Container = Enum.Parse<VideoContainer>(Get("container", "Mkv"), true),
        ImageFormat = Enum.Parse<ImageFormat>(Get("format", "Png"), true),
        ChunkFrames = int.Parse(Get("chunk", "0")),
        Resolution = Get("res", OutputResolution.Model),
        CustomWidth = int.Parse(Get("cw", "0")),
        CustomHeight = int.Parse(Get("ch", "0")),
        Fit = Enum.Parse<ResizeFit>(Get("fit", "Fit"), true),
        Fields = Enum.Parse<FieldMode>(Get("fields", "Auto"), true),
        RemoveRainbows = Get("rainbows", "0") == "1",
        RemoveBlends = Get("unblend", "0") == "1",
        SmoothLines = Get("smooth", "0") == "1",
        CleanupOnly = Get("cleanup", "0") == "1",
    };
    if (Get("grain", "") is { Length: > 0 } look)
    {
        var g = output.Grain;
        g.Enabled = true;
        FilmGrain.ApplyLook(g, look.Contains('/') ? FilmGrain.CustomLook : look);
        if (look.Split('/').Select(v => double.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0).ToArray() is [var gs, var gm, var gh])
            (g.ShadowStrength, g.MidStrength, g.HighlightStrength) = (gs, gm, gh);
        g.Amount = int.Parse(Get("gamount", "100"));
        g.Color = int.Parse(Get("gcolor", g.Color.ToString()));
        if (double.TryParse(Get("gsize", ""), System.Globalization.CultureInfo.InvariantCulture, out var size)) g.ShadowSize = g.MidSize = g.HighlightSize = size;
        g.Only = Get("gonly", "0") == "1";
    }
    InterpolationSettings? interp = null;
    if (Get("interp", "") is { Length: > 0 } ie)
    {
        interp = new InterpolationSettings
        {
            Enabled = true,
            Engine = Enum.Parse<InterpolatorKind>(ie, true),
            Multiplier = int.Parse(Get("mult", "2")),
            SkipUpscale = Get("iskip", "0") == "1",
            Gpu = Get("igpu", "auto"),
        };
        interp.Model = Get("imodel", InterpolationCatalog.Get(interp.Engine).Models[0].Id);
    }
    if (Get("preset", "") is { Length: > 0 } presetName)
    {
        // Applies a preset the way the Upscale tab does (downloads its OpenModelDB model if needed).
        var preset = Presets.All().FirstOrDefault(p => p.Name.Equals(presetName, StringComparison.OrdinalIgnoreCase))
                     ?? throw new ArgumentException("No preset named " + presetName);
        var settings = new AppSettings { Output = output };
        Presets.Apply(preset, settings);
        if (preset.OmdbModelId.Length > 0) settings.Engine.Model = await Presets.EnsureModelAsync(preset, null, CancellationToken.None);
        engine = settings.Engine;
        interp = settings.Interpolation.Enabled ? settings.Interpolation : null;
        Console.WriteLine($"  preset {preset.Name}: {engine.Engine} {engine.Model} x{engine.Scale} tile {engine.TileSize}" +
                          (interp is null ? "" : $", {interp.Model} {interp.Multiplier}x"));
    }
    using var cts = new CancellationTokenSource();
    if (int.TryParse(Get("stopafter", ""), out var stopAfter)) cts.CancelAfter(TimeSpan.FromSeconds(stopAfter));
    double stopAt = double.TryParse(Get("stopat", ""), System.Globalization.CultureInfo.InvariantCulture, out var sa) ? sa : 2;
    string lastStage = "";
    var ctx = new UpscaleContext
    {
        Engine = engine,
        Output = output,
        Interpolation = interp,
        TempRoot = new AppSettings().ResolveTemp(),
        OutputDirectory = Get("out", ""),
        Log = l => Console.WriteLine("  " + l),
        Progress = new SyncProgress(p =>
        {
            if (p.Fraction >= stopAt && p.Fraction < 1 && !cts.IsCancellationRequested)
            {
                Console.WriteLine($"  stopping at {p.Fraction:P0}: {p.Stage}");
                cts.Cancel();
            }
            var stage = p.Stage.Split(" (")[0];
            if (stage != lastStage) { Console.WriteLine($"  [{p.Fraction:P0}] {p.Stage}"); lastStage = stage; }
        }),
    };
    var sw = System.Diagnostics.Stopwatch.StartNew();
    try
    {
        var result = double.TryParse(Get("preview", ""), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pv)
            ? await PreviewEncoder.RunAsync(input, (long)Math.Round(pv * (await MediaProbe.ProbeAsync(input)).Fps), int.Parse(Get("plen", "10")), ctx, cts.Token)
            : await Upscaler.RunAsync(input, ctx, cts.Token);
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

static async Task<int> GrabCheckAsync(string input, string[] frames)
{
    var m = await MediaProbe.ProbeAsync(input);
    Console.WriteLine($"  {m.Summary}, {m.ScanLabel}, pixel aspect {m.PixelAspect:0.###}");
    var want = frames.Select(long.Parse).ToList();
    // Reference: every frame decoded in order, keeping the wanted ones.
    var reference = new Dictionary<long, byte[]>();
    using (var stream = new FrameReader.FrameStream(m, 0, 0, 0))
        for (long i = 0; i <= want.Max(); i++)
        {
            var f = await stream.ReadAsync(CancellationToken.None);
            if (f is null) break;
            reference[i] = (byte[])f.Bgra.Clone();
        }
    int fails = 0;
    foreach (var n in want)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var g = await FrameReader.GrabAsync(m, n, 0, 0, CancellationToken.None);
        bool ok = g is not null && reference.TryGetValue(n, out var r) && r.AsSpan().SequenceEqual(g.Bgra);
        // A stream started at n must begin with the same frame (playback from the playhead).
        using var st = new FrameReader.FrameStream(m, n, 0, 0);
        var first = await st.ReadAsync(CancellationToken.None);
        ok &= first is not null && g is not null && first.Bgra.AsSpan().SequenceEqual(g.Bgra);
        string got = g is null ? "none" : string.Join(",", reference.Where(r => r.Value.AsSpan().SequenceEqual(g.Bgra)).Select(r => r.Key));
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")} frame {n} ({sw.ElapsedMilliseconds} ms){(ok ? "" : $" got [{got}]")}");
        if (!ok) fails++;
    }
    var thumb = await FrameReader.GrabAsync(m, want.Max(), 160, 90, CancellationToken.None, keyframe: true);
    Console.WriteLine(thumb is { Width: <= 160, Height: <= 90 } ? $"PASS thumbnail {thumb.Width}x{thumb.Height}" : "FAIL thumbnail");
    if (thumb is null) fails++;
    return fails == 0 ? 0 : 1;
}

static async Task<int> GetModelsAsync(string[] ids)
{
    var cat = await OpenModelDb.LoadAsync(false, CancellationToken.None);
    int fails = 0;
    foreach (var id in ids)
    {
        var m = cat.Models.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        try
        {
            if (m is null) throw new KeyNotFoundException("not in the OpenModelDB catalog");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var file = await OpenModelDb.DownloadAsync(m, null, CancellationToken.None);
            var lm = ModelLibrary.Find(file)!;
            Console.WriteLine($"PASS {id} -> {file} ({lm.Size / 1e6:0.0} MB, {lm.Summary}) from {new Uri(OpenModelDb.DirectUrl(m.DownloadUrl!)).Host} in {sw.Elapsed.TotalSeconds:0.0}s");
        }
        catch (Exception ex)
        {
            fails++;
            Console.WriteLine($"FAIL {id}: {ex.Message}");
        }
    }
    return fails == 0 ? 0 : 1;
}

static async Task<int> OmdbStatsAsync()
{
    var cat = await OpenModelDb.LoadAsync(false, CancellationToken.None);
    var ok = cat.Models.Where(m => m.Unsupported is null).ToList();
    Console.WriteLine($"{cat.Models.Count} models, {ok.Count} runnable, {ok.Count(m => m.DownloadUrl is not null)} downloadable in-app, " +
                      $"{cat.Tags.Count} tags; fetched {cat.FetchedUtc:u}");
    foreach (var g in cat.Models.Where(m => m.Unsupported is not null).GroupBy(m => m.Unsupported!.Split(' ')[0]))
        Console.WriteLine($"  not runnable: {g.Count(),3} x {g.First().Unsupported}");
    return 0;
}

// Downloads diffusion weights: "seedvr2/3b", "flashvsr/turbo", "supir/v0Q".
static async Task<int> GetDiffusionAsync(string[] ids)
{
    int fails = 0;
    foreach (var id in ids)
    {
        var parts = id.Split('/');
        var kind = parts[0].ToLowerInvariant() switch { "seedvr2" => EngineKind.SeedVR2, "flashvsr" => EngineKind.FlashVsr, _ => EngineKind.Supir };
        var m = DiffusionCatalog.Get(kind, parts.ElementAtOrDefault(1) ?? "");
        if (m is null) { Console.WriteLine($"FAIL {id}: unknown model"); fails++; continue; }
        try
        {
            string last = "";
            await DiffusionCatalog.EnsureAsync(m, (stage, f) => { if (stage != last) { last = stage; Console.WriteLine("     " + stage); } }, CancellationToken.None);
            Console.WriteLine($"PASS {m.Label} -> {DiffusionCatalog.WeightsFolder(kind)}");
        }
        catch (Exception ex) { Console.WriteLine($"FAIL {id}: {ex.Message}"); fails++; }
    }
    return fails == 0 ? 0 : 1;
}

sealed class SyncProgress(Action<JobProgress> action) : IProgress<JobProgress>
{
    public void Report(JobProgress value) => action(value);
}

sealed class SyncInstallProgress(Action<InstallProgress> action) : IProgress<InstallProgress>
{
    public void Report(InstallProgress value) => action(value);
}
