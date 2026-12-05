using System.Security.Cryptography;
using UpscaleForge.Core.Hardware;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.Core.Engines;

/// <summary>One file a diffusion model needs, from a Hugging Face repository at a fixed revision.</summary>
public sealed record DiffusionFile(string Repo, string Revision, string RemotePath, string LocalPath, long Size, string Sha256 = "")
{
    public string Url => $"https://huggingface.co/{Repo}/resolve/{Revision}/{RemotePath}";
}

/// <summary>A model variant of SeedVR2, FlashVSR+ or SUPIR: its weight files and how much memory it needs.</summary>
public sealed class DiffusionModel
{
    public required EngineKind Engine { get; init; }
    public required string Id { get; init; }
    public required string Label { get; init; }
    /// <summary>Hidden on Macs with less unified memory than this.</summary>
    public int MinMemoryGB { get; init; } = 32;
    /// <summary>NVIDIA (CUDA): also offered on cards with at least this much VRAM, whatever the budget says (0 = budget only).
    /// Set from measurements, where the VRAM / 0.7 budget is too cautious.</summary>
    public int MinVramGB { get; init; }
    public required IReadOnlyList<DiffusionFile> Files { get; init; }
    public long DownloadSize => Files.Sum(f => f.Size);
}

/// <summary>
/// The diffusion upscalers (step 4). Code and Python packages come from the Tools tab; the weights (several GB each)
/// are downloaded from Hugging Face the first time a model is used, checked against their SHA-256 and kept in
/// Models/Diffusion/&lt;engine&gt;.
/// </summary>
public static class DiffusionCatalog
{
    const string SeedRepo = "numz/SeedVR2_comfyUI", SeedRev = "09ced71023636e9bc8cdf9cdecfb2625d1e691e8";
    const string FlashRepo = "ruchangyao/FlashVSR_plus", FlashRev = "46b79520946ac67dec94d1566490690953c7debc";
    const string SupirRepo = "Kijai/SUPIR_pruned", SupirRev = "eaabd8ecd86906f97626a39f3b9fe882d52d697d";
    const string SdxlRepo = "stabilityai/stable-diffusion-xl-base-1.0", SdxlRev = "462165984030d82259a11f4367a4eed129e94a7b";
    const string ClipRepo = "openai/clip-vit-large-patch14", ClipRev = "32bd64288804d66eefd0ccbe215aa642df71cc41";

    static DiffusionFile Seed(string name, long size, string sha) => new(SeedRepo, SeedRev, name, name, size, sha);
    static DiffusionFile Flash(string path, long size, string sha) => new(FlashRepo, FlashRev, path, path, size, sha);
    static readonly DiffusionFile SeedVae = Seed("ema_vae_fp16.safetensors", 501324814, "20678548f420d98d26f11442d3528f8b8c94e57ee046ef93dbb7633da8612ca1");
    static readonly DiffusionFile FlashDecoder = Flash("TCDecoder.ckpt", 189018333, "e224bdcf2f52745cbf4d393ff5374c2ba09e90285d5d19062d2bf63b915b6161");

    /// <summary>SDXL base (UNet, VAE and both CLIP text encoders) plus the CLIP-L tokenizer and config.</summary>
    static readonly DiffusionFile[] SupirBase =
    [
        new(SdxlRepo, SdxlRev, "sd_xl_base_1.0_0.9vae.safetensors", "sd_xl_base_1.0_0.9vae.safetensors", 6938078334,
            "e6bb9ea85bbf7bf6478a7c6d18b71246f22e95d41bcdd80ed40aa212c33cfeff"),
        .. new (string Name, long Size)[]
        {
            ("config.json", 4519), ("merges.txt", 524619), ("special_tokens_map.json", 389), ("tokenizer.json", 2224003),
            ("tokenizer_config.json", 905), ("vocab.json", 961143),
        }.Select(f => new DiffusionFile(ClipRepo, ClipRev, f.Name, "clip-vit-large-patch14/" + f.Name, f.Size)),
    ];

