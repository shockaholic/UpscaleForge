using System.Text.RegularExpressions;
using UpscaleForge.Core.Processes;

namespace UpscaleForge.Core.Tools;

public sealed class InstalledTool
{
    public string Version { get; set; } = "";
    public string Asset { get; set; } = "";
    public string ExecutablePath { get; set; } = ""; // relative to the tool folder
    public DateTimeOffset InstalledAt { get; set; }
}

public sealed class AvailableRelease
{
    public string Version { get; set; } = "";
    public string AssetName { get; set; } = "";
    public string Url { get; set; } = "";
    public long Size { get; set; }
    public string PageUrl { get; set; } = "";
}

public sealed class ToolStatus
{
    public required ToolDefinition Definition { get; init; }
    public InstalledTool? Installed { get; set; }
    public AvailableRelease? Latest { get; set; }
    public string? Error { get; set; }

    public bool IsInstalled => Installed is not null;
    public bool UpdateAvailable =>
        Latest is not null && (Installed is null || !string.Equals(Installed.Version, Latest.Version, StringComparison.OrdinalIgnoreCase));
}

public sealed record InstallProgress(string Tool, string Stage, double Fraction);

public sealed class ToolManager
{
    const string MarkerFile = ".upscaleforge-tool.json";
    static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(6);

    readonly AppSettings _settings;
    readonly GitHubClient _gh;
    readonly Dictionary<string, AvailableRelease> _cache;
    static string CachePath => Path.Combine(AppPaths.Settings, "tool-release-cache.json");
    DateTimeOffset _cacheTime;

    public ToolManager(AppSettings settings)
    {
        _settings = settings;
        _gh = new GitHubClient(GitHubClient.TokenFrom(settings));
        var c = Json.Load<ReleaseCache>(CachePath);
        _cache = c?.Releases ?? new();
        _cacheTime = c?.Time ?? DateTimeOffset.MinValue;
    }

    sealed class ReleaseCache
    {
        public DateTimeOffset Time { get; set; }
        public Dictionary<string, AvailableRelease> Releases { get; set; } = new();
    }

    public static string FolderOf(ToolDefinition def) => Path.Combine(AppPaths.Tools, def.Folder);

    public static InstalledTool? GetInstalled(ToolDefinition def)
    {
        var info = Json.Load<InstalledTool>(Path.Combine(FolderOf(def), MarkerFile));
        if (info is not null && File.Exists(Path.Combine(FolderOf(def), info.ExecutablePath))) return info;

        // Tool copied in by hand without a marker.
        var exe = FindExecutable(FolderOf(def), def.Executable);
        if (exe is null) return null;
        return new InstalledTool { Version = "manual", ExecutablePath = Path.GetRelativePath(FolderOf(def), exe) };
    }

    /// <summary>Full path of a tool's executable, or null if it is not installed.</summary>
    public static string? PathOf(string id)
    {
        var def = ToolCatalog.Get(id);
        var inst = GetInstalled(def);
        return inst is null ? null : Path.Combine(FolderOf(def), inst.ExecutablePath);
    }

    public static string Require(string id) =>
        PathOf(id) ?? throw new FileNotFoundException($"{ToolCatalog.Get(id).Name} is not installed. Open Tools and click Install.");

    public static string? FFprobePath()
    {
        var ff = PathOf(ToolCatalog.FFmpeg);
        if (ff is null) return null;
        var probe = Path.Combine(Path.GetDirectoryName(ff)!, ToolCatalog.Exe("ffprobe"));
        return File.Exists(probe) ? probe : null;
    }

    static string? FindExecutable(string folder, string exe)
    {
        if (!Directory.Exists(folder)) return null;
        return Directory.EnumerateFiles(folder, exe, SearchOption.AllDirectories)
            .Where(p => !p.Contains(".old" + Path.DirectorySeparatorChar))
            .OrderBy(p => p.Length)
            .FirstOrDefault();
    }

    public List<ToolStatus> GetStatuses() =>
        ToolCatalog.All.Select(d => new ToolStatus
        {
            Definition = d,
            Installed = GetInstalled(d),
            Latest = _cache.GetValueOrDefault(d.Id),
        }).ToList();

    public bool CacheIsFresh => DateTimeOffset.Now - _cacheTime < CacheLifetime;

