using UpscaleForge.Core.Processes;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.Core.Engines;

public enum EngineKind { RealEsrgan, RealCugan, Waifu2x, PyTorch, RealSr, Srmd, SeedVR2, FlashVsr, Supir }

/// <summary>What the user picked on the engine panel. Persisted in settings and part of the video resume key.</summary>
public sealed class EngineSettings
{
    public EngineKind Engine { get; set; } = EngineKind.RealEsrgan;
    public string Model { get; set; } = "realesr-animevideov3";
    public int Scale { get; set; } = 2;
    /// <summary>Denoise level; meaning depends on the engine (see <see cref="EngineCatalog.NoiseLabel"/>).</summary>
    public int Noise { get; set; } = -1;
    /// <summary>Tile size in pixels; 0 = automatic (by available GPU memory).</summary>
    public int TileSize { get; set; }
    public bool Tta { get; set; }
    /// <summary>"auto", a GPU index ("0"), or "cpu" (Real-CUGAN only).</summary>
    public string Gpu { get; set; } = "auto";
    /// <summary>load:proc:save thread counts; empty = automatic (<see cref="EngineCatalog.FolderThreads"/>).</summary>
    public string Threads { get; set; } = "";
    /// <summary>PyTorch only: half precision on the GPU when the architecture supports it (about twice as fast).</summary>
    public bool Fp16 { get; set; } = true;
    /// <summary>
    /// PyTorch videos: blend each upscaled frame with up to 2 frames before and after where the picture stands still
    /// (uf_torch_worker.py Steadier), which calms the shimmer of DVD noise. Moving areas and cuts are left alone.
    /// </summary>
    public bool Steady { get; set; }
    /// <summary>PyTorch: give the upscaled picture the source's broad colours (uf_torch_worker.py ColourMatcher).</summary>
    public bool MatchColours { get; set; } = true;
    /// <summary>SUPIR only: sampling steps; 0 = its default (50).</summary>
    public int Steps { get; set; }
}

/// <summary>One model of an engine and the scale / denoise combinations it ships files for.</summary>
public sealed class EngineModel
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    /// <summary>Scale -> allowed noise levels (empty array = the engine has no denoise option).</summary>
    public required IReadOnlyDictionary<int, int[]> Options { get; init; }
    public IEnumerable<int> Scales => Options.Keys.OrderBy(k => k);
    public int[] NoiseFor(int scale) => Options.TryGetValue(scale, out var n) ? n : [];
    public override string ToString() => Label;
}

public sealed class EngineInfo
{
    public required EngineKind Kind { get; init; }
    public required string Name { get; init; }
    public required string ToolId { get; init; }
    readonly IReadOnlyList<EngineModel> _models = [];
    /// <summary>Fixed model list of an ncnn engine, or the current Models folder for PyTorch.</summary>
    public IReadOnlyList<EngineModel> Models { get => ModelSource?.Invoke() ?? _models; init => _models = value; }
    public Func<IReadOnlyList<EngineModel>>? ModelSource { get; init; }
    public bool SupportsCpu { get; init; }
    public string Description { get; init; } = "";
    public EngineModel? Model(string id) => Models.FirstOrDefault(m => m.Id == id);
    public bool IsTorch => Kind == EngineKind.PyTorch;
    public bool IsDiffusion => DiffusionCatalog.IsDiffusion(Kind);
    /// <summary>FlashVSR+ is a video model; SUPIR is an image model.</summary>
    public bool VideoOnly { get; init; }
    public bool ImageOnly { get; init; }
    public override string ToString() => Name;
}

public static class EngineCatalog
{
    static readonly int[] W2xNoise = [-1, 0, 1, 2, 3];
    static readonly int[] SrmdNoise = [-1, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10];

