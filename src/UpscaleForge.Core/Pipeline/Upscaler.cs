using UpscaleForge.Core.Engines;
using UpscaleForge.Core.Media;
using UpscaleForge.Core.Processes;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.Core.Pipeline;

public sealed record JobProgress(double Fraction, string Stage);

/// <summary>Everything one file's job needs. Settings are copies, so changing the panel mid-job has no effect.</summary>
public sealed class UpscaleContext
{
    public required EngineSettings Engine { get; init; }
    public required OutputSettings Output { get; init; }
    /// <summary>Frame interpolation for videos; null or disabled = none.</summary>
    public InterpolationSettings? Interpolation { get; init; }
    public required string TempRoot { get; init; }
    /// <summary>Output folder; empty = next to the source.</summary>
    public string OutputDirectory { get; init; } = "";
    public Action<string> Log { get; init; } = _ => { };
    public IProgress<JobProgress>? Progress { get; init; }
    /// <summary>Field handling already decided (a preview uses the whole file's analysis); null = from Output.Fields.</summary>
    public FieldPlan? Fields { get; init; }
}

/// <summary>Runs one queued file through the right pipeline and returns the output path.</summary>
public static class Upscaler
{
    public static async Task<string> RunAsync(string input, UpscaleContext ctx, CancellationToken ct)
    {
        // Tools run with their own folder as the working directory, so every path must be absolute.
        input = Path.GetFullPath(input);
        if (!File.Exists(input)) throw new FileNotFoundException("Source file not found: " + input);
        var kind = MediaProbe.KindOf(input);
        var interp = kind == MediaKind.Video && ctx.Interpolation is { Enabled: true } ip ? ip : null;
        var grain = ctx.Output.Grain;
        var grainTag = grain.HasEffect ? "_" + FilmGrain.Tag(grain) : "";
        if (ctx.Output.CleanupOnly)
        {
            if (kind != MediaKind.Video) throw new NotSupportedException("Clean up only applies to videos; images are skipped.");
            // With interpolation switched on as well, the cleaned-up video is interpolated but not upscaled.
            if (interp is not null) interp.SkipUpscale = true;
            else return await CleanupOnlyAsync(input, grainTag, ctx, ct);
        }
        else if (grain.OnlyGrain)
        {
            // With interpolation switched on as well, the video is interpolated and grained but not upscaled.
            if (interp is not null) interp.SkipUpscale = true;
            else if (kind is MediaKind.Image or MediaKind.Video) return await GrainOnlyAsync(input, kind, ctx, ct);
        }
        if (interp is not null)
        {
            InterpolationCatalog.Normalize(interp);
            var ii = InterpolationCatalog.Get(interp.Engine);
            if (ToolManager.PathOf(ii.ToolId) is null)
                throw new InvalidOperationException($"{ii.Name} is not installed. Install it in the Tools tab.");
        }
        if (kind == MediaKind.Image && ctx.Interpolation is { Enabled: true, SkipUpscale: true })
            throw new NotSupportedException("Interpolation only (no upscaling) applies to videos; images are skipped.");
        ResizePlan? resize = null;
        if (ctx.Output.Resolution != OutputResolution.Model)
        {
            var probe = await MediaProbe.ProbeAsync(input, ct);
            resize = OutputResolution.Plan(ctx.Output, probe.Width, probe.Height, probe.PixelAspect);
            if (resize is not null && interp is not { SkipUpscale: true })
            {
                EngineCatalog.Normalize(ctx.Engine);
                EngineCatalog.PickScale(ctx.Engine, resize.NeededScale(probe.Width, probe.Height));
            }
        }
        if (interp is { SkipUpscale: true })
        {
            ToolManager.Require(ToolCatalog.FFmpeg);
            var outOnly = OutputPath(input, ctx.OutputDirectory, InterpolationCatalog.Tag(interp) + (resize is null ? "" : "_" + resize.Tag) + grainTag, ctx.Output.VideoExtension);
            ctx.Log($"{Path.GetFileName(input)} -> {outOnly}");
            ctx.Log($"Interpolation only: {InterpolationCatalog.Get(interp.Engine).Name} {interp.Model}, {interp.Multiplier}x frame rate");
            return await VideoUpscaler.RunAsync(input, outOnly, ctx, ct);
        }

        EngineCatalog.Normalize(ctx.Engine);
        var engine = EngineCatalog.Get(ctx.Engine.Engine);
        ToolManager.Require(ToolCatalog.FFmpeg);
        if (engine.IsDiffusion)
        {
            if (ToolManager.PathOf(ToolCatalog.Python) is null)
                throw new InvalidOperationException($"{engine.Name} runs in the app's Python: install \"Python + PyTorch + spandrel\" in the Tools tab.");
            if (engine.VideoOnly && kind == MediaKind.Image)
                throw new NotSupportedException($"{engine.Name} is a video model; images are skipped. Use SeedVR2 or SUPIR for images.");
            if (engine.ImageOnly && kind == MediaKind.Video)
                throw new NotSupportedException($"{engine.Name} is an image model; videos are skipped. Use SeedVR2 or FlashVSR+ for video.");
        }
        if (!engine.IsTorch && ToolManager.PathOf(engine.ToolId) is null)
            throw new InvalidOperationException($"{engine.Name} is not installed. Install it in the Tools tab.");
        if (engine.IsTorch && ToolManager.PathOf(engine.ToolId) is null)
            throw new InvalidOperationException("The PyTorch engine needs Python + PyTorch. Install it in the Tools tab.");
        if (engine.IsTorch && string.IsNullOrWhiteSpace(ctx.Engine.Model))
            throw new InvalidOperationException("No PyTorch model selected. Download one in the Models tab.");
        if (EngineCatalog.MissingModelFile(ctx.Engine) is { } missing)
            throw new FileNotFoundException($"{engine.Name} has no model file for this combination: {missing}");

        if (engine.IsDiffusion)
        {
            var dm = DiffusionCatalog.Get(ctx.Engine.Engine, ctx.Engine.Model)
                     ?? throw new InvalidOperationException($"{engine.Name}: unknown model {ctx.Engine.Model}.");
            if (!DiffusionCatalog.IsDownloaded(dm))
            {
                ctx.Log($"Downloading {dm.Label} weights ({DiffusionCatalog.MissingBytes(dm) / 1e9:0.0} GB) to {DiffusionCatalog.WeightsFolder(dm.Engine)}");
                await DiffusionCatalog.EnsureAsync(dm, (stage, f) => ctx.Progress?.Report(new(0, $"{stage}: {f:P0}")), ct);
            }
        }

        TorchModelInfo? torch = null;
        if (engine.IsTorch)
        {
            torch = await ModelLibrary.InspectAsync(ctx.Engine.Model, ct);
            if (!torch.IsRgb)
                throw new NotSupportedException($"{ctx.Engine.Model} has {torch.InputChannels} input / {torch.OutputChannels} output channels; only RGB models are supported.");
            ctx.Engine.Scale = torch.Scale;
        }

        var ext = kind == MediaKind.Image ? ctx.Output.ImageExtension : ctx.Output.VideoExtension;
        var tag = EngineCatalog.Tag(ctx.Engine) + (interp is null ? "" : "_" + InterpolationCatalog.Tag(interp))
                  + (resize is null ? "" : "_" + resize.Tag) + grainTag;
        var output = OutputPath(input, ctx.OutputDirectory, tag, ext);
        ctx.Log($"{Path.GetFileName(input)} -> {output}");
        if (torch is not null)
            ctx.Log($"Engine: {engine.Name}, model {ctx.Engine.Model} ({torch.Architecture}, x{torch.Scale}), " +
                    $"{(ctx.Engine.Gpu == "cpu" ? "CPU" : Hardware.SystemHardware.TorchDeviceLabel)}, {(ctx.Engine.Fp16 && torch.SupportsHalf && ctx.Engine.Gpu != "cpu" ? "fp16" : "fp32")}" +
                    (ctx.Engine.TileSize > 0 ? $", tile {ctx.Engine.TileSize}" : ""));
        else if (engine.IsDiffusion)
            ctx.Log($"Engine: {engine.Name}, model {ctx.Engine.Model}, x{ctx.Engine.Scale}, {Hardware.SystemHardware.TorchDeviceLabel}" +
                    (ctx.Engine.Engine == EngineKind.Supir ? $", {(ctx.Engine.Steps > 0 ? ctx.Engine.Steps : 50)} steps" : ""));
        else
            ctx.Log($"Engine: {engine.Name}, model {ctx.Engine.Model}, x{ctx.Engine.Scale}, " +
                    $"denoise {EngineCatalog.NoiseLabel(ctx.Engine.Engine, ctx.Engine.Noise)}, GPU {ctx.Engine.Gpu}" +
                    (ctx.Engine.TileSize > 0 ? $", tile {ctx.Engine.TileSize}" : "") + (ctx.Engine.Tta ? ", TTA" : ""));

        if (resize is not null)
            ctx.Log($"Output size {resize.Describe}: the engine runs at x{ctx.Engine.Scale}, then FFmpeg resizes with Lanczos.");

        if (kind == MediaKind.Image)
        {
            var done = torch is not null
                ? await TorchImageUpscaler.RunAsync(input, output, torch, ctx, ct)
                : await ImageUpscaler.RunAsync(input, output, ctx, ct);
            if (resize is not null) await OutputResolution.ResizeImageAsync(done, resize, ctx.Log, ct);
            if (grain.HasEffect) await FilmGrain.ApplyToImageAsync(done, done, grain, ctx.TempRoot, ctx.Log, ct);
            return done;
        }
        return kind switch
        {
            MediaKind.Video => await VideoUpscaler.RunAsync(input, output, ctx, ct),
            _ => throw new NotSupportedException("Not an image or video file: " + input),
        };
    }

