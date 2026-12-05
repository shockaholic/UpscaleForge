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

    /// <summary>
    /// Directory.Move that rides out Windows' transient "access denied": antivirus scanners (Defender) and the indexer
    /// hold freshly written files open for a while, which a 4 GB PyTorch install has thousands of. Retries for about a
    /// minute, then copies and deletes instead.
    /// </summary>
    public static void MoveDirectory(string source, string target)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { Directory.Move(source, target); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && OperatingSystem.IsWindows())
            {
                if (attempt >= 30) break;
                Thread.Sleep(2000);
            }
        }
        CopyDirectory(source, target);
        try { Directory.Delete(source, true); } catch { }
    }

    static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, dir)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)), true);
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