    public static IReadOnlyList<EngineInfo> All { get; } =
    [
        new()
        {
            Kind = EngineKind.RealEsrgan, Name = "Real-ESRGAN", ToolId = ToolCatalog.RealEsrgan,
            Description = "General-purpose GAN upscaler. animevideov3 is fast and made for anime video; x4plus suits live action and photos.",
            Models =
            [
                new() { Id = "realesr-animevideov3", Label = "realesr-animevideov3 (anime video)", Options = new Dictionary<int, int[]> { [2] = [], [3] = [], [4] = [] } },
                new() { Id = "realesrgan-x4plus", Label = "realesrgan-x4plus (photo / live action)", Options = new Dictionary<int, int[]> { [4] = [] } },
                new() { Id = "realesrgan-x4plus-anime", Label = "realesrgan-x4plus-anime (anime art)", Options = new Dictionary<int, int[]> { [4] = [] } },
            ],
        },
        new()
        {
            Kind = EngineKind.RealCugan, Name = "Real-CUGAN", ToolId = ToolCatalog.RealCugan, SupportsCpu = true,
            Description = "Anime upscaler from bilibili. 'se' has every denoise level; 'pro' is sharper; 'nose' keeps grain.",
            Models =
            [
                new() { Id = "models-se", Label = "se", Options = new Dictionary<int, int[]> { [2] = [-1, 0, 1, 2, 3], [3] = [-1, 0, 3], [4] = [-1, 0, 3] } },
                new() { Id = "models-pro", Label = "pro", Options = new Dictionary<int, int[]> { [2] = [-1, 0, 3], [3] = [-1, 0, 3] } },
                new() { Id = "models-nose", Label = "nose (no denoise)", Options = new Dictionary<int, int[]> { [2] = [0] } },
            ],
        },
        new()
        {
            // The 2025 macOS builds exit without writing anything when asked for the CPU (-g -1).
            Kind = EngineKind.Waifu2x, Name = "waifu2x", ToolId = ToolCatalog.Waifu2x,
            Description = "Classic CNN upscaler. cunet gives the best quality; upconv_7 is faster. Scales above 2x run several 2x passes.",
            Models =
            [
                new() { Id = "models-cunet", Label = "cunet", Options = new Dictionary<int, int[]> { [1] = [0, 1, 2, 3], [2] = W2xNoise, [4] = W2xNoise, [8] = W2xNoise } },
                new() { Id = "models-upconv_7_anime_style_art_rgb", Label = "upconv_7 anime", Options = new Dictionary<int, int[]> { [2] = W2xNoise, [4] = W2xNoise, [8] = W2xNoise } },
                new() { Id = "models-upconv_7_photo", Label = "upconv_7 photo", Options = new Dictionary<int, int[]> { [2] = W2xNoise, [4] = W2xNoise, [8] = W2xNoise } },
            ],
        },
        new()
        {
            Kind = EngineKind.RealSr, Name = "RealSR", ToolId = ToolCatalog.RealSr, SupportsCpu = true,
            Description = "4x upscaler trained on real camera degradations. DF2K_JPEG also removes JPEG artefacts.",
            Models =
            [
                new() { Id = "models-DF2K_JPEG", Label = "DF2K_JPEG (photos, JPEG artefacts)", Options = new Dictionary<int, int[]> { [4] = [] } },
                new() { Id = "models-DF2K", Label = "DF2K (clean photos)", Options = new Dictionary<int, int[]> { [4] = [] } },
            ],
        },
        new()
        {
            Kind = EngineKind.Srmd, Name = "SRMD", ToolId = ToolCatalog.Srmd,
            Description = "Upscaler with 11 denoise levels for noisy, blurry or old sources.",
            Models =
            [
                new() { Id = "models-srmd", Label = "srmd", Options = new Dictionary<int, int[]>
                    { [2] = SrmdNoise, [3] = SrmdNoise, [4] = SrmdNoise } },
            ],
        },
        new()
        {
            Kind = EngineKind.PyTorch, Name = "PyTorch (spandrel)", ToolId = ToolCatalog.Python, SupportsCpu = true,
            Description = "Runs any OpenModelDB model (ESRGAN, Compact, SPAN, DAT, HAT, SwinIR, OmniSR, PLKSR...) on the GPU (CUDA or Apple MPS). " +
                          "The scale is fixed by the model. Get models in the Models tab.",
            ModelSource = TorchModels,
        },
        new()
        {
            Kind = EngineKind.SeedVR2, Name = "SeedVR2 (diffusion)", ToolId = ToolCatalog.SeedVR2,
            Description = "One-step diffusion restoration from ByteDance: rebuilds fine detail in old or soft video and photos, " +
                          "with frames processed in batches for temporal consistency. Very slow (about 0.1-0.2 fps at 720p-1080p " +
                          "on an M-series GPU; about 0.5-0.7 fps at 1080p on an RTX 5090). The 7B models need 64 GB on a Mac or a 32 GB NVIDIA card. Weights download on first use.",
            ModelSource = () => DiffusionModels(EngineKind.SeedVR2, [2, 3, 4]),
        },
        new()
        {
            Kind = EngineKind.FlashVsr, Name = "FlashVSR+ (diffusion)", ToolId = ToolCatalog.FlashVsr, VideoOnly = true,
            Description = "Streaming diffusion video upscaler, run with PyTorch attention (its sparse-attention kernels are not installed). On a Mac: " +
                          "about 1 fps at 512p output, much slower at 1080p. Videos only. Weights download on first use.",
            ModelSource = () => DiffusionModels(EngineKind.FlashVsr, [2, 3, 4]),
        },
        new()
        {
            Kind = EngineKind.Supir, Name = "SUPIR (diffusion, images)", ToolId = ToolCatalog.Supir, ImageOnly = true,
            Description = "SDXL-based photo restoration: strong on damaged or very low-quality photos; can invent detail. " +
                          "About 1.5 min per image at 50 steps. Images only. Non-commercial licence. Weights (9.6 GB) download on first use.",
            ModelSource = () => DiffusionModels(EngineKind.Supir, [1, 2, 4]),
        },
    ];