    /// <summary>Deinterlacing / inverse telecine and the other clean-up options, without upscaling, at the source's size.</summary>
    static async Task<string> CleanupOnlyAsync(string input, string grainTag, UpscaleContext ctx, CancellationToken ct)
    {
        ToolManager.Require(ToolCatalog.FFmpeg);
        var output = OutputPath(input, ctx.OutputDirectory, "clean" + grainTag, ctx.Output.VideoExtension);
        ctx.Log($"{Path.GetFileName(input)} -> {output}");
        ctx.Log("Clean up only: no upscaling; the source's size and pixel aspect are kept" +
                (ctx.Output.Resolution != OutputResolution.Model ? " (the output size setting is not used)." : "."));
        return await VideoUpscaler.RunAsync(input, output, ctx, ct);
    }

    /// <summary>Adds film grain to a file that is already upscaled: same size and frame rate, no engine involved.</summary>
    static async Task<string> GrainOnlyAsync(string input, MediaKind kind, UpscaleContext ctx, CancellationToken ct)
    {
        ToolManager.Require(ToolCatalog.FFmpeg);
        var grain = ctx.Output.Grain;
        if (!grain.HasEffect) throw new InvalidOperationException("Film grain only: every strength is 0, so there is nothing to do.");
        var ext = kind == MediaKind.Video ? ctx.Output.VideoExtension : ctx.Output.ImageExtension;
        if (kind == MediaKind.Image && ctx.Output.ImageFormat == ImageFormat.Jpg
            && TorchImageUpscaler.HasAlpha((await MediaProbe.ProbeAsync(input, ct)).PixFmt))
        {
            ext = ".png";
            ctx.Log("The image has transparency, so the result is saved as PNG.");
        }
        var output = OutputPath(input, ctx.OutputDirectory, FilmGrain.Tag(grain), ext);
        ctx.Log($"{Path.GetFileName(input)} -> {output}");
        ctx.Log("Film grain only: no upscaling.");
        if (kind == MediaKind.Video) return await VideoUpscaler.RunAsync(input, output, ctx, ct);
        ctx.Progress?.Report(new(0.1, "Adding film grain"));
        await FilmGrain.ApplyToImageAsync(input, output, grain, ctx.TempRoot, ctx.Log, ct);
        ctx.Progress?.Report(new(1, "Done"));
        return output;
    }

