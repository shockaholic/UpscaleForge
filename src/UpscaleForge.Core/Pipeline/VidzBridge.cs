using UpscaleForge.Core.Processes;

namespace UpscaleForge.Core.Pipeline;

/// <summary>Hands a finished master to Vidz (github.com/shockaholic/Vidz) for the x265 / AV1 encode.</summary>
public static class VidzBridge
{
    /// <summary>Settings → Vidz; tried before the usual places.</summary>
    public static string CustomPath { get; set; } = "";

    static IEnumerable<string> Candidates()
    {
        if (!string.IsNullOrWhiteSpace(CustomPath)) yield return CustomPath.Trim().Trim('"');
        if (OperatingSystem.IsWindows())
        {
            // Vidz is a portable folder: next to UpscaleForge's folder, or the usual install places.
            var here = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            if (Path.GetDirectoryName(here) is { } parent) yield return Path.Combine(parent, "Vidz", "Vidz.exe");
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Vidz", "Vidz.exe");
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Vidz", "Vidz.exe");
            yield return @"C:\Vidz\Vidz.exe";
        }
        else
        {
            yield return "/Applications/Vidz.app";
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications", "Vidz.app");
        }
    }

    public static string? FindVidz() => Candidates().FirstOrDefault(p =>
        OperatingSystem.IsWindows() ? File.Exists(p) : Directory.Exists(p));

    public static bool IsInstalled => FindVidz() is not null;

    public static string NotFoundMessage => OperatingSystem.IsWindows()
        ? "Vidz.exe was not found: set its path in Settings."
        : "Vidz.app was not found in /Applications or ~/Applications (or set its path in Settings).";

    /// <summary>
    /// Starts Vidz with the file as its first argument (Vidz opens args[0] as the project source).
    /// On macOS, -n starts a new instance, because a running Vidz ignores arguments passed by "open".
    /// </summary>
    public static async Task<string?> SendAsync(string file)
    {
        var app = FindVidz();
        if (app is null) return NotFoundMessage;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(app) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(app) };
                psi.ArgumentList.Add(file);
                System.Diagnostics.Process.Start(psi);
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }
        var r = await ProcessRunner.CaptureAsync(new()
        {
            FileName = "/usr/bin/open",
            Args = ["-n", "-a", app, "--args", file],
        }, CancellationToken.None, 30_000);
        return r.Success ? null : r.Output.Trim();
    }
}
