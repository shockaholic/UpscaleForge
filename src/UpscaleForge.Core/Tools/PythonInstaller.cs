using System.Text.Json;
using System.Text.RegularExpressions;
using UpscaleForge.Core.Processes;

namespace UpscaleForge.Core.Tools;

/// <summary>
/// The app's own Python: a relocatable CPython from python-build-standalone in Tools/Python, with PyTorch (MPS),
/// torchvision and spandrel installed from PyPI into it. Nothing touches the system or Homebrew Python.
/// </summary>
public static class PythonInstaller
{
    const string PbsRepo = "astral-sh/python-build-standalone";
    public const int PythonMinor = 13;

    /// <summary>Packages installed into the private Python. spandrel pulls in torch, torchvision, safetensors, numpy, einops.</summary>
    public static readonly string[] Packages = ["torch", "torchvision", "spandrel"];

    /// <summary>Full path of the private python3, or null when it is not installed.</summary>
    public static string? PythonPath() => ToolManager.PathOf(ToolCatalog.Python);

    /// <summary>Environment for every run of the private Python.</summary>
    public static Dictionary<string, string> Environment() => new()
    {
        ["PYTHONNOUSERSITE"] = "1",
        ["PYTHONUNBUFFERED"] = "1",
        ["PYTORCH_ENABLE_MPS_FALLBACK"] = "1",
        ["PIP_DISABLE_PIP_VERSION_CHECK"] = "1",
        ["PIP_CACHE_DIR"] = Path.Combine(AppPaths.DefaultTemp, "pip-cache"),
    };

    /// <summary>"3.13.9 · torch 2.15.0 · spandrel 0.4.2": changes whenever any of the three has a new release.</summary>
    public static async Task<AvailableRelease?> FindLatestAsync(AppSettings settings, CancellationToken ct)
    {
        var (asset, _) = await FindPythonAssetAsync(settings, ct);
        if (asset is null) return null;
        var py = Regex.Match(asset.Name, @"cpython-(?<v>3\.\d+\.\d+)").Groups["v"].Value;
        var torch = await PyPiVersionAsync("torch", ct);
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
        var rx = new Regex($@"^cpython-3\.{PythonMinor}\.\d+\+\d+-aarch64-apple-darwin-install_only_stripped\.tar\.gz$");
        return (rel.Assets.FirstOrDefault(a => rx.IsMatch(a.Name)), tag);
    }

    static async Task<string> PyPiVersionAsync(string package, CancellationToken ct)
    {
        var json = await GitHubClient.Http.GetStringAsync($"https://pypi.org/pypi/{package}/json", ct);
        return JsonDocument.Parse(json).RootElement.GetProperty("info").GetProperty("version").GetString() ?? "?";
    }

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
            var python = Path.Combine(staging, "bin", "python3");
            if (!File.Exists(python)) throw new InvalidOperationException("bin/python3 was not found in " + release.AssetName);

            await PipAsync(python, ["install", "--upgrade", "pip"], "Updating pip", Report, ct);
            await PipAsync(python, ["install", "--upgrade", .. Packages], "Installing PyTorch and spandrel", Report, ct);
            // Diffusion engines keep their packages in this Python: put them back into the new one.
            foreach (var d in ToolCatalog.All.Where(t => t.Source == ToolSourceKind.PythonSource && ToolManager.GetInstalled(t) is not null))
                await PythonSourceInstaller.InstallPackagesAsync(python, d, Report, ct);

            Report("Checking PyTorch on the GPU", 0.95);
            var check = await ProcessRunner.CaptureAsync(new()
            {
                FileName = python,
                Args = ["-c", "import platform, torch, spandrel; print(platform.python_version(), torch.__version__, spandrel.__version__, torch.backends.mps.is_available())"],
                Environment = Environment(),
            }, ct, 300_000);
            if (!check.Success) throw new InvalidOperationException("PyTorch does not load:\n" + check.Output.Trim());
            var parts = check.Output.Trim().Split('\n').Last().Split(' ');
            var version = VersionString(parts[0], parts[1], parts[2]);

            var target = ToolManager.FolderOf(def);
            var backup = target + ".old";
            if (Directory.Exists(backup)) Directory.Delete(backup, true);
            if (Directory.Exists(target)) Directory.Move(target, backup);
            Directory.Move(staging, target);
            var info = new InstalledTool
            {
                Version = version,
                Asset = release.AssetName,
                ExecutablePath = Path.Combine("bin", "python3"),
                InstalledAt = DateTimeOffset.Now,
            };
            ToolManager.WriteMarker(def, info);
            Report($"Installed {version}" + (parts.ElementAtOrDefault(3) == "True" ? " (GPU: MPS)" : " (no MPS: CPU only)"), 1);
            return info;
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }
    }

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
