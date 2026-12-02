using System.Runtime.InteropServices;
using System.Text;

namespace UpscaleForge.Core.Hardware;

/// <summary>Chip name and unified memory size, read with sysctlbyname.</summary>
public static class MacHardware
{
    [DllImport("libc", EntryPoint = "sysctlbyname")]
    static extern int SysctlByName(string name, byte[]? oldp, ref nint oldlenp, IntPtr newp, nint newlen);

    static byte[]? Read(string name)
    {
        try
        {
            nint len = 0;
            if (SysctlByName(name, null, ref len, IntPtr.Zero, 0) != 0 || len <= 0) return null;
            var buf = new byte[len];
            if (SysctlByName(name, buf, ref len, IntPtr.Zero, 0) != 0) return null;
            return buf[..(int)len];
        }
        catch { return null; }
    }

    public static string Chip { get; } =
        Read("machdep.cpu.brand_string") is { } b ? Encoding.UTF8.GetString(b).TrimEnd('\0').Trim() : RuntimeInformation.OSArchitecture.ToString();

    public static long MemoryBytes { get; } =
        Read("hw.memsize") is { Length: 8 } b ? BitConverter.ToInt64(b) : 0;

    /// <summary>Unified memory in GB. UPSCALEFORGE_MEMORY_GB overrides it, to test what smaller or bigger Macs are offered.</summary>
    public static int MemoryGB { get; } =
        int.TryParse(Environment.GetEnvironmentVariable("UPSCALEFORGE_MEMORY_GB"), out var gb) && gb > 0
            ? gb : (int)Math.Round(MemoryBytes / (1024.0 * 1024 * 1024));

    public static string Summary => $"{Chip}, {MemoryGB} GB unified memory";
}