    public async Task CheckAllAsync(IList<ToolStatus> statuses, CancellationToken ct)
    {
        foreach (var s in statuses)
        {
            try
            {
                s.Latest = await FindLatestAsync(s.Definition, ct);
                s.Error = s.Latest is null ? "No matching download found in recent releases." : null;
                if (s.Latest is not null) _cache[s.Definition.Id] = s.Latest;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                s.Error = ex.Message;
                if (ex.Message.Contains("rate limit")) break;
            }
        }
        _cacheTime = DateTimeOffset.Now;
        Json.Save(CachePath, new ReleaseCache { Time = _cacheTime, Releases = _cache });
    }

    public async Task<AvailableRelease?> FindLatestAsync(ToolDefinition def, CancellationToken ct)
    {
        if (def.Source == ToolSourceKind.MartinRiedlFFmpeg) return await FindLatestMacFFmpegAsync(ct);
        if (def.Source == ToolSourceKind.PythonTorch) return await PythonInstaller.FindLatestAsync(_settings, ct);
        if (def.Source == ToolSourceKind.PythonSource) return PythonSourceInstaller.Latest(def);

        var releases = await _gh.GetReleasesAsync(def.Repo, def.ReleaseScanDepth, ct);
        foreach (var pattern in def.Assets)
        {
            var rx = new Regex(pattern, RegexOptions.IgnoreCase);
            foreach (var rel in releases.Where(r => !r.Draft && !r.Prerelease && !def.ExcludeTags.Contains(r.TagName)))
            {
                // One release can carry several versions (BtbN's "latest": n8.1 and n9.1 builds): take the highest.
                var (asset, m) = rel.Assets.Select(a => (a, m: rx.Match(a.Name))).Where(x => x.m.Success)
                    .OrderByDescending(x => Version.TryParse(x.m.Groups["ver"].Value, out var v) ? v : new Version(0, 0))
                    .FirstOrDefault();
                if (asset is null) continue;
                return new AvailableRelease
                {
                    Version = m.Groups["ver"].Success ? m.Groups["ver"].Value : rel.TagName,
                    AssetName = asset.Name,
                    Url = asset.Url,
                    Size = asset.Size,
                    PageUrl = rel.HtmlUrl,
                };
            }
        }
        return null;
    }

    const string RiedlSite = "https://ffmpeg.martin-riedl.de";

    /// <summary>
    /// ffmpeg.martin-riedl.de lists "/download/macos/arm64/&lt;stamp&gt;_&lt;version&gt;/ffmpeg.zip". Release builds
    /// have a plain version ("8.0"), snapshots a git describe ("N-129310-g94cafa1805"); prefer the release.
    /// </summary>
    static async Task<AvailableRelease?> FindLatestMacFFmpegAsync(CancellationToken ct)
    {
        var html = await GitHubClient.Http.GetStringAsync(RiedlSite + "/", ct);
        var links = Regex.Matches(html, @"/download/macos/arm64/(?<stamp>\d+)_(?<ver>[^/""]+)/ffmpeg\.zip")
            .Select(m => (path: m.Value, stamp: long.Parse(m.Groups["stamp"].Value), ver: m.Groups["ver"].Value))
            .DistinctBy(x => x.path)
            .ToList();
        var pick = links.Where(x => Regex.IsMatch(x.ver, @"^\d+(\.\d+)*$")).OrderByDescending(x => x.stamp).FirstOrDefault();
        if (pick.path is null) pick = links.OrderByDescending(x => x.stamp).FirstOrDefault();
        if (pick.path is null) return null;
        return new AvailableRelease
        {
            Version = pick.ver,
            AssetName = "ffmpeg.zip",
            Url = RiedlSite + pick.path,
            PageUrl = RiedlSite,
        };
    }

