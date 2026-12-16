using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using UpscaleForge.Core.Hardware;
using UpscaleForge.Core.Processes;

namespace UpscaleForge.Core.Tools;

/// <summary>
/// The app's own Python: a relocatable CPython from python-build-standalone in Tools/Python, with PyTorch, torchvision
/// and spandrel installed into it. Nothing touches the system or Homebrew Python.
/// <list type="bullet">
/// <item>macOS: PyTorch from PyPI, which runs on the Apple GPU (MPS).</item>
/// <item>Windows with an NVIDIA GPU: the CUDA build from download.pytorch.org, for the newest CUDA version the installed
/// driver supports. Without an NVIDIA GPU: the CPU build from PyPI.</item>
/// <item>Windows on Arm with an NVIDIA GPU (RTX Spark): NVIDIA's own win_arm64 CUDA build (pypi.nvidia.com), which
/// bundles the CUDA runtime and cuDNN for the GB10 (sm_121). download.pytorch.org has no CUDA build for ARM64.</item>
/// </list>
/// </summary>
public static class PythonInstaller
{
    const string PbsRepo = "astral-sh/python-build-standalone";
    const string TorchIndex = "https://download.pytorch.org/whl";
    const string NvidiaArmIndex = "https://pypi.nvidia.com/nvtorch_oot";

    static bool WinArm => OperatingSystem.IsWindows() && SystemHardware.IsArm64;
    public const int PythonMinor = 13;

    /// <summary>Packages installed into the private Python. spandrel pulls in torch, torchvision, safetensors, numpy, einops.</summary>
    public static readonly string[] Packages = ["torch", "torchvision", "spandrel"];

    /// <summary>Full path of the private Python, or null when it is not installed.</summary>
    public static string? PythonPath() => ToolManager.PathOf(ToolCatalog.Python);

    /// <summary>Environment for every run of the private Python.</summary>
    public static Dictionary<string, string> Environment() => new()
    {
        ["PYTHONNOUSERSITE"] = "1",
        ["PYTHONUNBUFFERED"] = "1",
        ["PYTHONIOENCODING"] = "utf-8",
        ["PYTORCH_ENABLE_MPS_FALLBACK"] = "1",
        ["PIP_DISABLE_PIP_VERSION_CHECK"] = "1",
        ["PIP_CACHE_DIR"] = Path.Combine(AppPaths.DefaultTemp, "pip-cache"),
    };

    /// <summary>Path of the interpreter inside an extracted python-build-standalone folder.</summary>
    static string RelativeExe => OperatingSystem.IsWindows() ? "python.exe" : Path.Combine("bin", "python3");

    static string PbsAssetPattern => OperatingSystem.IsWindows()
        ? $@"^cpython-3\.{PythonMinor}\.\d+\+\d+-{(WinArm ? "aarch64" : "x86_64")}-pc-windows-msvc-install_only_stripped\.tar\.gz$"
        : $@"^cpython-3\.{PythonMinor}\.\d+\+\d+-aarch64-apple-darwin-install_only_stripped\.tar\.gz$";

    /// <summary>"3.13.9 · torch 2.15.0 · spandrel 0.4.2": changes whenever any of the three has a new release.</summary>
    public static async Task<AvailableRelease?> FindLatestAsync(AppSettings settings, CancellationToken ct)
    {
        var (asset, _) = await FindPythonAssetAsync(settings, ct);
        if (asset is null) return null;
        var py = Regex.Match(asset.Name, @"cpython-(?<v>3\.\d+\.\d+)").Groups["v"].Value;
        var torch = await FindCudaTorchAsync(ct) is { } cuda ? $"{cuda.Version}+{cuda.Tag}" : await PyPiVersionAsync("torch", ct);
        var spandrel = await PyPiVersionAsync("spandrel", ct);
        return new AvailableRelease
        {
            Version = VersionString(py, torch, spandrel),
            AssetName = asset.Name,
            Url = asset.Url,
            Size = asset.Size,
            PageUrl = "https://github.com/chaiNNer-org/spandrel",
        };
    }

    static string VersionString(string py, string torch, string spandrel) => $"{py} · torch {torch} · spandrel {spandrel}";