    static IReadOnlyList<EngineModel> DiffusionModels(EngineKind kind, int[] scales) =>
        DiffusionCatalog.For(kind, Hardware.SystemHardware.MemoryGB, Hardware.SystemHardware.VramGB).Select(m => new EngineModel
        {
            Id = m.Id,
            Label = m.Label + (DiffusionCatalog.IsDownloaded(m) ? "" : $"  (downloads {DiffusionCatalog.MissingBytes(m) / 1e9:0.0} GB)"),
            Options = scales.ToDictionary(sc => sc, _ => Array.Empty<int>()),
        }).ToList();

    /// <summary>Usable models in the Models folder; the model's own scale is the only option.</summary>
    static IReadOnlyList<EngineModel> TorchModels() =>
        ModelLibrary.List().Where(m => m.Usable).Select(m => new EngineModel
        {
            Id = m.FileName,
            Label = $"{m.DisplayName}  ({m.Info!.Architecture}, {m.Info.Scale}x)",
            Options = new Dictionary<int, int[]> { [m.Info.Scale] = [] },
        }).ToList();

    public static EngineInfo Get(EngineKind kind) => All.First(e => e.Kind == kind);

    /// <summary>The engines this Mac can run: diffusion engines are left out when none of their models fits its memory.</summary>
    public static IReadOnlyList<EngineInfo> Available =>
        All.Where(e => !e.IsDiffusion || DiffusionCatalog.For(e.Kind, Hardware.SystemHardware.MemoryGB, Hardware.SystemHardware.VramGB).Any()).ToList();

    public static string NoiseLabel(EngineKind kind, int noise) => kind switch
    {
        EngineKind.RealCugan => noise switch { -1 => "Conservative", 0 => "No denoise", _ => $"Denoise {noise}x" },
        _ => noise < 0 ? "None" : $"Level {noise}",
    };

    /// <summary>Brings a settings object back to a valid model / scale / noise combination.</summary>
    /// <summary>
    /// For a fixed output size: the smallest scale of the model that reaches <paramref name="needed"/> (so FFmpeg only
    /// shrinks), else its largest. A scale that keeps the chosen denoise level wins; otherwise the level moves to the
    /// nearest one that exists at the chosen scale. PyTorch models have one fixed scale.
    /// </summary>
    public static void PickScale(EngineSettings s, double needed)
    {
        var info = Get(s.Engine);
        if (info.IsTorch || info.Model(s.Model) is not { } model) return;
        var scales = model.Scales.ToList();
        if (scales.Count == 0) return;
        var keepsNoise = scales.Where(sc => model.NoiseFor(sc) is var n && (n.Length == 0 || n.Contains(s.Noise))).ToList();
        int? Reaching(List<int> pool) => pool.Where(sc => sc >= needed - 1e-6).Select(sc => (int?)sc).Min();
        s.Scale = Reaching(keepsNoise) ?? Reaching(scales) ?? scales.Max();
        var noise = model.NoiseFor(s.Scale);
        if (noise.Length > 0 && !noise.Contains(s.Noise)) s.Noise = noise.OrderBy(n => Math.Abs(n - s.Noise)).First();
    }

