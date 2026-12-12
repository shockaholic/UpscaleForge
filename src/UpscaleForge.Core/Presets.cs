using UpscaleForge.Core.Engines;
using UpscaleForge.Core.Hardware;
using UpscaleForge.Core.Pipeline;

namespace UpscaleForge.Core;

/// <summary>A named set of engine, interpolation and codec settings, shown on the Upscale tab.</summary>
public sealed class Preset
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>Hidden on Macs with less unified memory than this.</summary>
    public int MinMemoryGB { get; set; }
    /// <summary>NVIDIA: also offered from this much VRAM (see DiffusionModel.MinVramGB). 0 = budget only.</summary>
    public int MinVramGB { get; set; }
    public EngineSettings Engine { get; set; } = new();
    public InterpolationSettings Interpolation { get; set; } = new();
    public VideoCodec? Codec { get; set; }
    /// <summary>Output size (<see cref="OutputSettings.Resolution"/>); null = leave the current one.</summary>
    public string? Resolution { get; set; }
    public int CustomWidth { get; set; }
    public int CustomHeight { get; set; }
    public ResizeFit Fit { get; set; }
    /// <summary>Film grain; null = leave the current one.</summary>
    public GrainSettings? Grain { get; set; }
    /// <summary>OpenModelDB model the PyTorch engine needs; downloaded the first time the preset is applied.</summary>
    public string OmdbModelId { get; set; } = "";
    public bool BuiltIn { get; set; }
    public override string ToString() => Name;
}

/// <summary>
/// Built-in presets, tuned to the Mac's unified memory (tile sizes for the transformer models, which presets are
/// offered at all), plus the user's own presets in Settings/presets.json.
/// </summary>
public static class Presets
{
    static string UserFile => Path.Combine(AppPaths.Settings, "presets.json");

    /// <summary>PyTorch tile size: whole frames when there is room, smaller tiles for transformers on smaller Macs.</summary>
    public static int TorchTile(int memoryGB, bool transformer) =>
        !transformer || memoryGB >= 96 ? 0 : memoryGB >= 48 ? 768 : 512;

    public static IReadOnlyList<Preset> BuiltIn(int memoryGB, int vramGB = 0)
    {
        Preset P(string name, string desc, EngineSettings e, InterpolationSettings? i = null, VideoCodec? codec = null,
            string omdb = "", int minMem = 0, int minVram = 0) => new()
        {
            Name = name, Description = desc, Engine = e, Interpolation = i ?? new(), Codec = codec,
            OmdbModelId = omdb, MinMemoryGB = minMem, MinVramGB = minVram, BuiltIn = true,
        };
        static InterpolationSettings Rife(int mult = 2, bool only = false) => new()
            { Enabled = true, Engine = InterpolatorKind.Rife, Model = "rife-v4.6", Multiplier = mult, SkipUpscale = only };

        var all = new List<Preset>
        {
            P("Anime video · fast", "Real-ESRGAN animevideov3 2x. Quick, clean lines; good for 480p/720p anime.",
                new() { Engine = EngineKind.RealEsrgan, Model = "realesr-animevideov3", Scale = 2 }, codec: VideoCodec.ProRes422HQ),
            P("Anime video · quality", "Real-CUGAN se 2x, conservative denoise. Sharper than Real-ESRGAN, slower.",
                new() { Engine = EngineKind.RealCugan, Model = "models-se", Scale = 2, Noise = -1 }, codec: VideoCodec.ProRes422HQ),
            P("Anime video · 2x + 60 fps", "Real-CUGAN se 2x, then RIFE v4.6 doubles the frame rate (24 -> 48 / 30 -> 60 fps).",
                new() { Engine = EngineKind.RealCugan, Model = "models-se", Scale = 2, Noise = -1 }, Rife(), VideoCodec.ProRes422HQ),
            P("Anime video · AnimeJaNai (PyTorch)", "2x AnimeJaNai HD V3 Compact from OpenModelDB: made for 1080p anime to 4K, fast on the GPU.",
                new() { Engine = EngineKind.PyTorch, Model = "2x-AnimeJaNai-HD-V3-Compact.pth", TileSize = 0 },
                codec: VideoCodec.ProRes422HQ, omdb: "2x-AnimeJaNai-HD-V3-Compact"),
            P("Live action video · 2x (PyTorch)", "2x StarSample V2 Lite (SPAN) from OpenModelDB: general footage, removes compression.",
                new() { Engine = EngineKind.PyTorch, Model = "2x-StarSample-V2-Lite.safetensors", TileSize = 0 },
                codec: VideoCodec.ProRes422HQ, omdb: "2x-StarSample-V2-Lite"),
            P("Old or noisy video", "SRMD 2x with denoise level 3, for VHS, DVD and other soft or grainy sources.",
                new() { Engine = EngineKind.Srmd, Model = "models-srmd", Scale = 2, Noise = 3 }, codec: VideoCodec.ProRes422HQ),
            P("Frame rate x2 only", "No upscaling: RIFE v4.6 doubles the frame rate.",
                new() { Engine = EngineKind.RealEsrgan }, Rife(2, only: true), VideoCodec.ProRes422HQ),
            P("Anime art / images", "Real-ESRGAN x4plus-anime 4x for illustrations and screenshots.",
                new() { Engine = EngineKind.RealEsrgan, Model = "realesrgan-x4plus-anime", Scale = 4 }),
            P("Photos · fast", "RealSR DF2K_JPEG 4x: real camera photos, also removes JPEG artefacts.",
                new() { Engine = EngineKind.RealSr, Model = "models-DF2K_JPEG", Scale = 4 }),
            P("Photos · Nomos2 DAT2 (PyTorch)", "4x Nomos2 hq DAT2 from OpenModelDB: detailed general-purpose photo upscaler (140 MB model).",
                new() { Engine = EngineKind.PyTorch, Model = "4x-Nomos2-hq-dat2.pth", TileSize = TorchTile(memoryGB, true) },
                omdb: "4x-Nomos2-hq-dat2", minMem: 16),
            P("Photos · DRCT-L max quality (PyTorch)", "4x Nomos2 hq DRCT-L from OpenModelDB: the heaviest photo model here (242 MB); slow, needs lots of memory.",
                new() { Engine = EngineKind.PyTorch, Model = "4x-Nomos2-hq-drct-l.pth", TileSize = TorchTile(memoryGB, true) },
                omdb: "4x-Nomos2-hq-drct-l", minMem: 64, minVram: 24),
            P("Restore old video · SeedVR2 3B (diffusion)", "SeedVR2 3B 2x: rebuilds detail in soft, old or compressed footage. " +
                "Very slow (about 0.1-0.2 fps); best for short clips. Weights: 7.3 GB on first use.",
                new() { Engine = EngineKind.SeedVR2, Model = "3b", Scale = 2 }, codec: VideoCodec.ProRes422HQ, minMem: 24),
            P("Restore old video · SeedVR2 7B max quality (diffusion)", "SeedVR2 7B 2x, the largest restoration model. " +
                "Extremely slow; needs 64 GB on a Mac or an NVIDIA card with 32 GB. Weights: 17 GB on first use.",
                new() { Engine = EngineKind.SeedVR2, Model = "7b", Scale = 2, TileSize = 1024 }, codec: VideoCodec.ProRes422HQ, minMem: 64, minVram: 32),
            P("Low-res video 4x · FlashVSR+ Turbo (diffusion)", "FlashVSR+ Turbo 4x for small sources (up to about 180p-360p in, 720p-1440p out). " +
                "Weights: 7 GB on first use.",
                new() { Engine = EngineKind.FlashVsr, Model = "turbo", Scale = 4 }, codec: VideoCodec.ProRes422HQ, minMem: 24),
            P("Restore photos · SUPIR (diffusion)", "SUPIR v0Q 2x, 50 steps: restores damaged or very low-quality photos. About 1.5 min per image. " +
                "Non-commercial licence. Weights: 9.6 GB on first use.",
                new() { Engine = EngineKind.Supir, Model = "v0Q", Scale = 2 }, minMem: 24),
        };
        return all.Where(p => p.MinMemoryGB <= Math.Max(memoryGB, 1) || (p.MinVramGB > 0 && vramGB >= p.MinVramGB)).ToList();
    }

