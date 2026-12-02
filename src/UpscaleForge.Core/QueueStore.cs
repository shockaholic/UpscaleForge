namespace UpscaleForge.Core;

/// <summary>One file of the batch queue as saved between sessions.</summary>
public sealed class QueueEntry
{
    public string Path { get; set; } = "";
    /// <summary>Waiting, Running, Done, Stopped or Failed.</summary>
    public string State { get; set; } = "Waiting";
    public string OutputPath { get; set; } = "";
    public string Stage { get; set; } = "";
}

/// <summary>
/// The batch queue survives quitting or a crash: Settings/queue.json is rewritten after every change. A video that was
/// running comes back as stopped, and starting it again resumes from its last finished chunk.
/// </summary>
public static class QueueStore
{
    static string FilePath => Path.Combine(AppPaths.Settings, "queue.json");
    static readonly object Gate = new();

    public static List<QueueEntry> Load(string? file = null)
    {
        var list = Json.Load<List<QueueEntry>>(file ?? FilePath) ?? [];
        foreach (var e in list.Where(e => e.State == "Running"))
        {
            e.State = "Stopped";
            e.Stage = "Interrupted when the app quit; Start resumes it";
        }
        return list.Where(e => File.Exists(e.Path)).ToList();
    }

    public static void Save(IEnumerable<QueueEntry> entries, string? file = null)
    {
        var list = entries.ToList();
        lock (Gate)
        {
            try { Json.Save(file ?? FilePath, list); } catch { }
        }
    }
}
