using System.Reflection;

namespace UpscaleForge.Core;

/// <summary>The running app's version, for the title bar, the Tools and Settings tabs and the logs.</summary>
public static class AppVersion
{
    /// <summary>"0.17.2"</summary>
    public static string Short { get; } = (Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0, 0)).ToString(3);

    /// <summary>"0.17.2 (build 309c58d)": the version and the Git commit it was built from.</summary>
    public static string Full { get; } = Short + Build(
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    public static string Build(string? informational)
    {
        var plus = informational?.IndexOf('+') ?? -1;
        return plus >= 0 && informational!.Length >= plus + 8 ? $" (build {informational.Substring(plus + 1, 7)})" : "";
    }
}