    public static IReadOnlyList<DiffusionModel> All { get; } =
    [
        new()
        {
            Engine = EngineKind.SeedVR2, Id = "3b", Label = "SeedVR2 3B (fp16)", MinMemoryGB = 24,
            Files = [Seed("seedvr2_ema_3b_fp16.safetensors", 6783018808, "2fd0e03a3dad24e07086750360727ca437de4ecd456f769856e960ae93e2b304"), SeedVae],
        },
        new()
        {
            Engine = EngineKind.SeedVR2, Id = "7b", Label = "SeedVR2 7B (fp16)", MinMemoryGB = 64, MinVramGB = 32,
            Files = [Seed("seedvr2_ema_7b_fp16.safetensors", 16479334424, "7b8241aa957606ab6cfb66edabc96d43234f9819c5392b44d2492d9f0b0bbe4a"), SeedVae],
        },
        new()
        {
            Engine = EngineKind.SeedVR2, Id = "7b-sharp", Label = "SeedVR2 7B sharp (fp16)", MinMemoryGB = 64, MinVramGB = 32,
            Files = [Seed("seedvr2_ema_7b_sharp_fp16.safetensors", 16479334424, "20a93e01ff24beaeebc5de4e4e5be924359606c356c9c51509fba245bd2d77dd"), SeedVae],
        },
        new()
        {
            Engine = EngineKind.FlashVsr, Id = "turbo", Label = "FlashVSR+ Turbo", MinMemoryGB = 24,
            Files =
            [
                Flash("turbo/dit.safetensors", 5676070392, "7862b92178176fa3aebc34c6c071daca6b56ab1dddb8e7ff9a01c47f5226ec8b"),
                Flash("turbo/lq_proj_in.safetensors", 1151384272, "e77b378ae12342eefbb58f924256f362a151b93ce73dd32808fcdaca9c051496"),
                FlashDecoder,
            ],
        },
        new()
        {
            Engine = EngineKind.FlashVsr, Id = "base", Label = "FlashVSR+ Base", MinMemoryGB = 24,
            Files =
            [
                Flash("base/dit.safetensors", 5676070392, "58d64c1f1b3a559bafb69bb014f3ab2745e800c89435afdc154966eb96bc7459"),
                Flash("base/lq_proj_in.safetensors", 1151384272, "a1fe997f19060171db8dd4d58c30debc78ddfcc357b63481798792a38a356d8d"),
                FlashDecoder,
            ],
        },
        new()
        {
            Engine = EngineKind.Supir, Id = "v0Q", Label = "SUPIR v0Q (quality)", MinMemoryGB = 24,
            Files = [new(SupirRepo, SupirRev, "SUPIR-v0Q_fp16.safetensors", "SUPIR-v0Q_fp16.safetensors", 2664858464,
                "3eef33ec7633122ca23b1e5ef167faa048b5a0845768694d5e8070138ac013ce"), .. SupirBase],
        },
        new()
        {
            Engine = EngineKind.Supir, Id = "v0F", Label = "SUPIR v0F (fidelity)", MinMemoryGB = 24,
            Files = [new(SupirRepo, SupirRev, "SUPIR-v0F_fp16.safetensors", "SUPIR-v0F_fp16.safetensors", 2664825592,
                "a8f1846de1985cf0473fac6d8c0ef17c9498a90d1c19906e944134c5572275d0"), .. SupirBase],
        },
    ];

    /// <summary>The models offered with this memory budget (and, on NVIDIA, this much VRAM).</summary>
    public static IEnumerable<DiffusionModel> For(EngineKind engine, int memoryGB, int vramGB = 0) =>
        All.Where(m => m.Engine == engine && (m.MinMemoryGB <= Math.Max(memoryGB, 1) || (m.MinVramGB > 0 && vramGB >= m.MinVramGB)));

    public static DiffusionModel? Get(EngineKind engine, string id) => All.FirstOrDefault(m => m.Engine == engine && m.Id == id);

    public static bool IsDiffusion(EngineKind k) => k is EngineKind.SeedVR2 or EngineKind.FlashVsr or EngineKind.Supir;

    public static string ToolOf(EngineKind k) => k switch
    {
        EngineKind.SeedVR2 => ToolCatalog.SeedVR2,
        EngineKind.FlashVsr => ToolCatalog.FlashVsr,
        _ => ToolCatalog.Supir,
    };