    static async Task<(GitHubAsset? asset, string tag)> FindPythonAssetAsync(AppSettings settings, CancellationToken ct)
    {
        var latest = await GitHubClient.Http.GetStringAsync($"https://raw.githubusercontent.com/{PbsRepo}/latest-release/latest-release.json", ct);
        var tag = JsonDocument.Parse(latest).RootElement.GetProperty("tag").GetString()
            ?? throw new InvalidOperationException("python-build-standalone: no latest release tag.");
        var rel = await new GitHubClient(GitHubClient.TokenFrom(settings)).GetReleaseByTagAsync(PbsRepo, tag, ct);
        var rx = new Regex(PbsAssetPattern);
        return (rel.Assets.FirstOrDefault(a => rx.IsMatch(a.Name)), tag);
    }

    static async Task<string> PyPiVersionAsync(string package, CancellationToken ct)
    {
        var json = await GitHubClient.Http.GetStringAsync($"https://pypi.org/pypi/{package}/json", ct);
        return JsonDocument.Parse(json).RootElement.GetProperty("info").GetProperty("version").GetString() ?? "?";
    }

    // ------------------------------------------------------------------ CUDA builds (Windows)

    /// <summary>Highest CUDA version the NVIDIA driver supports, as 124 / 128 / 134 (from nvidia-smi's header).</summary>
    public static int? DriverCudaVersion()
    {
        if (!SystemHardware.HasCuda) return null;
        try
        {
            var psi = new ProcessStartInfo("nvidia-smi")
                { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi);
            if (p is null) return null;
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(10_000);
            var m = Regex.Match(text, @"CUDA (?:UMD )?Version:\s*(?<maj>\d+)\.(?<min>\d)");
            return m.Success ? int.Parse(m.Groups["maj"].Value) * 10 + int.Parse(m.Groups["min"].Value) : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// The newest torch with a CUDA wheel for this Python on this platform, built for a CUDA version the driver
    /// supports (cu128 or newer, which every RTX 50-series card and the GB10 need). Null without an NVIDIA GPU (and on
    /// macOS). On Windows on Arm it also returns the matching torchvision, both from NVIDIA's index.
    /// </summary>
    public static async Task<CudaTorch?> FindCudaTorchAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) return null;
        if (DriverCudaVersion() is not { } driver) return null;
        var index = WinArm ? NvidiaArmIndex : TorchIndex;
        string platform = WinArm ? "win_arm64" : OperatingSystem.IsWindows() ? "win_amd64" : "manylinux_2_28_x86_64";
        // New torch builds appear here days before their release, and before torchvision has a build for the same CUDA
        // version. pip then takes torchvision 0.2.0 from 2017, the only one without a CUDA tag, and nothing loads. So:
        // only CUDA versions that have a torchvision, and nothing newer than the release on PyPI.
        var visionPage = await GitHubClient.Http.GetStringAsync($"{index}/torchvision/", ct);
        var tags = CudaTags(visionPage, platform);
        var released = WinArm ? null : Version.TryParse(await PyPiVersionAsync("torch", ct), out var rv) ? rv : null;
        var torch = PickCudaWheel(await GitHubClient.Http.GetStringAsync($"{index}/torch/", ct),
            $@"torch-(?<v>\d+\.\d+\.\d+)(\+|%2B)cu(?<cu>\d+)-cp3{PythonMinor}-cp3{PythonMinor}-{platform}\.whl", driver, tags, released);
        if (torch is null) return null;
        if (!WinArm) return new CudaTorch(torch.Value.Version, "cu" + torch.Value.Cu, null, $"{TorchIndex}/cu{torch.Value.Cu}");
        // NVIDIA's index is an extra index next to PyPI (which has CPU-only ARM64 builds), so both are pinned to +cuNNN.
        var vision = PickCudaWheel(visionPage,
            $@"torchvision-(?<v>\d+\.\d+\.\d+)(\+|%2B)cu(?<cu>{torch.Value.Cu})-py3-none-{platform}\.whl", driver);
        return vision is null ? null : new CudaTorch(torch.Value.Version, "cu" + torch.Value.Cu, vision.Value.Version, index + "/");
    }

    /// <summary>A CUDA torch build: version, "cu134", the pinned torchvision (ARM64) and the index it comes from.</summary>
    public sealed record CudaTorch(string Version, string Tag, string? VisionVersion, string Index);

    /// <summary>The CUDA versions (134, 135 ...) that a torchvision page has a build for on this Python and platform.</summary>
    public static HashSet<int> CudaTags(string visionHtml, string platform) =>
        [.. Regex.Matches(visionHtml, $@"torchvision-\d+\.\d+\.\d+(\+|%2B)cu(?<cu>\d+)-(cp3{PythonMinor}-cp3{PythonMinor}|py3-none)-{platform}\.whl")
            .Select(m => int.Parse(m.Groups["cu"].Value))];

