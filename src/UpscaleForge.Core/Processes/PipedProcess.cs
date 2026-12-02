using System.Diagnostics;

namespace UpscaleForge.Core.Processes;

/// <summary>
/// A process in a binary pipe chain (FFmpeg decoder -> PyTorch worker -> FFmpeg encoder). Keeps the last stderr lines
/// for error messages and is killed when disposed, so a failed or stopped chain leaves nothing running.
/// </summary>
public sealed class PipedProcess : IDisposable
{
    readonly Process _p;
    readonly Task _stderr;
    readonly Queue<string> _tail = new();

    public string Name { get; }
    public ProcessSpec Spec { get; }
    public Stream Stdout => _p.StandardOutput.BaseStream;
    public Stream Stdin => _p.StandardInput.BaseStream;

    PipedProcess(ProcessSpec spec, string name, bool stdin, Action<string>? onLine)
    {
        Spec = spec;
        Name = name;
        void Line(string l)
        {
            lock (_tail) { _tail.Enqueue(l); if (_tail.Count > 30) _tail.Dequeue(); }
            onLine?.Invoke(l);
        }
        (_p, _stderr) = stdin ? ProcessRunner.StartPiped(spec, Line) : ProcessRunner.StartBinaryReader(spec, Line);
    }

    public static PipedProcess Start(ProcessSpec spec, string name, bool stdin = true, Action<string>? onLine = null) =>
        new(spec, name, stdin, onLine);

    public string Tail
    {
        get { lock (_tail) return string.Join('\n', _tail); }
    }

    public void CloseStdin()
    {
        try { _p.StandardInput.Close(); } catch { }
    }

    /// <summary>Waits for exit and throws with the stderr tail when the exit code is not 0.</summary>
    public async Task WaitAsync(Action<string>? log = null)
    {
        await _p.WaitForExitAsync(CancellationToken.None);
        await _stderr;
        if (_p.ExitCode != 0)
        {
            log?.Invoke($"{Name} failed (exit code {_p.ExitCode}): {Spec.CommandLine}\n{Tail}");
            var last = Tail.Split('\n').LastOrDefault(l => l.StartsWith("ERROR ")) is { } e ? e[6..] : Tail.Split('\n').LastOrDefault();
            throw new InvalidOperationException($"{Name} failed (exit code {_p.ExitCode}). {last}");
        }
    }

    public bool HasExited => _p.HasExited;
    public void Kill() => ProcessRunner.Kill(_p);

    /// <summary>Copies one process's stdout into another's stdin and closes that stdin at the end.</summary>
    public static async Task PumpAsync(PipedProcess from, PipedProcess to, CancellationToken ct)
    {
        try { await from.Stdout.CopyToAsync(to.Stdin, 1 << 20, ct); }
        catch (IOException) { }      // the reader died; its own exit code says why
        finally { to.CloseStdin(); }
    }

    public void Dispose()
    {
        Kill();
        _p.Dispose();
    }
}