    public static string WorkerName(EngineKind k) => k switch
    {
        EngineKind.SeedVR2 => "seedvr2",
        EngineKind.FlashVsr => "flashvsr",
        _ => "supir",
    };

    public static string WeightsFolder(EngineKind k) => Path.Combine(AppPaths.Models, "Diffusion", WorkerName(k));

    public static bool IsDownloaded(DiffusionModel m) =>
        m.Files.All(f => new FileInfo(Path.Combine(WeightsFolder(m.Engine), f.LocalPath)) is { Exists: true } fi && fi.Length == f.Size);

    public static long MissingBytes(DiffusionModel m) =>
        m.Files.Where(f => !(new FileInfo(Path.Combine(WeightsFolder(m.Engine), f.LocalPath)) is { Exists: true } fi && fi.Length == f.Size))
            .DistinctBy(f => f.LocalPath).Sum(f => f.Size);

    /// <summary>Downloads whatever the model still needs, checking each large file's SHA-256 before it is kept.</summary>
    public static async Task EnsureAsync(DiffusionModel m, Action<string, double>? progress, CancellationToken ct)
    {
        var dir = AppPaths.Ensure(WeightsFolder(m.Engine));
        var todo = m.Files.Where(f => !(new FileInfo(Path.Combine(dir, f.LocalPath)) is { Exists: true } fi && fi.Length == f.Size))
            .DistinctBy(f => f.LocalPath).ToList();
        long total = Math.Max(1, todo.Sum(f => f.Size)), before = 0;
        foreach (var f in todo)
        {
            var target = Path.Combine(dir, f.LocalPath);
            AppPaths.Ensure(Path.GetDirectoryName(target)!);
            var tmp = target + ".part";
            string what = $"Downloading {m.Label}: {Path.GetFileName(f.LocalPath)} ({f.Size / 1e9:0.0} GB)";
            await ToolManager.DownloadAsync(f.Url, tmp, f.Size, frac => progress?.Invoke(what, (before + frac * f.Size) / total), ct);
            if (new FileInfo(tmp).Length != f.Size)
                throw new InvalidOperationException($"{f.RemotePath}: got {new FileInfo(tmp).Length} bytes, expected {f.Size}.");
            if (f.Sha256.Length > 0)
            {
                progress?.Invoke($"Checking {Path.GetFileName(f.LocalPath)}", (before + f.Size) / (double)total);
                string hash;
                await using (var fs = File.OpenRead(tmp)) hash = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
                if (hash != f.Sha256)
                {
                    File.Delete(tmp);
                    throw new InvalidOperationException($"Checksum mismatch for {f.RemotePath} (expected {f.Sha256[..12]}..., got {hash[..12]}...).");
                }
            }
            File.Move(tmp, target, true);
            before += f.Size;
        }
    }

    // ------------------------------------------------------------------ memory-based settings

    /// <summary>
    /// SeedVR2 frames per batch (4n+1). Measured on an M-series Mac with 512 px VAE tiles: about 6.5 GB plus 0.9 GB per
    /// output megapixel-frame for the 3B model (the 7B weights add 10 GB). Uses up to 70% of the unified memory.
    /// </summary>
    public static int SeedVr2Batch(int memoryGB, string model, int outW, int outH)
    {
        double fixedGB = model.StartsWith("7b") ? 16.5 : 6.5;
        double budget = (memoryGB * 0.7 - fixedGB) / 0.9;
        double mp = Math.Max(0.05, outW * (double)outH / 1e6);
        int frames = (int)Math.Floor(budget / mp);
        int n = Math.Max(0, (frames - 1) / 4);
        return Math.Min(4 * n + 1, 61);
    }

    /// <summary>VAE tile size: 512 px keeps a 32 GB Mac well clear of swapping; bigger Macs use 1024.</summary>
    public static int VaeTile(int memoryGB) => memoryGB >= 64 ? 1024 : 512;

    /// <summary>Video chunk length: SeedVR2 a few batches, FlashVSR+ a few dozen frames (kept short because every
    /// chunk is held in memory at the output size).</summary>
    public static int ChunkFrames(EngineKind k, int batch) => k == EngineKind.SeedVR2 ? Math.Clamp(batch * 4, 20, 120) : 48;

    public static int Memory => SystemHardware.MemoryGB;
}
