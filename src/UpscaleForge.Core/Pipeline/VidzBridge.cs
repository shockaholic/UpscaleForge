using UpscaleForge.Core.Processes;

namespace UpscaleForge.Core.Pipeline;

/// <summary>Hands a finished master to Vidz (github.com/shockaholic/Vidz) for the x265 / AV1 encode.</summary>
public static class VidzBridge
{
    static readonly string[] Candidates =
    [
        "/Applications/Vidz.app",
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications", "Vidz.app"),
    ];

    public static string? FindVidz() => Candidates.FirstOrDefault(Directory.Exists);

    public static bool IsInstalled => FindVidz() is not null;

    /// <summary>
    /// Starts Vidz with the file as its first argument (Vidz opens args[0] as the project source).
    /// -n starts a new instance, because a running Vidz ignores arguments passed by "open".
    /// </summary>
    public static async Task<string?> SendAsync(string file)
    {
        var app = FindVidz();
        if (app is null) return "Vidz.app was not found in /Applications or ~/Applications.";
        var r = await ProcessRunner.CaptureAsync(new()
        {
            FileName = "/usr/bin/open",
            Args = ["-n", "-a", app, "--args", file],
        }, CancellationToken.None, 30_000);
        return r.Success ? null : r.Output.Trim();
    }
}