    public static List<Preset> LoadUser() => Json.Load<List<Preset>>(UserFile) ?? [];

    public static void SaveUser(List<Preset> presets) => Json.Save(UserFile, presets.Where(p => !p.BuiltIn).ToList());

    public static IReadOnlyList<Preset> All() => [.. BuiltIn(SystemHardware.MemoryGB, SystemHardware.VramGB), .. LoadUser()];

    /// <summary>A preset from the current settings (user presets keep everything except the output folder).</summary>
    public static Preset FromCurrent(string name, AppSettings s) => new()
    {
        Name = name,
        Description = "Saved " + DateTime.Now.ToString("g"),
        Engine = Json.Clone(s.Engine),
        Interpolation = Json.Clone(s.Interpolation),
        Codec = s.Output.VideoCodec,
        Resolution = s.Output.Resolution,
        CustomWidth = s.Output.CustomWidth,
        CustomHeight = s.Output.CustomHeight,
        Fit = s.Output.Fit,
        Grain = Json.Clone(s.Output.Grain),
    };

    /// <summary>Copies a preset into the settings. A PyTorch preset's model may still need downloading (see OmdbModelId).</summary>
    public static void Apply(Preset p, AppSettings s)
    {
        Json.CopyInto(p.Engine, s.Engine);
        Json.CopyInto(p.Interpolation, s.Interpolation);
        if (p.Codec is { } c) s.Output.VideoCodec = c;
        if (p.Resolution is { } r)
        {
            s.Output.Resolution = r;
            if (p.CustomWidth > 0 || p.CustomHeight > 0) { s.Output.CustomWidth = p.CustomWidth; s.Output.CustomHeight = p.CustomHeight; }
            s.Output.Fit = p.Fit;
        }
        if (p.Grain is { } g) s.Output.Grain = Json.Clone(g);
        else s.Output.Grain.Only = false;   // the preset picks an engine, so it has to run
        s.Output.CleanupOnly = false;
        s.Preset = p.Name;
    }

    /// <summary>
    /// The installed file of a preset's OpenModelDB model (matched by catalog id or file name), downloading it first if
    /// needed. Returns the file name for EngineSettings.Model.
    /// </summary>
    public static async Task<string> EnsureModelAsync(Preset p, IProgress<(long Done, long Total)>? progress, CancellationToken ct)
    {
        var installed = ModelLibrary.List().FirstOrDefault(m =>
            string.Equals(m.Source?.Id, p.OmdbModelId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFileNameWithoutExtension(m.FileName), p.OmdbModelId, StringComparison.OrdinalIgnoreCase));
        if (installed is not null) return installed.FileName;
        var catalog = await OpenModelDb.LoadAsync(false, ct);
        var model = catalog.Models.FirstOrDefault(m => m.Id == p.OmdbModelId)
                    ?? throw new InvalidOperationException($"{p.OmdbModelId} is no longer on OpenModelDB.");
        return await OpenModelDb.DownloadAsync(model, progress, ct);
    }
}
