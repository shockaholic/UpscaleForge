using System.Diagnostics;
using System.Text;

namespace UpscaleForge.Core.Processes;

public sealed class ProcessSpec
{
    public required string FileName { get; init; }
    /// <summary>Arguments passed as an argv list (no shell quoting involved).</summary>
    public List<string> Args { get; init; } = [];
    public string? WorkingDirectory { get; init; }
    public Dictionary<string, string> Environment { get; init; } = new();

    public string CommandLine => string.Join(' ', new[] { FileName }.Concat(Args).Select(Quote));

    static string Quote(string a) =>
        a.Length > 0 && a.All(c => char.IsLetterOrDigit(c) || "-_./:=,+@%".Contains(c)) ? a : "'" + a.Replace("'", "'\\''") + "'";

    public override string ToString() => CommandLine;
}

public sealed class ProcessResult
{
    public int ExitCode { get; init; }
    public string Output { get; init; } = "";
    public bool Success => ExitCode == 0;
}

/// <summary>Runs tools without a shell. Progress output that uses carriage returns is split into lines.</summary>
public static class ProcessRunner
{
    static Process Create(ProcessSpec spec, bool redirectIn, bool binaryOut)
    {
        var psi = new ProcessStartInfo(spec.FileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = redirectIn,
            WorkingDirectory = spec.WorkingDirectory ?? Path.GetDirectoryName(spec.FileName) ?? "",
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (!binaryOut) psi.StandardOutputEncoding = Encoding.UTF8;
        foreach (var a in spec.Args) psi.ArgumentList.Add(a);
        foreach (var (k, v) in spec.Environment) psi.Environment[k] = v;
        return new Process { StartInfo = psi, EnableRaisingEvents = true };
    }

    /// <summary>Runs a process and returns its stdout + stderr text. For short commands (probe, version).</summary>
    public static async Task<ProcessResult> CaptureAsync(ProcessSpec spec, CancellationToken ct = default, int timeoutMs = 120_000)
    {
        using var p = Create(spec, false, false);
        p.Start();
        var outTask = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errTask = p.StandardError.ReadToEndAsync(CancellationToken.None);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { Kill(p); throw; }
        var output = await outTask + await errTask;
        return new ProcessResult { ExitCode = p.ExitCode, Output = output };
    }

    /// <summary>Runs a long process streaming every stderr/stdout line to <paramref name="onLine"/>.</summary>
    public static async Task<int> RunAsync(ProcessSpec spec, Action<string> onLine, CancellationToken ct)
    {
        using var p = Create(spec, false, false);
        p.Start();
        using var reg = ct.Register(() => Kill(p));
        var a = PumpLines(p.StandardError.BaseStream, onLine);
        var b = PumpLines(p.StandardOutput.BaseStream, onLine);
        await p.WaitForExitAsync(CancellationToken.None);
        await Task.WhenAll(a, b);
        ct.ThrowIfCancellationRequested();
        return p.ExitCode;
    }

    /// <summary>
    /// Starts a process whose stdout is binary data read by the caller (raw video frames).
    /// stderr lines go to <paramref name="onLine"/>. The caller disposes the process.
    /// </summary>
    public static (Process process, Task stderr) StartBinaryReader(ProcessSpec spec, Action<string> onLine)
    {
        var p = Create(spec, false, true);
        p.Start();
        return (p, PumpLines(p.StandardError.BaseStream, onLine));
    }

    /// <summary>Like <see cref="StartBinaryReader"/> but stdin is redirected too (the caller writes binary data to it).</summary>
    public static (Process process, Task stderr) StartPiped(ProcessSpec spec, Action<string> onLine)
    {
        var p = Create(spec, true, true);
        p.Start();
        return (p, PumpLines(p.StandardError.BaseStream, onLine));
    }

    static async Task PumpLines(Stream stream, Action<string> onLine)
    {
        var decoder = Encoding.UTF8.GetDecoder();
        var bytes = new byte[8192];
        var chars = new char[8192];
        var sb = new StringBuilder();
        int n;
        try
        {
            while ((n = await stream.ReadAsync(bytes)) > 0)
            {
                int c = decoder.GetChars(bytes, 0, n, chars, 0);
                for (int i = 0; i < c; i++)
                {
                    char ch = chars[i];
                    if (ch == '\r' || ch == '\n')
                    {
                        if (sb.Length > 0) { Emit(onLine, sb.ToString()); sb.Clear(); }
                    }
                    else sb.Append(ch);
                }
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        if (sb.Length > 0) Emit(onLine, sb.ToString());
    }

    static void Emit(Action<string> onLine, string line)
    {
        try { onLine(line); } catch { }
    }

    public static void Kill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
    }
}