    /// <summary>"folder/name_tag.ext"; adds " (2)", " (3)"... instead of overwriting an existing file.</summary>
    public static string OutputPath(string input, string outputDir, string tag, string ext)
    {
        var dir = string.IsNullOrWhiteSpace(outputDir) ? Path.GetDirectoryName(Path.GetFullPath(input))! : AppPaths.Ensure(Path.GetFullPath(outputDir));
        var stem = Path.GetFileNameWithoutExtension(input) + "_" + tag;
        var path = Path.Combine(dir, stem + ext);
        for (int i = 2; File.Exists(path); i++) path = Path.Combine(dir, $"{stem} ({i}){ext}");
        return path;
    }

    internal static async Task RunToolAsync(ProcessSpec spec, string what, Action<string> log, CancellationToken ct, Action<string>? onLine = null)
    {
        var tail = new Queue<string>();
        int code = await ProcessRunner.RunAsync(spec, line =>
        {
            lock (tail) { tail.Enqueue(line); if (tail.Count > 30) tail.Dequeue(); }
            onLine?.Invoke(line);
        }, ct);
        if (code != 0)
        {
            string output;
            lock (tail) output = string.Join('\n', tail);
            log($"{what} failed (exit code {code}): {spec.CommandLine}\n{output}");
            throw new InvalidOperationException($"{what} failed (exit code {code}). " + tail.LastOrDefault());
        }
    }
}

