using System.Text.Json;
using System.Text.Json.Serialization;

namespace UpscaleForge.Core;

/// <summary>
/// Data folders. The app runs from a signed .app bundle, which must not be written to, so everything
/// goes to ~/Library/Application Support/UpscaleForge. UPSCALEFORGE_ROOT overrides it (test harness, CI).
/// </summary>
public static class AppPaths
{
    public static string Root { get; } =
        (Environment.GetEnvironmentVariable("UPSCALEFORGE_ROOT") is { Length: > 0 } r ? r
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "UpscaleForge"))
        .TrimEnd(Path.DirectorySeparatorChar);

    public static string Tools => Ensure(Path.Combine(Root, "Tools"));
    public static string Settings => Ensure(Path.Combine(Root, "Settings"));
    public static string Logs => Ensure(Path.Combine(Root, "Logs"));
    public static string DefaultTemp => Ensure(Path.Combine(Root, "Temp"));
    /// <summary>PyTorch models (.pth / .safetensors) for the spandrel engine.</summary>
    public static string Models => Ensure(Path.Combine(Root, "Models"));

    public static string Ensure(string dir)
    {
        Directory.CreateDirectory(dir);
        return dir;
    }
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static T? Load<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options); }
        catch { return null; }
    }

    public static void Save<T>(string path, T value)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Options));
        File.Move(tmp, path, true);
    }

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    /// <summary>Copies every public read/write property (shallow). Keeps object identity for bound settings.</summary>
    public static void CopyInto<T>(T from, T to) where T : class
    {
        foreach (var p in typeof(T).GetProperties().Where(p => p.CanRead && p.CanWrite && p.GetIndexParameters().Length == 0))
            p.SetValue(to, p.GetValue(from));
    }

    public static T Clone<T>(T value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Options), Options)!;
}