    /// <summary>
    /// Downloads and installs the newest build. The previous version is kept in
    /// "&lt;folder&gt;.old" so it can be restored with <see cref="Rollback"/>.
    /// </summary>
    public async Task InstallAsync(ToolStatus status, IProgress<InstallProgress>? progress, CancellationToken ct)
    {
        var def = status.Definition;
        var latest = status.Latest ?? await FindLatestAsync(def, ct)
            ?? throw new InvalidOperationException($"No download found for {def.Name}.");
        if (def.Source == ToolSourceKind.PythonTorch)
        {
            status.Installed = await PythonInstaller.InstallAsync(def, latest, _settings, progress, ct);
            return;
        }
        if (def.Source == ToolSourceKind.PythonSource)
        {
            status.Installed = await PythonSourceInstaller.InstallAsync(def, latest, _settings, progress, ct);
            return;
        }

        var work = AppPaths.Ensure(Path.Combine(_settings.ResolveTemp(), "tool-downloads", def.Id + "-" + Guid.NewGuid().ToString("N")[..8]));
        try
        {
            var file = Path.Combine(work, latest.AssetName);
            await DownloadAsync(latest.Url, file, latest.Size, f => progress?.Report(new(def.Name, "Downloading", f)), ct);

            progress?.Report(new(def.Name, "Extracting", 0));
            var staging = Path.Combine(work, "staging");
            await ArchiveExtractor.ExtractAsync(file, staging, ct);

            if (def.Source == ToolSourceKind.MartinRiedlFFmpeg)
            {
                // ffprobe is a separate download next to ffmpeg.zip.
                var probeZip = Path.Combine(work, "ffprobe.zip");
                await DownloadAsync(latest.Url.Replace("/ffmpeg.zip", "/ffprobe.zip"), probeZip, 0,
                    f => progress?.Report(new(def.Name, "Downloading ffprobe", f)), ct);
                var probeDir = Path.Combine(work, "probe");
                await ArchiveExtractor.ExtractAsync(probeZip, probeDir, ct);
                foreach (var f in Directory.GetFiles(probeDir, "*", SearchOption.AllDirectories))
                    File.Move(f, Path.Combine(staging, Path.GetFileName(f)), true);
            }
            if (def.Id == ToolCatalog.FFmpeg && Directory.Exists(Path.Combine(staging, "bin")))
            {
                // BtbN's zip: bin\ffmpeg.exe, ffprobe.exe, ffplay.exe plus doc\ and LICENSE. Keep ffmpeg and ffprobe at the
                // top of the folder, as on the Mac (ffplay is a 190 MB player the app never uses).
                foreach (var f in Directory.GetFiles(Path.Combine(staging, "bin")))
                    if (!Path.GetFileName(f).StartsWith("ffplay", StringComparison.OrdinalIgnoreCase))
                        File.Move(f, Path.Combine(staging, Path.GetFileName(f)), true);
                foreach (var d in new[] { "bin", "doc" })
                    if (Directory.Exists(Path.Combine(staging, d))) Directory.Delete(Path.Combine(staging, d), true);
            }
            Platform.MakeFolderExecutable(staging);

            var exe = FindExecutable(staging, def.Executable)
                ?? throw new InvalidOperationException($"{def.Executable} was not found in {latest.AssetName}.");

            var target = FolderOf(def);
            var backup = target + ".old";
            if (Directory.Exists(backup)) Directory.Delete(backup, true);
            if (Directory.Exists(target)) Platform.MoveDirectory(target, backup);
            Platform.MoveDirectory(staging, target);

            var info = new InstalledTool
            {
                Version = latest.Version,
                Asset = latest.AssetName,
                ExecutablePath = Path.GetRelativePath(staging, exe),
                InstalledAt = DateTimeOffset.Now,
            };
            WriteMarker(def, info);
            status.Installed = info;
            progress?.Report(new(def.Name, "Installed " + latest.Version, 1));
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }
    }

    public static void WriteMarker(ToolDefinition def, InstalledTool info) =>
        Json.Save(Path.Combine(FolderOf(def), MarkerFile), info);

    public static bool CanRollback(ToolDefinition def) => Directory.Exists(FolderOf(def) + ".old");

    public static void Rollback(ToolDefinition def)
    {
        var target = FolderOf(def);
        var backup = target + ".old";
        if (!Directory.Exists(backup)) return;
        var swap = target + ".swap";
        if (Directory.Exists(target)) Platform.MoveDirectory(target, swap);
        Platform.MoveDirectory(backup, target);
        if (Directory.Exists(swap)) Platform.MoveDirectory(swap, backup);
    }