    /// <summary>
    /// Newest version, then newest CUDA tag, among the wheel links in a simple-index page; only CUDA versions in
    /// <paramref name="tags"/> and versions up to <paramref name="newest"/> when those are given.
    /// </summary>
    public static (string Version, int Cu)? PickCudaWheel(string html, string pattern, int driverCuda,
        IReadOnlySet<int>? tags = null, Version? newest = null)
    {
        var best = new Regex(pattern).Matches(html)
            .Select(m => (Version: m.Groups["v"].Value, Cu: int.Parse(m.Groups["cu"].Value)))
            .Where(x => x.Cu <= driverCuda && x.Cu >= 128 && (tags is null || tags.Contains(x.Cu))
                        && (newest is null || Version.Parse(x.Version) <= newest))
            .Distinct()
            .OrderByDescending(x => Version.Parse(x.Version)).ThenByDescending(x => x.Cu)
            .FirstOrDefault();
        return best.Version is null ? null : best;
    }

    // ------------------------------------------------------------------ install

    /// <summary>Downloads Python, installs the packages into it, checks that torch sees the GPU, then swaps it into place.</summary>
    public static async Task<InstalledTool> InstallAsync(ToolDefinition def, AvailableRelease release, AppSettings settings,
        IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        void Report(string stage, double f) => progress?.Report(new(def.Name, stage, f));
        var work = AppPaths.Ensure(Path.Combine(settings.ResolveTemp(), "tool-downloads", "python-" + Guid.NewGuid().ToString("N")[..8]));
        try
        {
            var tar = Path.Combine(work, release.AssetName);
            await ToolManager.DownloadAsync(release.Url, tar, release.Size, f => Report("Downloading Python", f), ct);
            Report("Extracting Python", 0);
            var staging = Path.Combine(work, "staging");
            // The archive holds one top-level "python" folder, which ExtractAsync flattens into staging.
            await ArchiveExtractor.ExtractAsync(tar, staging, ct);
            Platform.MakeFolderExecutable(staging);
            var python = Path.Combine(staging, RelativeExe);
            if (!File.Exists(python)) throw new InvalidOperationException($"{RelativeExe} was not found in " + release.AssetName);

            await PipAsync(python, ["install", "--upgrade", "pip"], "Updating pip", Report, ct);
            var cuda = await FindCudaTorchAsync(ct);
            if (cuda?.VisionVersion is { } vision)
            {
                // Windows on Arm: NVIDIA's CUDA torch + torchvision, their dependencies from PyPI.
                await PipAsync(python, ["install", "--upgrade", $"torch=={cuda.Version}+{cuda.Tag}", $"torchvision=={vision}+{cuda.Tag}",
                        "--extra-index-url", cuda.Index],
                    $"Installing PyTorch {cuda.Version} for CUDA ({cuda.Tag}, NVIDIA Windows on Arm build)", Report, ct);
                await PipAsync(python, ["install", "--upgrade", "spandrel"], "Installing spandrel", Report, ct);
            }
            else if (cuda is not null)
            {
                // torch and torchvision from the CUDA index (it also mirrors their dependencies), the rest from PyPI.
                await PipAsync(python, ["install", "--upgrade", $"torch=={cuda.Version}", "torchvision>=0.20", "--index-url", cuda.Index],
                    $"Installing PyTorch {cuda.Version} for CUDA ({cuda.Tag})", Report, ct);
                await PipAsync(python, ["install", "--upgrade", "spandrel"], "Installing spandrel", Report, ct);
            }
            else if (WinArm)
            {
                // Windows on Arm without an NVIDIA GPU: PyPI has no ARM64 torch, download.pytorch.org has CPU builds
                // (its ARM64 torchvision is an "a0" pre-release, hence --pre).
                await PipAsync(python, ["install", "--upgrade", "--pre", "torch", "torchvision", "--index-url", $"{TorchIndex}/cpu"],
                    "Installing PyTorch (CPU build for Windows on Arm)", Report, ct);
                await PipAsync(python, ["install", "--upgrade", "spandrel"], "Installing spandrel", Report, ct);
            }
            else
            {
                await PipAsync(python, ["install", "--upgrade", .. Packages], "Installing PyTorch and spandrel", Report, ct);
            }
            // Diffusion engines keep their packages in this Python: put them back into the new one.
            foreach (var d in ToolCatalog.All.Where(t => t.Source == ToolSourceKind.PythonSource && ToolManager.GetInstalled(t) is not null))
                await PythonSourceInstaller.InstallPackagesAsync(python, d, Report, ct);

            Report("Checking PyTorch on the GPU", 0.95);
            var check = await ProcessRunner.CaptureAsync(new()
            {
                FileName = python,
                Args = ["-c", "import platform, torch, spandrel; print('UFCHECK', platform.python_version(), torch.__version__, spandrel.__version__, " +
                              "'cuda' if torch.cuda.is_available() else 'mps' if torch.backends.mps.is_available() else 'cpu')"],
                Environment = Environment(),
            }, ct, 300_000);
            if (!check.Success) throw new InvalidOperationException("PyTorch does not load:\n" + check.Output.Trim());
            // Output is stdout followed by stderr, where PyTorch may print warnings: find the marked line.
            var line = check.Output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("UFCHECK "))
                ?? throw new InvalidOperationException("PyTorch check printed no version:\n" + check.Output.Trim());
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1..];
            if (parts.Length < 3) throw new InvalidOperationException("PyTorch check printed an unexpected line: " + line);
            var version = VersionString(parts[0], parts[1], parts[2]);
            var device = parts.ElementAtOrDefault(3) ?? "cpu";