    public static void Normalize(EngineSettings s)
    {
        var info = Get(s.Engine);
        if (info.IsTorch)
        {
            // The model list can be empty (nothing downloaded yet); the job reports that when it starts.
            var models = info.Models;
            var m = info.Model(s.Model) ?? (ModelLibrary.Find(s.Model) is null ? models.FirstOrDefault() : null);
            if (m is not null) { s.Model = m.Id; s.Scale = m.Scales.First(); }
            s.Noise = -1;
            s.Tta = false;
            if (s.Gpu != "cpu") s.Gpu = "auto";
            return;
        }
        if (info.IsDiffusion)
        {
            if (info.Models.Count == 0)
            {
                // Settings or a queue from a Mac with more memory: no model of this engine fits here.
                s.Engine = EngineKind.RealEsrgan;
                s.Model = "";
                Normalize(s);
                return;
            }
            s.Tta = false;
            s.Gpu = "auto";
        }
        var model = info.Model(s.Model) ?? info.Models[0];
        s.Model = model.Id;
        if (!model.Options.ContainsKey(s.Scale))
            s.Scale = model.Scales.OrderBy(x => Math.Abs(x - s.Scale)).First();
        var noise = model.NoiseFor(s.Scale);
        if (noise.Length == 0) s.Noise = -1;
        else if (!noise.Contains(s.Noise)) s.Noise = noise.Contains(-1) ? -1 : noise[0];
        if (!info.SupportsCpu && s.Gpu == "cpu") s.Gpu = "auto";
    }

    /// <summary>Short tag for output file names, e.g. "realesrgan-x2" or "realcugan-se-x2-n1".</summary>
    public static string Tag(EngineSettings s) => s.Engine switch
    {
        EngineKind.RealEsrgan => $"realesrgan-{(s.Model == "realesr-animevideov3" ? "av3" : s.Model.Replace("realesrgan-", ""))}-x{s.Scale}",
        EngineKind.PyTorch => SafeTag(Path.GetFileNameWithoutExtension(s.Model)) + (s.Steady ? "_steady" : ""),
        EngineKind.RealSr => $"realsr-{s.Model.Replace("models-", "")}-x{s.Scale}",
        EngineKind.Srmd => $"srmd-x{s.Scale}-n{s.Noise}",
        EngineKind.SeedVR2 => $"seedvr2-{s.Model}-x{s.Scale}",
        EngineKind.FlashVsr => $"flashvsr-{s.Model}-x{s.Scale}",
        EngineKind.Supir => $"supir-{s.Model}-x{s.Scale}",
        EngineKind.RealCugan => $"realcugan-{s.Model.Replace("models-", "")}-x{s.Scale}-n{s.Noise}",
        _ => $"waifu2x-{s.Model.Replace("models-", "").Replace("_anime_style_art_rgb", "-anime")}-x{s.Scale}-n{s.Noise}",
    };

