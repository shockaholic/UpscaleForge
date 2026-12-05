using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace UpscaleForge.Core.Hardware;

/// <summary>
/// The machine's processor, GPU and the memory the AI models can use.
/// <list type="bullet">
/// <item>macOS: Apple chip and unified memory (sysctlbyname); PyTorch runs on MPS.</item>
/// <item>Windows: CPU name, system RAM and the NVIDIA GPU (nvidia-smi); PyTorch runs on CUDA. Without an NVIDIA GPU
/// the ncnn engines still use any Vulkan GPU, and PyTorch runs on the CPU.</item>
/// </list>
/// </summary>
public static class SystemHardware
{
    public static bool IsMac => OperatingSystem.IsMacOS();
    public static bool IsWindows => OperatingSystem.IsWindows();

    // ------------------------------------------------------------------ macOS

    [DllImport("libc", EntryPoint = "sysctlbyname")]
    static extern int SysctlByName(string name, byte[]? oldp, ref nint oldlenp, IntPtr newp, nint newlen);

    static byte[]? Sysctl(string name)
    {
        if (!IsMac) return null;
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

    // ------------------------------------------------------------------ Windows

    static string? WindowsCpuName()
    {
        if (!IsWindows) return null;
        try
        {
#pragma warning disable CA1416
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return (key?.GetValue("ProcessorNameString") as string)?.Trim();
#pragma warning restore CA1416
        }
        catch { return null; }
    }

    /// <summary>NVIDIA GPU name and memory from nvidia-smi (installed with the driver), or null.</summary>
    static (string Name, long Bytes)? QueryNvidia()
    {
        if (!IsWindows && !OperatingSystem.IsLinux()) return null;
        if (Environment.GetEnvironmentVariable("UPSCALEFORGE_NO_CUDA") == "1") return null;
        try
        {
            var psi = new ProcessStartInfo("nvidia-smi", "--query-gpu=name,memory.total --format=csv,noheader,nounits")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(10_000) || p.ExitCode != 0) return null;
            return ParseNvidiaSmi(output);
        }
        catch { return null; }
    }