            var target = ToolManager.FolderOf(def);
            var backup = target + ".old";
            if (Directory.Exists(backup)) Directory.Delete(backup, true);
            if (Directory.Exists(target)) Platform.MoveDirectory(target, backup);
            Platform.MoveDirectory(staging, target);
            var info = new InstalledTool
            {
                Version = version,
                Asset = release.AssetName,
                ExecutablePath = RelativeExe,
                InstalledAt = DateTimeOffset.Now,
            };
            ToolManager.WriteMarker(def, info);
            Report($"Installed {version}" + device switch
            {
                "cuda" => " (GPU: CUDA)",
                "mps" => " (GPU: MPS)",
                _ => " (no GPU: CPU only)",
            }, 1);
            return info;
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }
    }

    /// <summary>
    /// Windows on Arm, for the diffusion engines' packages: wheels only. Many packages have no win_arm64 wheel and pip
    /// would build them from source, which needs Visual Studio's ARM64 C++ tools (and Rust for some); open_clip_torch
    /// 4.x pulls in tiktoken that way. With wheels only pip picks the newest versions that have one (open_clip_torch
    /// 3.x, which SUPIR works with). Not for the torch installs: download.pytorch.org's CPU index has no win_arm64
    /// MarkupSafe wheel, and its pure-Python fallback build is what lets that install work.
    /// </summary>
    internal static string[] WheelsOnly => WinArm ? ["--only-binary=:all:"] : [];

    internal static async Task PipAsync(string python, string[] args, string stage, Action<string, double> report, CancellationToken ct)
    {
        var tail = new Queue<string>();
        report(stage, 0.1);
        int code = await ProcessRunner.RunAsync(new()
        {
            FileName = python,
            Args = ["-m", "pip", .. args, "--no-input", "--progress-bar", "off"],
            Environment = Environment(),
        }, line =>
        {
            lock (tail) { tail.Enqueue(line); if (tail.Count > 25) tail.Dequeue(); }
            var m = Regex.Match(line, @"^(Collecting|Downloading|Installing collected packages:|Successfully installed)\s*(.*)$");
            if (m.Success) report($"{stage}: {m.Groups[1].Value} {m.Groups[2].Value}".Trim(), 0.5);
        }, ct);
        if (code != 0)
        {
            string output;
            lock (tail) output = string.Join('\n', tail);
            throw new InvalidOperationException($"pip {string.Join(' ', args)} failed:\n{output}");
        }
    }

    /// <summary>Writes the worker script next to the private Python (refreshed when the app's copy changes).</summary>
    public static string WorkerScript(string name = "uf_torch_worker.py")
    {
        var dir = AppPaths.Ensure(Path.Combine(AppPaths.Root, "Scripts"));
        var path = Path.Combine(dir, name);
        using var s = typeof(PythonInstaller).Assembly.GetManifestResourceStream("UpscaleForge.Core.Resources." + name)
            ?? throw new InvalidOperationException("Worker script resource missing: " + name);
        using var r = new StreamReader(s);
        var text = r.ReadToEnd();
        if (!File.Exists(path) || File.ReadAllText(path) != text) File.WriteAllText(path, text);
        return path;
    }
}