    static string SafeTag(string name)
    {
        var t = new string(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-').ToArray()).Trim('-');
        return t.Length == 0 ? "torch" : t.Length > 60 ? t[..60] : t;
    }

    /// <summary>
    /// load:proc:save threads for a folder of frames on the GPU. The ncnn tools' own default (1:2:2) compresses the
    /// output PNGs on two threads, which the GPU waits for with every fast model: animevideov3 2x on DVD video ran at
    /// 27 fps instead of 85 on an RTX 5090. The other half of the CPU is left to the decoder and the encoder.
    /// </summary>
    public static string FolderThreads(int cpus) => $"1:2:{Math.Clamp(cpus / 2, 2, 12)}";

    /// <summary>
    /// Command line for one engine run. <paramref name="input"/> and <paramref name="output"/> are either two files
    /// or two folders (every image in the input folder is processed; output names keep the input stem).
    /// </summary>
    public static ProcessSpec BuildCommand(EngineSettings s, string input, string output, string format)
    {
        var info = Get(s.Engine);
        if (info.IsDiffusion) return DiffusionCommand(s, input, output);
        var exe = ToolManager.Require(info.ToolId);
        var dir = Path.GetDirectoryName(exe)!;
        var args = new List<string> { "-i", input, "-o", output, "-s", s.Scale.ToString(), "-f", format };
        switch (s.Engine)
        {
            case EngineKind.RealEsrgan:
                args.AddRange(["-m", Path.Combine(dir, "models"), "-n", s.Model]);
                break;
            case EngineKind.RealSr:
                args.AddRange(["-m", Path.Combine(dir, s.Model)]);
                break;
            case EngineKind.RealCugan:
            case EngineKind.Waifu2x:
            case EngineKind.Srmd:
                args.AddRange(["-m", Path.Combine(dir, s.Model), "-n", s.Noise.ToString()]);
                break;
        }
        if (s.TileSize > 0) args.AddRange(["-t", s.TileSize.ToString()]);
        if (s.Tta) args.Add("-x");
        if (s.Gpu == "cpu" && info.SupportsCpu) args.AddRange(["-g", "-1"]);
        else if (int.TryParse(s.Gpu, out var g)) args.AddRange(["-g", g.ToString()]);
        if (!string.IsNullOrWhiteSpace(s.Threads)) args.AddRange(["-j", s.Threads.Trim()]);
        else if (s.Gpu != "cpu" && Directory.Exists(input)) args.AddRange(["-j", FolderThreads(Environment.ProcessorCount)]);
        return new ProcessSpec { FileName = exe, Args = args, WorkingDirectory = dir };
    }

    /// <summary>
    /// The diffusion worker in the private Python. A folder input is one video chunk: the SeedVR2 batch size follows
    /// from the frame size and the Mac's memory.
    /// </summary>
    static ProcessSpec DiffusionCommand(EngineSettings s, string input, string output)
    {
        var python = ToolManager.Require(ToolCatalog.Python);
        var marker = ToolManager.Require(DiffusionCatalog.ToolOf(s.Engine));
        var code = Path.GetDirectoryName(marker)!;
        if (s.Engine == EngineKind.FlashVsr) code = Path.GetDirectoryName(code)!; // run_stream.py sits in inference/
        int mem = Hardware.SystemHardware.MemoryGB;
        int batch = 1;
        if (Directory.Exists(input) && s.Engine == EngineKind.SeedVR2)
        {
            var first = Directory.EnumerateFiles(input, "*.png").Order(StringComparer.Ordinal).FirstOrDefault();
            if (first is not null && Media.PngWriter.ReadSize(first) is { } size)
                batch = DiffusionCatalog.SeedVr2Batch(mem, s.Model, size.Width * s.Scale, size.Height * s.Scale);
        }
        var script = PythonInstaller.WorkerScript("uf_diffusion_worker.py");
        return new ProcessSpec
        {
            FileName = python,
            Args =
            [
                script, "--engine", DiffusionCatalog.WorkerName(s.Engine), "--code", code,
                "--weights", DiffusionCatalog.WeightsFolder(s.Engine), "--model", s.Model, "--scale", s.Scale.ToString(),
                "--input", input, "--output", output, "--batch", batch.ToString(),
                "--tile", (s.TileSize > 0 ? s.TileSize : DiffusionCatalog.VaeTile(mem)).ToString(),
                "--steps", (s.Steps > 0 ? s.Steps : 50).ToString(),
            ],
            WorkingDirectory = Path.GetDirectoryName(script),
            Environment = PythonInstaller.Environment(),
        };
    }

    /// <summary>The model file the engine will load, so a missing model is reported before a long job starts.</summary>
    public static string? MissingModelFile(EngineSettings s)
    {
        if (DiffusionCatalog.IsDiffusion(s.Engine)) return null; // weights are downloaded when the job starts
        if (s.Engine == EngineKind.PyTorch)
            return File.Exists(ModelLibrary.PathOf(s.Model)) ? null : ModelLibrary.PathOf(s.Model);
        var exe = ToolManager.PathOf(Get(s.Engine).ToolId);
        if (exe is null) return null;
        var dir = Path.GetDirectoryName(exe)!;
        string file = s.Engine switch
        {
            EngineKind.RealEsrgan => Path.Combine(dir, "models",
                s.Model == "realesr-animevideov3" ? $"{s.Model}-x{s.Scale}.param" : $"{s.Model}.param"),
            EngineKind.RealSr => Path.Combine(dir, s.Model, $"x{s.Scale}.param"),
            EngineKind.Srmd => Path.Combine(dir, s.Model, s.Noise < 0 ? $"srmdnf_x{s.Scale}.param" : $"srmd_x{s.Scale}.param"),
            EngineKind.RealCugan => Path.Combine(dir, s.Model, s.Noise switch
            {
                -1 => $"up{s.Scale}x-conservative.param",
                0 => $"up{s.Scale}x-no-denoise.param",
                _ => $"up{s.Scale}x-denoise{s.Noise}x.param",
            }),
            _ => Path.Combine(dir, s.Model, s.Scale == 1 ? $"noise{s.Noise}_model.param"
                : s.Noise < 0 ? "scale2.0x_model.param" : $"noise{s.Noise}_scale2.0x_model.param"),
        };
        return File.Exists(file) ? null : file;
    }
}
