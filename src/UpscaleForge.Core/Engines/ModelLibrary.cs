using System.Text.Json;
using UpscaleForge.Core.Processes;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.Core.Engines;

/// <summary>What spandrel reports about a model file (uf_torch_worker.py --info).</summary>
public sealed class TorchModelInfo
{
    public string Architecture { get; set; } = "";
    public string ArchitectureId { get; set; } = "";
    public int Scale { get; set; } = 1;
    public int InputChannels { get; set; } = 3;
    public int OutputChannels { get; set; } = 3;
    public bool SupportsHalf { get; set; }
    public bool SupportsBfloat16 { get; set; }
    public string SizeRequirements { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public string Purpose { get; set; } = "";
    /// <summary>How many source frames make one output frame (1, or e.g. 5 for a TemporalSPANv2 video model).</summary>
    public int Frames { get; set; } = 1;
    public bool IsRgb => InputChannels == 3 && OutputChannels == 3;
}

/// <summary>Where a downloaded model came from (OpenModelDB), shown in the model list.</summary>
public sealed class ModelSource
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Author { get; set; } = "";
    public string License { get; set; } = "";
    public string Description { get; set; } = "";
    public List<string> Tags { get; set; } = [];
}

public sealed class LocalModel
{
    public required string FileName { get; init; }
    public required string Path { get; init; }
    public long Size { get; init; }
    public TorchModelInfo? Info { get; init; }
    /// <summary>Why spandrel could not load the file, if it could not.</summary>
    public string? Error { get; init; }
    public ModelSource? Source { get; init; }
    public bool Usable => Info is { IsRgb: true } && Error is null;
    public string DisplayName => Source?.Name is { Length: > 0 } n ? n : System.IO.Path.GetFileNameWithoutExtension(FileName);
    public string Summary => Error is not null ? "cannot load: " + Error
        : Info is null ? "not inspected yet"
        : $"{Info.Architecture}, {Info.Scale}x" + (Info.Frames > 1 ? $", {Info.Frames} frames" : "") + (Info.IsRgb ? "" : $", {Info.InputChannels}->{Info.OutputChannels} channels (not supported)");
    public override string ToString() => DisplayName;
}

/// <summary>
/// The Models folder. Each file is inspected once with the PyTorch worker (spandrel decides the architecture and
/// scale); the result is cached in .library.json together with its size and date, so edits are noticed.
/// </summary>
public static class ModelLibrary
{
    public static readonly string[] Extensions = [".pth", ".safetensors", ".pt", ".ckpt"];

    sealed class Entry
    {
        public long Size { get; set; }
        public long Modified { get; set; }
        public TorchModelInfo? Info { get; set; }
        public string? Error { get; set; }
        public ModelSource? Source { get; set; }
    }

    static readonly object Gate = new();
    static Dictionary<string, Entry>? _cache;

    /// <summary>Raised (on any thread) after a model is added, inspected or deleted.</summary>
    public static event Action? Changed;

    static string CachePath => System.IO.Path.Combine(AppPaths.Models, ".library.json");

    static Dictionary<string, Entry> Cache
    {
        get
        {
            lock (Gate)
                return _cache ??= Json.Load<Dictionary<string, Entry>>(CachePath) ?? new(StringComparer.Ordinal);
        }
    }

    static void SaveCache()
    {
        lock (Gate) Json.Save(CachePath, Cache);
    }

    public static bool IsModelFile(string path) =>
        Extensions.Contains(System.IO.Path.GetExtension(path).ToLowerInvariant());

    /// <summary>Full path of a model given by file name (Models folder) or by absolute path.</summary>
    public static string PathOf(string model) =>
        System.IO.Path.IsPathRooted(model) ? model : System.IO.Path.Combine(AppPaths.Models, model);

    public static IReadOnlyList<LocalModel> List()
    {
        var list = new List<LocalModel>();
        foreach (var file in Directory.EnumerateFiles(AppPaths.Models).Where(IsModelFile).Order(StringComparer.OrdinalIgnoreCase))
            list.Add(Describe(file));
        return list;
    }

    public static LocalModel? Find(string model)
    {
        if (string.IsNullOrWhiteSpace(model)) return null;
        var path = PathOf(model);
        return File.Exists(path) ? Describe(path) : null;
    }

