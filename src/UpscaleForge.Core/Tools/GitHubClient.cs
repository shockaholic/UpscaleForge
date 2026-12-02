using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UpscaleForge.Core.Tools;

public sealed class GitHubRelease
{
    [JsonPropertyName("tag_name")] public string TagName { get; set; } = "";
    [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
    [JsonPropertyName("draft")] public bool Draft { get; set; }
    [JsonPropertyName("published_at")] public DateTimeOffset? PublishedAt { get; set; }
    [JsonPropertyName("html_url")] public string HtmlUrl { get; set; } = "";
    [JsonPropertyName("assets")] public List<GitHubAsset> Assets { get; set; } = [];
}

public sealed class GitHubAsset
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("browser_download_url")] public string Url { get; set; } = "";
}

public sealed class GitHubClient
{
    public static readonly HttpClient Http = CreateHttp();

    static HttpClient CreateHttp()
    {
        var h = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        { Timeout = TimeSpan.FromMinutes(30) };
        h.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("UpscaleForge", "1.0"));
        return h;
    }

    readonly string _token;
    public GitHubClient(string token) => _token = token?.Trim() ?? "";

    public async Task<List<GitHubRelease>> GetReleasesAsync(string repo, int count, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/releases?per_page={count}");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        if (_token.Length > 0) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        using var res = await Http.SendAsync(req, ct);
        if ((int)res.StatusCode == 403 || (int)res.StatusCode == 429)
            throw new InvalidOperationException(
                "GitHub API rate limit reached (60 checks/hour without a token). Add a GitHub token in Settings or try again later.");
        res.EnsureSuccessStatusCode();
        await using var s = await res.Content.ReadAsStreamAsync(ct);
        return await JsonSerializer.DeserializeAsync<List<GitHubRelease>>(s, cancellationToken: ct) ?? [];
    }

    public async Task<GitHubRelease> GetReleaseByTagAsync(string repo, string tag, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/releases/tags/{tag}");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        if (_token.Length > 0) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        using var res = await Http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        await using var s = await res.Content.ReadAsStreamAsync(ct);
        return await JsonSerializer.DeserializeAsync<GitHubRelease>(s, cancellationToken: ct)
            ?? throw new InvalidOperationException($"Release {tag} of {repo} not found.");
    }

    /// <summary>Token from Settings, else GITHUB_TOKEN / GH_TOKEN (CI runners share IPs and hit the anonymous limit).</summary>
    public static string TokenFrom(AppSettings settings) =>
        settings.GitHubToken is { Length: > 0 } t ? t
            : Environment.GetEnvironmentVariable("GITHUB_TOKEN") ?? Environment.GetEnvironmentVariable("GH_TOKEN") ?? "";
}
