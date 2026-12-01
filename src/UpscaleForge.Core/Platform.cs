namespace UpscaleForge.Core;

public static class Platform
{
    /// <summary>Marks a downloaded tool executable (zip extraction can drop the Unix execute bit).</summary>
    public static void MakeExecutable(string file)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(file)) return;
        try
        {
            File.SetUnixFileMode(file, File.GetUnixFileMode(file)
                | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }
        catch { }
    }

    /// <summary>Sets the execute bit on every Mach-O / script file under a tool folder.</summary>
    public static void MakeFolderExecutable(string dir)
    {
        if (OperatingSystem.IsWindows() || !Directory.Exists(dir)) return;
        Span<byte> head = stackalloc byte[4];
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            try
            {
                using var s = File.OpenRead(f);
                if (s.Read(head) < 4) continue;
                uint magic = BitConverter.ToUInt32(head);
                bool macho = magic is 0xFEEDFACF or 0xCFFAEDFE or 0xCAFEBABE or 0xBEBAFECA;
                bool script = head[0] == (byte)'#' && head[1] == (byte)'!';
                if (macho || script) MakeExecutable(f);
            }
            catch { }
        }
    }
}
