using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.Core.Engines;

public sealed class OmdbResource
{
    public string Platform { get; init; } = "";
    public string Type { get; init; } = "";
    public long Size { get; init; }
    public string Sha256 { get; init; } = "";
    public List<string> Urls { get; init; } = [];
}

/// <summary>One model of the OpenModelDB catalog (openmodeldb.info).</summary>
public sealed class OmdbModel
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public List<string> Authors { get; init; } = [];
    public string License { get; init; } = "";
    public List<string> Tags { get; init; } = [];
    public string Description { get; init; } = "";
    public string Date { get; init; } = "";
    public string Architecture { get; init; } = "";
    public string ArchitectureName { get; init; } = "";
    public List<string> SizeTags { get; init; } = [];
    public int Scale { get; init; }
    public int InputChannels { get; init; } = 3;
    public int OutputChannels { get; init; } = 3;
    public bool VideoModel { get; init; }
    public List<OmdbResource> Resources { get; init; } = [];

    public string Author => string.Join(", ", Authors);
    /// <summary>The PyTorch file to download: safetensors when offered (it cannot carry code), else the first one we can fetch.</summary>
    public OmdbResource? PyTorch =>
        Resources.Where(r => r.Platform == "pytorch")
            .OrderBy(r => OpenModelDb.PickUrl(r.Urls) is null ? 1 : 0)
            .ThenBy(r => r.Type == "safetensors" ? 0 : 1)
            .FirstOrDefault();
    public string? DownloadUrl => LinkUrl ?? (PyTorch is { } r ? OpenModelDb.PickUrl(r.Urls) : null);
    /// <summary>A model file link the user pasted (not from the catalog): downloaded as it is.</summary>
    public string? LinkUrl { get; init; }
    /// <summary>A page to open in the browser when the file is only on Mega, OneDrive, Mediafire...</summary>
    public string? ManualUrl => PyTorch?.Urls.FirstOrDefault();
    public string WebPage => "https://openmodeldb.info/models/" + Id;
    public long DownloadSize => PyTorch?.Size ?? 0;

    /// <summary>Why the PyTorch engine cannot run this model, or null.</summary>
    public string? Unsupported =>
        PyTorch is null ? "no PyTorch file (ONNX only)"
        : VideoModel ? "video model (interpolation / multi-frame), not a single-frame upscaler"
        : InputChannels != 3 || OutputChannels != 3 ? $"{InputChannels}->{OutputChannels} channel model; only RGB models are supported"
        : OpenModelDb.UnsupportedArchitectures.Contains(Architecture) ? $"{ArchitectureName} is not supported by spandrel"
        : null;

    /// <summary>The file name used in the Models folder: the OpenModelDB id plus the resource type.</summary>
    public string FileName
    {
        get
        {
            // The URL's extension wins: some entries list type "pth" for a .safetensors file.
            var ext = DownloadUrl is { } u ? Path.GetExtension(new Uri(u).AbsolutePath).ToLowerInvariant() : "";
            if (!ModelLibrary.Extensions.Contains(ext)) ext = PyTorch?.Type is "safetensors" ? ".safetensors" : PyTorch?.Type is "pt" ? ".pt" : ".pth";
            return Id + ext;
        }
    }

    public string SearchText { get; init; } = "";
}

public sealed class OmdbCatalog
{
    public required List<OmdbModel> Models { get; init; }
    /// <summary>Tag id -> display name.</summary>
    public required Dictionary<string, string> Tags { get; init; }
    public DateTime FetchedUtc { get; init; }
}

/// <summary>
/// The OpenModelDB catalog (models.json, tags.json, architectures.json), cached for a day, and model downloads into
/// the Models folder with SHA-256 verification.
/// </summary>
public static class OpenModelDb
{
    const string Api = "https://openmodeldb.info/api/v1/";
    static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    /// <summary>OpenModelDB architectures that spandrel (without the non-commercial extras) cannot load.</summary>
    public static readonly HashSet<string> UnsupportedArchitectures = ["srformer", "ludvae", "spsr", "hma"];

    static string CacheDir => AppPaths.Ensure(Path.Combine(AppPaths.Settings, "openmodeldb"));