    /// <summary>
    /// "name, MiB" lines from nvidia-smi: the largest GPU when there are several (what PyTorch's cuda:0 usually is).
    /// A GPU that shares system memory (GB10 / DGX Spark on Linux) may report "[N/A]": it is kept with 0 bytes.
    /// The RTX Spark on Windows on Arm reports its 8 GB carve-out instead, and lists the NVIDIA NPU as a second device
    /// ("NVIDIA NPU, [N/A]"): NPUs are skipped, PyTorch cannot run on them.
    /// </summary>
    public static (string Name, long Bytes)? ParseNvidiaSmi(string output)
    {
        var best = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split(','))
            .Where(f => f.Length >= 2 && f[0].Trim().Length > 0)
            .Where(f => !Regex.IsMatch(f[0], @"\bNPU\b"))
            .Select(f => (Name: f[0].Trim(), Bytes: long.TryParse(f[1].Trim(), out var mib) ? mib * 1024 * 1024 : 0))
            .OrderByDescending(g => g.Bytes)
            .FirstOrDefault();
        return best.Name is null ? null : best;
    }

    static readonly (string Name, long Bytes)? Nvidia = QueryNvidia();

    /// <summary>True on an ARM64 CPU (Apple Silicon, or Windows on Arm such as an RTX Spark / Snapdragon PC).</summary>
    public static bool IsArm64 => RuntimeInformation.OSArchitecture == Architecture.Arm64;

    /// <summary>
    /// An NVIDIA GPU that shares the system's memory (RTX Spark / GB10 on Windows on Arm): like a Mac, the AI models can
    /// use most of system RAM, so the budget is system memory rather than VRAM / 0.7.
    /// </summary>
    public static bool UnifiedNvidia => Nvidia is { } n && IsUnifiedNvidia(n.Bytes, IsArm64, IsWindows, MemoryBytes);

    /// <summary>
    /// No memory.total ("[N/A]"), or an ARM64 CPU and either Windows (Windows on Arm has no discrete NVIDIA GPUs; the
    /// RTX Spark reports an 8 GB carve-out of its 128 GB) or about as much memory as the system (Linux GB10).
    /// </summary>
    public static bool IsUnifiedNvidia(long gpuBytes, bool arm64, bool windows, long systemBytes) =>
        gpuBytes == 0 || (arm64 && (windows || gpuBytes >= systemBytes * 0.8));

    // ------------------------------------------------------------------ common

    public static string Chip { get; } =
        Sysctl("machdep.cpu.brand_string") is { } b ? Encoding.UTF8.GetString(b).TrimEnd('\0').Trim()
        : WindowsCpuName() ?? RuntimeInformation.OSArchitecture.ToString();

    /// <summary>System memory (unified memory on a Mac).</summary>
    public static long MemoryBytes { get; } =
        Sysctl("hw.memsize") is { Length: 8 } b ? BitConverter.ToInt64(b) : GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

    public static int SystemMemoryGB => (int)Math.Round(MemoryBytes / (1024.0 * 1024 * 1024));

    /// <summary>True when PyTorch can use an NVIDIA GPU (Windows / Linux).</summary>
    public static bool HasCuda => Nvidia is not null;

    public static string? GpuName => IsMac ? "Apple GPU" : Nvidia?.Name;

    /// <summary>Dedicated GPU memory in GB (NVIDIA), 0 elsewhere (also on a unified-memory NVIDIA GPU).</summary>
    public static int VramGB => Nvidia is { } n && !UnifiedNvidia ? (int)Math.Round(n.Bytes / (1024.0 * 1024 * 1024)) : 0;

    /// <summary>The PyTorch device the workers use: mps, cuda or cpu.</summary>
    public static string TorchDevice => IsMac ? "mps" : HasCuda ? "cuda" : "cpu";

    /// <summary>Short label of the PyTorch device for logs and menus.</summary>
    public static string TorchDeviceLabel => TorchDevice switch
    {
        "mps" => "Apple GPU (PyTorch MPS)",
        "cuda" => $"{ShortGpuName} (CUDA)",
        _ => "CPU (no NVIDIA GPU)",
    };

    /// <summary>"RTX 5090" from "NVIDIA GeForce RTX 5090", for narrow menus.</summary>
    public static string ShortGpuName => (GpuName ?? "GPU").Replace("NVIDIA ", "").Replace("GeForce ", "");

    /// <summary>Label of the GPU the ncnn (Vulkan) engines pick by default (the first discrete GPU).</summary>
    public static string VulkanLabel => IsMac ? "Auto (Apple GPU via Metal)" : HasCuda ? $"Auto ({ShortGpuName}, Vulkan)" : "Auto (default Vulkan GPU)";

    /// <summary>
    /// The memory budget every preset, tile size and diffusion threshold is measured in, as "unified-memory GB".
    /// The thresholds were set on Macs, where about 70% of unified memory is available to the GPU. A dedicated NVIDIA
    /// card can use nearly all of its memory, so its VRAM counts as VRAM / 0.7 (a 32 GB card ~ a 46 GB Mac, 24 GB ~ 34).
    /// An NVIDIA GPU that shares system memory (RTX Spark) counts like a Mac: its system memory.
    /// Without a CUDA GPU on Windows the models run on the CPU from system RAM.
    /// UPSCALEFORGE_MEMORY_GB overrides it, to test what smaller or bigger machines are offered.
    /// </summary>
    public static int MemoryGB { get; } =
        int.TryParse(Environment.GetEnvironmentVariable("UPSCALEFORGE_MEMORY_GB"), out var gb) && gb > 0 ? gb
        : IsMac || UnifiedNvidia ? SystemMemoryGB
        : HasCuda ? (int)Math.Round(VramGB / 0.7)
        : SystemMemoryGB;

    public static string Summary =>
        IsMac ? $"{Chip}, {MemoryGB} GB unified memory"
        : UnifiedNvidia ? $"{Chip}, {GpuName}, {SystemMemoryGB} GB unified memory (Windows on Arm, PyTorch on CUDA)"
        : HasCuda ? $"{Chip}, {SystemMemoryGB} GB RAM, {GpuName} {VramGB} GB (memory budget {MemoryGB} GB)"
        : $"{Chip}, {SystemMemoryGB} GB RAM, no NVIDIA GPU (PyTorch runs on the CPU)";

    /// <summary>"this Mac" / "this PC" for user-facing text.</summary>
    public static string MachineNoun => IsMac ? "this Mac" : "this PC";
}