public static class ImageUpscaler
{
    public static async Task<string> RunAsync(string input, string output, UpscaleContext ctx, CancellationToken ct)
    {
        var work = AppPaths.Ensure(Path.Combine(ctx.TempRoot, "image-" + Guid.NewGuid().ToString("N")[..10]));
        try
        {
            var source = input;
            if (!MediaProbe.EngineReadsDirectly(input))
            {
                // TIFF, HEIC, BMP...: the engines read PNG, JPEG and WebP only.
                source = Path.Combine(work, "source.png");
                ctx.Progress?.Report(new(0, "Converting to PNG"));
                await Upscaler.RunToolAsync(new()
                {
                    FileName = ToolManager.Require(ToolCatalog.FFmpeg),
                    Args = ["-hide_banner", "-nostdin", "-loglevel", "error", "-i", input, "-frames:v", "1", "-y", source],
                }, "FFmpeg (convert to PNG)", ctx.Log, ct);
            }

            ctx.Progress?.Report(new(0.05, "Upscaling"));
            var tmpOut = Path.Combine(work, "out" + ctx.Output.ImageExtension);
            var spec = EngineCatalog.BuildCommand(ctx.Engine, source, tmpOut, ctx.Output.EngineImageFormat);
            ctx.Log(spec.CommandLine);
            await Upscaler.RunToolAsync(spec, EngineCatalog.Get(ctx.Engine.Engine).Name, ctx.Log, ct, line =>
            {
                if (line.StartsWith("NOTE ") || line.StartsWith("WARNING ")) ctx.Log(line);
                // The engines print "12.34%" per tile.
                if (line.EndsWith('%') && double.TryParse(line.TrimEnd('%'), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var pct))
                    ctx.Progress?.Report(new(0.05 + 0.95 * pct / 100, "Upscaling"));
            });
            if (!File.Exists(tmpOut) && File.Exists(tmpOut + ".png"))
            {
                // Images with an alpha channel always come out as PNG (the engine appends ".png").
                tmpOut += ".png";
                output = Path.ChangeExtension(output, null) + ".png";
                for (int i = 2; File.Exists(output); i++) output = Path.ChangeExtension(output, null) + $" ({i}).png";
                ctx.Log("The image has transparency, so the result is saved as PNG.");
            }
            if (!File.Exists(tmpOut) || new FileInfo(tmpOut).Length == 0)
                throw new InvalidOperationException("The engine finished but wrote no image. Check the log above.");
            File.Move(tmpOut, output);
            ctx.Progress?.Report(new(1, "Done"));
            return output;
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }
    }
}