    public static async Task DownloadAsync(string url, string file, long expectedSize, Action<double>? onProgress, CancellationToken ct)
    {
        using var res = await GitHubClient.Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();
        long total = res.Content.Headers.ContentLength ?? expectedSize;
        await using var src = await res.Content.ReadAsStreamAsync(ct);
        await using var dst = File.Create(file);
        var buf = new byte[1 << 20];
        long done = 0;
        int n;
        var last = DateTime.MinValue;
        while ((n = await src.ReadAsync(buf, ct)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
            done += n;
            if (total > 0 && (DateTime.Now - last).TotalMilliseconds > 150)
            {
                onProgress?.Invoke((double)done / total);
                last = DateTime.Now;
            }
        }
        onProgress?.Invoke(1);
    }

    /// <summary>Runs the tool to show what is really installed (first non-empty output line).</summary>
    public static async Task<string> ProbeVersionAsync(string id, CancellationToken ct = default)
    {
        var path = PathOf(id);
        if (path is null) return "";
        if (ToolCatalog.Get(id) is { Source: ToolSourceKind.PythonSource } src)
            return $"{src.Repo} @ {GetInstalled(src)?.Version} (runs in the private Python)";
        var args = id switch
        {
            ToolCatalog.FFmpeg => new List<string> { "-hide_banner", "-version" },
            ToolCatalog.Python => ["-c", "import torch, spandrel; print('torch', torch.__version__, 'spandrel', spandrel.__version__, " +
                "'cuda' if torch.cuda.is_available() else 'mps' if torch.backends.mps.is_available() else 'cpu')"],
            _ => ["-h"],
        };
        try
        {
            var r = await ProcessRunner.CaptureAsync(new() { FileName = path, Args = args, Environment = PythonInstaller.Environment() }, ct, 60_000);
            return r.Output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        }
        catch { return ""; }
    }
}

public static class ArchiveExtractor
{
    /// <summary>
    /// Extracts .zip (ditto: keeps symlinks, execute bits and code signatures) or .tar.* into <paramref name="dest"/>.
    /// If everything sits inside a single top-level folder, that folder is flattened.
    /// </summary>
    public static async Task ExtractAsync(string archive, string dest, CancellationToken ct)
    {
        Directory.CreateDirectory(dest);
        var name = Path.GetFileName(archive).ToLowerInvariant();
        if (OperatingSystem.IsWindows() && name.EndsWith(".zip"))
        {
            await Task.Run(() => System.IO.Compression.ZipFile.ExtractToDirectory(archive, dest, overwriteFiles: true), ct);
        }
        else
        {
            // Windows 10+ ships bsdtar as System32\tar.exe; it reads .tar.gz / .tar.zst.
            ProcessSpec spec = OperatingSystem.IsWindows()
                ? new() { FileName = Path.Combine(Environment.SystemDirectory, "tar.exe"), Args = ["-xf", archive, "-C", dest] }
                : name.EndsWith(".zip")
                    ? new() { FileName = "/usr/bin/ditto", Args = ["-x", "-k", archive, dest] }
                    : new() { FileName = "/usr/bin/tar", Args = ["-xf", archive, "-C", dest] };
            var r = await ProcessRunner.CaptureAsync(spec, ct, 600_000);
            if (!r.Success) throw new InvalidOperationException($"Extracting {Path.GetFileName(archive)} failed: {r.Output.Trim()}");
        }
        // Zips made on a Mac carry a __MACOSX folder of resource forks.
        var junk = Path.Combine(dest, "__MACOSX");
        if (Directory.Exists(junk)) Directory.Delete(junk, true);
        Flatten(dest);
    }

    static void Flatten(string dest)
    {
        var entries = Directory.GetFileSystemEntries(dest);
        if (entries.Length != 1 || !Directory.Exists(entries[0])) return;
        var inner = Path.Combine(dest, "__flatten_" + Guid.NewGuid().ToString("N"));
        Platform.MoveDirectory(entries[0], inner);
        foreach (var e in Directory.GetFileSystemEntries(inner))
        {
            var target = Path.Combine(dest, Path.GetFileName(e));
            if (Directory.Exists(e)) Platform.MoveDirectory(e, target);
            else File.Move(e, target, true);
        }
        Directory.Delete(inner, true);
    }
}