    static LocalModel Describe(string path)
    {
        var fi = new FileInfo(path);
        Entry? e;
        lock (Gate) Cache.TryGetValue(fi.Name, out e);
        bool fresh = e is not null && e.Size == fi.Length && e.Modified == fi.LastWriteTimeUtc.Ticks;
        return new LocalModel
        {
            FileName = fi.Name,
            Path = fi.FullName,
            Size = fi.Length,
            Info = fresh ? e!.Info : null,
            Error = fresh ? e!.Error : null,
            Source = e?.Source,
        };
    }

    /// <summary>Cached info, or runs the worker's --info. Throws when spandrel cannot load the file.</summary>
    public static async Task<TorchModelInfo> InspectAsync(string model, CancellationToken ct)
    {
        var m = Find(model) ?? throw new FileNotFoundException("Model file not found: " + PathOf(model));
        if (m.Info is not null) return m.Info;
        if (m.Error is not null) throw new InvalidOperationException($"{m.FileName}: {m.Error}");

        var fi = new FileInfo(m.Path);
        var r = await ProcessRunner.CaptureAsync(TorchWorker.InfoSpec(m.Path), ct, 180_000);
        var json = r.Output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith('{'));
        var entry = new Entry { Size = fi.Length, Modified = fi.LastWriteTimeUtc.Ticks, Source = m.Source };
        if (r.Success && json is not null)
            entry.Info = JsonSerializer.Deserialize<TorchModelInfo>(json, Json.Options);
        else
            entry.Error = TorchWorker.ErrorFrom(r.Output);
        lock (Gate) Cache[m.FileName] = entry;
        SaveCache();
        Changed?.Invoke();
        if (entry.Info is null) throw new InvalidOperationException($"{m.FileName}: {entry.Error}");
        return entry.Info;
    }

    /// <summary>Inspects every file that has no cached result yet (new downloads, files copied in by hand).</summary>
    public static async Task ScanAsync(Action<string>? log, CancellationToken ct)
    {
        foreach (var m in List().Where(m => m.Info is null && m.Error is null))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var info = await InspectAsync(m.FileName, ct);
                log?.Invoke($"{m.FileName}: {info.Architecture}, {info.Scale}x");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { log?.Invoke(ex.Message); }
        }
    }

    public static void SetSource(string fileName, ModelSource source)
    {
        lock (Gate)
        {
            if (!Cache.TryGetValue(fileName, out var e)) Cache[fileName] = e = new Entry();
            e.Source = source;
        }
        SaveCache();
        Changed?.Invoke();
    }

    public static void Delete(string fileName)
    {
        File.Delete(PathOf(fileName));
        lock (Gate) Cache.Remove(fileName);
        SaveCache();
        Changed?.Invoke();
    }

    public static void NotifyChanged() => Changed?.Invoke();
}

/// <summary>Command lines for the PyTorch worker script in the app's private Python.</summary>
public static class TorchWorker
{
    static ProcessSpec Spec(List<string> args)
    {
        var python = ToolManager.Require(ToolCatalog.Python);
        var script = PythonInstaller.WorkerScript();
        return new ProcessSpec
        {
            FileName = python,
            Args = [script, .. args],
            WorkingDirectory = System.IO.Path.GetDirectoryName(script),
            Environment = PythonInstaller.Environment(),
        };
    }

    public static ProcessSpec InfoSpec(string modelPath) => Spec(["--info", modelPath]);

    /// <summary>Streams rgb48le frames of <paramref name="width"/> x <paramref name="height"/> from stdin to stdout.</summary>
    public static ProcessSpec StreamSpec(EngineSettings s, int width, int height) => Spec(
    [
        "--model", ModelLibrary.PathOf(s.Model),
        "--width", width.ToString(), "--height", height.ToString(),
        "--tile", Math.Max(0, s.TileSize).ToString(),
        "--fp16", s.Fp16 ? "1" : "0",
        "--steady", s.Steady ? "1" : "0",
        "--colour", s.MatchColours ? "1" : "0",
        "--device", s.Gpu == "cpu" ? "cpu" : Hardware.SystemHardware.TorchDevice,
    ]);

    /// <summary>The worker's "ERROR ..." line, else the last line of a Python traceback.</summary>
    public static string ErrorFrom(string output)
    {
        var lines = output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var err = lines.LastOrDefault(l => l.StartsWith("ERROR "));
        if (err is not null) return err[6..];
        return lines.LastOrDefault() ?? "the PyTorch worker failed without a message";
    }
}