    /// <summary>Loads the catalog from the cache, downloading it when older than a day (or when <paramref name="refresh"/>).</summary>
    public static async Task<OmdbCatalog> LoadAsync(bool refresh, CancellationToken ct)
    {
        var files = new[] { "models.json", "tags.json", "architectures.json" };
        var models = Path.Combine(CacheDir, "models.json");
        bool stale = refresh || !files.All(f => File.Exists(Path.Combine(CacheDir, f)))
                     || DateTime.UtcNow - File.GetLastWriteTimeUtc(models) > MaxAge;
        if (stale)
        {
            try
            {
                foreach (var f in files)
                {
                    var bytes = await GitHubClient.Http.GetByteArrayAsync(Api + f, ct);
                    using (JsonDocument.Parse(bytes)) { }   // only replace the cache with valid JSON
                    var path = Path.Combine(CacheDir, f);
                    await File.WriteAllBytesAsync(path + ".tmp", bytes, ct);
                    File.Move(path + ".tmp", path, true);
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested && File.Exists(models))
            {
                // Offline: keep using the old copy.
            }
        }
        return Parse(
            await File.ReadAllTextAsync(models, ct),
            File.Exists(Path.Combine(CacheDir, "tags.json")) ? await File.ReadAllTextAsync(Path.Combine(CacheDir, "tags.json"), ct) : "{}",
            File.Exists(Path.Combine(CacheDir, "architectures.json")) ? await File.ReadAllTextAsync(Path.Combine(CacheDir, "architectures.json"), ct) : "{}",
            File.GetLastWriteTimeUtc(models));
    }

    public static OmdbCatalog Parse(string modelsJson, string tagsJson, string archJson, DateTime fetched)
    {
        var tags = new Dictionary<string, string>();
        using (var t = JsonDocument.Parse(tagsJson))
            foreach (var p in t.RootElement.EnumerateObject())
                tags[p.Name] = p.Value.TryGetProperty("name", out var n) ? n.GetString() ?? p.Name : p.Name;
        var arch = new Dictionary<string, (string Name, bool Video)>();
        using (var a = JsonDocument.Parse(archJson))
            foreach (var p in a.RootElement.EnumerateObject())
                arch[p.Name] = (Str(p.Value, "name") is { Length: > 0 } n ? n : p.Name, Str(p.Value, "input") == "video");

        var list = new List<OmdbModel>();
        using var doc = JsonDocument.Parse(modelsJson);
        foreach (var p in doc.RootElement.EnumerateObject())
        {
            var e = p.Value;
            var authors = e.TryGetProperty("author", out var au)
                ? au.ValueKind == JsonValueKind.Array ? au.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [au.GetString() ?? ""]
                : new List<string>();
            var archId = Str(e, "architecture");
            var (archName, video) = arch.TryGetValue(archId, out var ai) ? ai : (archId, false);
            var modelTags = Arr(e, "tags");
            var resources = new List<OmdbResource>();
            if (e.TryGetProperty("resources", out var rs) && rs.ValueKind == JsonValueKind.Array)
                foreach (var r in rs.EnumerateArray())
                    resources.Add(new OmdbResource
                    {
                        Platform = Str(r, "platform"),
                        Type = Str(r, "type"),
                        Size = r.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : 0,
                        Sha256 = Str(r, "sha256").ToLowerInvariant(),
                        Urls = Arr(r, "urls"),
                    });
            var m = new OmdbModel
            {
                Id = p.Name,
                Name = Str(e, "name") is { Length: > 0 } nm ? nm : p.Name,
                Authors = authors,
                License = Str(e, "license"),
                Tags = modelTags,
                Description = Str(e, "description"),
                Date = Str(e, "date"),
                Architecture = archId,
                ArchitectureName = archName,
                SizeTags = Arr(e, "size"),
                Scale = Int(e, "scale", 1),
                InputChannels = Int(e, "inputChannels", 3),
                OutputChannels = Int(e, "outputChannels", 3),
                VideoModel = video,
                Resources = resources,
                SearchText = string.Join(' ', new[] { p.Name, Str(e, "name"), string.Join(' ', authors), archName, Str(e, "description") }
                    .Concat(modelTags.Select(t => tags.GetValueOrDefault(t, t)))).ToLowerInvariant(),
            };
            list.Add(m);
        }
        return new OmdbCatalog { Models = list, Tags = tags, FetchedUtc = fetched };
    }

    static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static int Int(JsonElement e, string name, int fallback) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : fallback;

    static List<string> Arr(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : [];

    static readonly Regex GDriveFile = new(@"drive\.google\.com/(?:file/d/(?<id>[\w-]+)|(?:open|uc)\?(?:.*&)?id=(?<id>[\w-]+))", RegexOptions.Compiled);

    /// <summary>
    /// A URL the app can download without a browser, best first: OpenModelDB's own mirror, GitHub, Hugging Face,
    /// other direct file links, then Google Drive files. Mega, OneDrive, Mediafire, pCloud... return null.
    /// </summary>
    public static string? PickUrl(IEnumerable<string> urls)
    {
        int Rank(string u)
        {
            if (u.Contains("objectstorage.") && u.Contains("oraclecloud.com")) return 0;
            if (Regex.IsMatch(u, @"^https://github\.com/[^/]+/[^/]+/(releases/download|raw)/") || u.StartsWith("https://raw.githubusercontent.com/")) return 1;
            if (Regex.IsMatch(u, @"^https://huggingface\.co/.+/(resolve|blob)/")) return 2;
            if (Regex.IsMatch(u, @"^https://[^?#]+\.(pth|safetensors|pt|ckpt|zip)(\?.*)?$", RegexOptions.IgnoreCase)
                && !Regex.IsMatch(u, @"mega\.nz|mediafire|1drv|onedrive|pcloud|proton|icedrive|1fichier|dropbox|zippyshare")) return 3;
            if (GDriveFile.IsMatch(u)) return 4;
            return -1;
        }
        return urls.Select(u => (u, r: Rank(u))).Where(x => x.r >= 0).OrderBy(x => x.r).Select(x => x.u).FirstOrDefault();
    }

    /// <summary>Turns page links into file links (Google Drive, Hugging Face "blob").</summary>
    public static string DirectUrl(string url)
    {
        var g = GDriveFile.Match(url);
        if (g.Success) return $"https://drive.usercontent.google.com/download?id={g.Groups["id"].Value}&export=download&confirm=t";
        if (url.StartsWith("https://huggingface.co/")) return url.Replace("/blob/", "/resolve/");
        return url;
    }

    static readonly Regex OmdbPage = new(@"openmodeldb\.info/models/(?<id>[^/?#\s]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// A pasted link as a downloadable model: an openmodeldb.info model page (looked up in the catalog, refreshed once
    /// when the id is new), or a direct file link (GitHub, Hugging Face, Google Drive, any https file).
    /// </summary>
    public static async Task<OmdbModel> ResolveLinkAsync(string link, CancellationToken ct)
    {
        link = link.Trim();
        var page = OmdbPage.Match(link);
        if (page.Success)
        {
            var id = Uri.UnescapeDataString(page.Groups["id"].Value);
            var model = (await LoadAsync(false, ct)).Models.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
                        ?? (await LoadAsync(true, ct)).Models.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
            return model ?? throw new InvalidOperationException($"\"{id}\" is not in the OpenModelDB catalog.");
        }
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            throw new InvalidOperationException("Paste an openmodeldb.info model page or a direct https link to a .pth / .safetensors file.");
        if (Regex.IsMatch(uri.Host, @"mega\.nz|mediafire|1drv|onedrive|pcloud|proton|icedrive|1fichier", RegexOptions.IgnoreCase))
            throw new InvalidOperationException($"{uri.Host} needs a browser. Download the file there, then add it with Add files….");
        var stem = Path.GetFileNameWithoutExtension(uri.AbsolutePath);
        var ext = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
        if (GDriveFile.IsMatch(link) || stem.Length == 0) stem = "model-" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(link)))[..8].ToLowerInvariant();
        stem = new string(stem.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray());
        return new OmdbModel
        {
            Id = stem, Name = stem, LinkUrl = link,
            Resources = [new OmdbResource { Platform = "pytorch", Type = ext is ".safetensors" ? "safetensors" : ext is ".pt" ? "pt" : "pth", Urls = [link] }],
        };
    }

    /// <summary>
    /// Downloads a model into the Models folder, checks its SHA-256, unpacks it when it came as a .zip, and has
    /// spandrel inspect it. Returns the model's file name.
    /// </summary>
    public static async Task<string> DownloadAsync(OmdbModel model, IProgress<(long Done, long Total)>? progress, CancellationToken ct)
    {
        if (model.Unsupported is { } why) throw new NotSupportedException($"{model.Name}: {why}.");
        var url = model.DownloadUrl ?? throw new InvalidOperationException(
            $"{model.Name} is only on a site that needs a browser ({model.ManualUrl}). Download it there and add the file in the Models tab.");
        var res = model.PyTorch!;
        var target = Path.Combine(AppPaths.Models, model.FileName);
        var tmp = Path.Combine(AppPaths.Ensure(Path.Combine(AppPaths.DefaultTemp, "downloads")), model.Id + "-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            using (var resp = await GitHubClient.Http.GetAsync(DirectUrl(url), HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                if (resp.Content.Headers.ContentType?.MediaType is "text/html")
                    throw new InvalidOperationException($"The download link returned a web page instead of the file (Google Drive quota or a removed file?). Try {model.WebPage}");
                long total = resp.Content.Headers.ContentLength ?? res.Size;
                // Google Drive and similar links have no extension; the server's file name says .pth or .safetensors.
                var served = resp.Content.Headers.ContentDisposition?.FileNameStar ?? resp.Content.Headers.ContentDisposition?.FileName;
                if (model.LinkUrl is not null && served is not null
                    && ModelLibrary.Extensions.Contains(Path.GetExtension(served.Trim('"')).ToLowerInvariant()))
                    target = Path.ChangeExtension(target, Path.GetExtension(served.Trim('"')).ToLowerInvariant());
                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                await using var dst = File.Create(tmp);
                var buf = new byte[1 << 20];
                long done = 0;
                int n;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    done += n;
                    progress?.Report((done, total));
                }
            }

            var file = tmp;
            if (IsPlainZip(tmp))
                file = await ExtractModelAsync(tmp, model, res, ct) ?? throw new InvalidOperationException("The downloaded .zip contains no .pth / .safetensors file.");
            else if (IsOtherArchive(tmp))
                throw new InvalidOperationException($"The download is a 7z/RAR archive. Unpack it yourself ({model.WebPage}) and add the model file in the Models tab.");

            if (res.Sha256.Length == 64)
            {
                // For a zipped model the catalog may list the hash of the zip or of the file inside.
                var hash = await HashAsync(tmp, ct);
                if (hash != res.Sha256 && file != tmp) hash = await HashAsync(file, ct);
                if (hash != res.Sha256)
                    throw new InvalidOperationException($"Checksum mismatch for {model.Name} (expected {res.Sha256[..12]}..., got {hash[..12]}...). The file was not saved.");
            }

            var ext = Path.GetExtension(file).ToLowerInvariant();
            if (ModelLibrary.Extensions.Contains(ext) && ext != Path.GetExtension(target)) target = Path.ChangeExtension(target, ext);
            File.Move(file, target, true);
            var name = Path.GetFileName(target);
            if (model.LinkUrl is null) ModelLibrary.SetSource(name, new ModelSource
            {
                Id = model.Id, Name = model.Name, Author = model.Author, License = model.License,
                Description = model.Description, Tags = model.Tags,
            });
            await ModelLibrary.InspectAsync(name, ct);
            return name;
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
            try { if (Directory.Exists(tmp + ".x")) Directory.Delete(tmp + ".x", true); } catch { }
        }
    }

    static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
    }

    /// <summary>A zip that is not itself a PyTorch checkpoint (those are zips with a data.pkl inside).</summary>
    static bool IsPlainZip(string path)
    {
        try
        {
            using var z = ZipFile.OpenRead(path);
            return !z.Entries.Any(e => e.FullName.EndsWith("data.pkl", StringComparison.Ordinal));
        }
        catch (InvalidDataException) { return false; }
    }

    static bool IsOtherArchive(string path)
    {
        var head = new byte[6];
        using (var fs = File.OpenRead(path)) _ = fs.Read(head);
        return head is [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, ..] || head is [0x52, 0x61, 0x72, 0x21, ..];
    }

    /// <summary>
    /// Some entries point at a zip with several models (a whole release). The right one is the file with the listed
    /// hash, else the listed size, else the one whose name is closest to the model's id.
    /// </summary>
    static async Task<string?> ExtractModelAsync(string zip, OmdbModel model, OmdbResource res, CancellationToken ct)
    {
        var dir = zip + ".x";
        ZipFile.ExtractToDirectory(zip, dir, true);
        var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains("__MACOSX") && ModelLibrary.IsModelFile(f)).ToList();
        if (files.Count <= 1) return files.FirstOrDefault();
        if (res.Sha256.Length == 64)
            foreach (var f in files)
                if (await HashAsync(f, ct) == res.Sha256) return f;
        var bySize = files.Where(f => new FileInfo(f).Length == res.Size).ToList();
        if (bySize.Count == 1) return bySize[0];
        static string Norm(string x) => new(x.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        var id = Norm(model.Id);
        return (bySize.Count > 0 ? bySize : files)
            .OrderByDescending(f => Norm(Path.GetFileNameWithoutExtension(f)) == id ? 1 : 0)
            .ThenBy(f => Math.Abs(Norm(Path.GetFileNameWithoutExtension(f)).Length - id.Length))
            .First();
    }
}
