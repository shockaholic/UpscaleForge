using UpscaleForge.Core.Engines;
using UpscaleForge.Core.Pipeline;

namespace UpscaleForge.Core;

public sealed class AppSettings
{
    /// <summary>Optional GitHub token. Anonymous API calls are limited to 60 per hour.</summary>
    public string GitHubToken { get; set; } = "";

    /// <summary>Working folder for video chunks (frames, segments, resume state). Empty = Application Support/UpscaleForge/Temp.</summary>
    public string TempDirectory { get; set; } = "";

    /// <summary>Vidz.app / Vidz.exe for "Send to Vidz". Empty = look in the usual places.</summary>
    public string VidzPath { get; set; } = "";

    /// <summary>Where results go. Empty = next to the source file.</summary>
    public string DefaultOutputDirectory { get; set; } = "";

    /// <summary>Check for tool updates when the app starts (cached for 6 hours).</summary>
    public bool CheckToolUpdatesOnStart { get; set; } = true;

    /// <summary>Last used engine and output settings, restored at start-up.</summary>
    public EngineSettings Engine { get; set; } = new();
    public OutputSettings Output { get; set; } = new();
    public InterpolationSettings Interpolation { get; set; } = new();

    /// <summary>Start the saved queue automatically when the app opens (after a quit or crash).</summary>
    public bool ResumeQueueOnStart { get; set; }

    /// <summary>Name of the last applied preset (shown on the Upscale tab).</summary>
    public string Preset { get; set; } = "";

    public string ResolveTemp() =>
        string.IsNullOrWhiteSpace(TempDirectory) ? AppPaths.DefaultTemp : AppPaths.Ensure(TempDirectory);

    static string FilePath => Path.Combine(AppPaths.Settings, "settings.json");

    public static AppSettings Load() => Json.Load<AppSettings>(FilePath) ?? new AppSettings();

    public void Save() => Json.Save(FilePath, this);
}
