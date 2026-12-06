using UpscaleForge.Core.Processes;

namespace UpscaleForge.Core.Tools;

/// <summary>
/// Diffusion engines (SeedVR2, FlashVSR+, SUPIR): their Python source from GitHub at a pinned commit in Tools/&lt;folder&gt;,
/// and their packages pip-installed into the app's private Python. The worker script patches the upstream code at run
/// time for the Apple GPU, so the commit is fixed to the one those patches were tested with.
/// </summary>
public static class PythonSourceInstaller
{
    public static AvailableRelease Latest(ToolDefinition def) => new()
    {
        Version = def.Commit[..7],
        AssetName = $"{def.Repo.Split('/')[1]}-{def.Commit[..7]}.tar.gz",
        Url = $"https://codeload.github.com/{def.Repo}/tar.gz/{def.Commit}",
        PageUrl = $"https://github.com/{def.Repo}/tree/{def.Commit}",
    };

    public static async Task<InstalledTool> InstallAsync(ToolDefinition def, AvailableRelease release, AppSettings settings,
        IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        void Report(string stage, double f) => progress?.Report(new(def.Name, stage, f));
        var python = PythonInstaller.PythonPath()
            ?? throw new InvalidOperationException($"{def.Name} runs in the app's Python: install \"Python + PyTorch + spandrel\" first.");
        var work = AppPaths.Ensure(Path.Combine(settings.ResolveTemp(), "tool-downloads", def.Id + "-" + Guid.NewGuid().ToString("N")[..8]));
        try
        {
            var tar = Path.Combine(work, release.AssetName);
            await ToolManager.DownloadAsync(release.Url, tar, 0, f => Report("Downloading source", f * 0.2), ct);
            var staging = Path.Combine(work, "staging");
            await ArchiveExtractor.ExtractAsync(tar, staging, ct);
            var marker = Directory.EnumerateFiles(staging, def.Executable, SearchOption.AllDirectories).OrderBy(p => p.Length).FirstOrDefault()
                ?? throw new InvalidOperationException($"{def.Executable} was not found in {release.AssetName}.");

            await InstallPackagesAsync(python, def, (s, f) => Report(s, 0.2 + f * 0.7), ct);

            var target = ToolManager.FolderOf(def);
            var backup = target + ".old";
            if (Directory.Exists(backup)) Directory.Delete(backup, true);
            if (Directory.Exists(target)) Platform.MoveDirectory(target, backup);
            Platform.MoveDirectory(staging, target);
            var info = new InstalledTool
            {
                Version = release.Version,
                Asset = release.AssetName,
                ExecutablePath = Path.GetRelativePath(staging, marker),
                InstalledAt = DateTimeOffset.Now,
            };
            ToolManager.WriteMarker(def, info);
            Report($"Installed {release.Version}", 1);
            return info;
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }
    }

    /// <summary>pip-installs the tool's packages into <paramref name="python"/> (also after the Python itself is replaced).</summary>
    public static async Task InstallPackagesAsync(string python, ToolDefinition def, Action<string, double> report, CancellationToken ct)
    {
        if (def.PipPackages.Length > 0)
            await PythonInstaller.PipAsync(python, ["install", .. PythonInstaller.WheelsOnly, .. def.PipPackages],$"Installing packages for {def.Name}", report, ct);
        if (def.PipNoDeps.Length > 0)
            await PythonInstaller.PipAsync(python, ["install", "--no-deps", .. PythonInstaller.WheelsOnly, .. def.PipNoDeps], $"Installing {string.Join(", ", def.PipNoDeps)}", report, ct);
        if (def.CheckImports.Length == 0) return;
        report("Checking the packages load", 0.95);
        var check = await ProcessRunner.CaptureAsync(new()
        {
            FileName = python,
            Args = ["-c", "import " + string.Join(", ", def.CheckImports)],
            Environment = PythonInstaller.Environment(),
        }, ct, 300_000);
        if (!check.Success) throw new InvalidOperationException($"{def.Name}: packages do not load:\n" + check.Output.Trim());
    }
}
