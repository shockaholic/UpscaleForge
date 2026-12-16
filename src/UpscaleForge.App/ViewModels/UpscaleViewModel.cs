using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UpscaleForge.Core;
using UpscaleForge.Core.Engines;
using UpscaleForge.Core.Media;
using UpscaleForge.Core.Pipeline;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.App.ViewModels;

public sealed record NoiseOption(int Value, string Label) { public override string ToString() => Label; }
public sealed record FitOption(ResizeFit Fit, string Label) { public override string ToString() => Label; }
public sealed record CodecOption(VideoCodec Codec, string Label) { public override string ToString() => Label; }
public sealed record FieldOption(FieldMode Mode, string Label) { public override string ToString() => Label; }
public sealed record GpuOption(string Value, string Label) { public override string ToString() => Label; }

/// <summary>
/// The main tab, laid out like Waifu2x-Extension-GUI: file queue, engine and model settings, output settings,
/// progress and log.
/// </summary>
public partial class UpscaleViewModel : ObservableObject
{
    readonly MainViewModel _main;
    readonly EngineSettings _engine;
    readonly OutputSettings _output;
    readonly StringBuilder _log = new();
    readonly string _logFile;
    CancellationTokenSource? _cts;
    bool _stopAfterCurrent;
    bool _syncing;

    public UpscaleViewModel(MainViewModel main)
    {
        _main = main;
        _engine = main.Settings.Engine;
        _output = main.Settings.Output;
        EngineCatalog.Normalize(_engine);
        _logFile = Path.Combine(AppPaths.Logs, $"session-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        try { File.AppendAllText(_logFile, MainViewModel.VersionText + Environment.NewLine); } catch { }

        _selectedEngine = EngineCatalog.Get(_engine.Engine);
        _tileSize = _engine.TileSize;
        _tta = _engine.Tta;
        _fp16 = _engine.Fp16;
        _steady = _engine.Steady;
        _matchColours = _engine.MatchColours;
        _steps = _engine.Steps;
        _selectedCodec = Codecs.First(c => c.Codec == _output.VideoCodec);
        _selectedImageFormat = _output.ImageFormat;
        _selectedContainer = _output.Container;
        _chunkFrames = _output.ChunkFrames;
        _sendToVidz = _output.SendToVidz;
        LoadResolution();
        _outputDirectory = main.Settings.DefaultOutputDirectory;
        RebuildEngineOptions();
        LoadInterpolation();
        LoadPresets();
        Items.CollectionChanged += (_, e) =>
        {
            if (e.NewItems is not null) foreach (QueueItemViewModel i in e.NewItems) WatchItem(i);
            RefreshCounts();
            SaveQueue();
        };
        Player = new PlayerViewModel(this);
        RestoreQueue();
        RefreshCounts();
    }

    // ------------------------------------------------------------------ player

    public PlayerViewModel Player { get; }

    /// <summary>The left card shows the player instead of the file list.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LogHeight))]
    private bool _showPlayer;

    /// <summary>The log gives the player more room.</summary>
    public double LogHeight => ShowPlayer ? 120 : 200;

    partial void OnShowPlayerChanged(bool value)
    {
        if (value) Player.Load(SelectedItem);
        else Player.Pause();
    }

    partial void OnSelectedItemChanged(QueueItemViewModel? value)
    {
        if (ShowPlayer) Player.Load(value);
    }

    [RelayCommand] private void OpenPlayer() => ShowPlayer = true;
    [RelayCommand] private void OpenQueue() => ShowPlayer = false;

    public string TempRoot => _main.Settings.ResolveTemp();

    /// <summary>
    /// Runs a preview encode of <paramref name="seconds"/> from <paramref name="startFrame"/> with the current settings,
    /// in the same slot as the queue (Stop cancels it, the progress bars show it). Returns the preview file or null.
    /// </summary>
    public async Task<string?> RunPreviewAsync(QueueItemViewModel item, long startFrame, int seconds)
    {
        if (IsRunning) { _main.Status = "Wait for the queue to finish (or stop it) before making a preview."; return null; }
        RefreshEngineWarning();
        if (EngineBlocked) { _main.Status = EngineWarning; return null; }
        if (ToolManager.PathOf(ToolCatalog.FFmpeg) is null) { _main.Status = "FFmpeg is not installed. Open the Tools tab."; return null; }
        IsRunning = true;
        _stopAfterCurrent = false;
        _main.Settings.Save();
        _cts = new CancellationTokenSource();
        CurrentFile = $"Preview: {item.Name}, {seconds} s";
        _main.Status = $"Making a {seconds} s preview of {item.Name}…";
        var progress = new Progress<JobProgress>(p =>
        {
            FileProgress = p.Fraction * 100;
            OverallProgress = p.Fraction * 100;
            StageText = p.Stage;
        });
        var ctx = new UpscaleContext
        {
            Engine = Json.Clone(_engine),
            Output = Json.Clone(_output),
            Interpolation = Json.Clone(_main.Settings.Interpolation),
            TempRoot = TempRoot,
            Log = AppendLog,
            Progress = progress,
        };
        AppendLog($"---- Preview of {item.Name}");
        try
        {
            var token = _cts.Token;
            var path = await Task.Run(() => PreviewEncoder.RunAsync(item.Path, startFrame, seconds, ctx, token));
            _main.Status = "Preview ready: compare it in the player.";
            return path;
        }
        catch (OperationCanceledException)
        {
            AppendLog("Preview stopped.");
            _main.Status = "Preview stopped.";
            return null;
        }
        catch (Exception ex)
        {
            AppendLog("Preview FAILED: " + ex.Message);
            _main.Status = "Preview failed: " + ex.Message;
            return null;
        }
        finally
        {
            IsRunning = false;
            _cts?.Dispose();
            _cts = null;
            CurrentFile = "Idle";
            StageText = "";
            FileProgress = 0;
            OverallProgress = Items.Count == 0 ? 0 : Items.Count(i => i.State == ItemState.Done) * 100.0 / Items.Count;
        }
    }

    // ------------------------------------------------------------------ file queue

    public ObservableCollection<QueueItemViewModel> Items { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(SendSelectedToVidzCommand))]
    private QueueItemViewModel? _selectedItem;

    public bool HasSelection => SelectedItem is not null;

    [ObservableProperty] private string _queueSummary = "Drop images, videos or folders here.";

    void RefreshCounts()
    {
        int images = Items.Count(i => i.Kind == MediaKind.Image), videos = Items.Count - images;
        int done = Items.Count(i => i.State == ItemState.Done);
        QueueSummary = Items.Count == 0 ? "Drop images, videos or folders here."
            : $"{Items.Count} file(s): {images} image(s), {videos} video(s); {done} done";
    }

    /// <summary>Adds files, and every supported file inside folders (recursively). Duplicates are skipped.</summary>
    public void AddPaths(IEnumerable<string> paths)
    {
        int added = 0;
        var scans = new List<Task<ScanReport?>>();
        foreach (var raw in paths)
        {
            // Store full paths: the queue is saved and restored, and command-line paths may be relative.
            var p = Path.GetFullPath(raw);
            IEnumerable<string> files = Directory.Exists(p)
                ? Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories).Where(MediaProbe.IsSupported).OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                : File.Exists(p) && MediaProbe.IsSupported(p) ? [p] : [];
            foreach (var f in files)
            {
                if (Items.Any(i => string.Equals(i.Path, f, StringComparison.Ordinal))) continue;
                var item = new QueueItemViewModel(f);
                Items.Add(item);
                scans.Add(ProbeAsync(item));
                added++;
            }
        }
        if (added > 0) _main.Status = $"Added {added} file(s).";
        else _main.Status = "No supported image or video files found.";
        if (added > 0) _ = ApplyCleanupFindingsAsync(scans, ++_addBatch);
    }

    int _addBatch;

    /// <summary>
    /// Once the files just added are scanned, ticks Remove rainbows, Remove blended frames and Steady still areas when any
    /// of them needs it, and unticks them when none does. Only the last batch of files added counts; picking another item
    /// in the queue changes nothing, so an option unticked by hand stays off until files are added again.
    /// </summary>
    async Task ApplyCleanupFindingsAsync(List<Task<ScanReport?>> scans, int batch)
    {
        var reports = await Task.WhenAll(scans);
        if (batch != _addBatch) return;     // more files were added meanwhile; their own batch decides
        var findings = reports.Where(r => r is not null).Select(r => r!).ToList();
        if (findings.Count == 0) return;    // images, or nothing could be scanned
        bool rainbows = findings.Any(r => r.Cleanup?.Rainbows == true), blends = findings.Any(r => r.Cleanup?.Blends == true);
        bool steady = findings.Any(r => r.Shimmer?.Steady == true);
        if (rainbows == RemoveRainbows && blends == RemoveBlends && steady == Steady) return;
        RemoveRainbows = rainbows;
        RemoveBlends = blends;
        Steady = steady;
        var on = new List<string>();
        if (rainbows) on.Add("Remove rainbows");
        if (blends) on.Add("Remove blended frames");
        if (steady) on.Add("Steady still areas");
        _main.Status = on.Count > 0 ? $"The scan set {string.Join(", ", on)} for the files just added; the other clean-up options are off."
            : "The scan found no rainbows, blended frames or noise shimmer: those options are off.";
    }

    /// <summary>Reads the file's details and, for videos, scans it (null when it is not a video or cannot be scanned).</summary>
    static async Task<ScanReport?> ProbeAsync(QueueItemViewModel item)
    {
        if (ToolManager.FFprobePath() is null) { item.Info = "install FFmpeg to read"; return null; }
        try
        {
            var info = await Task.Run(() => MediaProbe.ProbeAsync(item.Path));
            item.Info = item.IsVideo ? info.Summary : $"{info.Width}x{info.Height}";
            if (!item.IsVideo || info.Duration <= 0 || ToolManager.PathOf(ToolCatalog.FFmpeg) is null) return null;
            // One file at a time: a whole folder of videos should not start a dozen FFmpeg scans at once.
            await ScanGate.WaitAsync();
            try
            {
                var scan = await Task.Run(() => ScanAnalysis.AnalyzeAsync(info));
                item.Info = $"{info.Summary} · {scan.SourceLabel}, {scan.Label}" + (scan.RateWarning is null ? "" : " · frame rate warning") + (scan.Cleanup is { Any: true } c ? " · " + c.Summary : "")
                    + (scan.Shimmer is { Steady: true } s ? " · " + s.Summary : "");
                return scan;
            }
            catch { return null; }
            finally { ScanGate.Release(); }
        }
        catch { item.Info = "unreadable"; return null; }
    }

    static readonly SemaphoreSlim ScanGate = new(1);

    [RelayCommand]
    private async Task AddFiles()
    {
        if (MainViewModel.Ui is null) return;
        AddPaths(await MainViewModel.Ui.PickOpenFilesAsync("Add images or videos"));
    }

    [RelayCommand]
    private async Task AddFolder()
    {
        if (MainViewModel.Ui?.PickFolderAsync("Add every image and video in a folder") is { } t && await t is { } dir)
            AddPaths([dir]);
    }

    [RelayCommand]
    private void RemoveSelected()
    {
        if (SelectedItem is { IsRunning: false } item) Items.Remove(item);
    }

    [RelayCommand]
    private void ClearFinished()
    {
        foreach (var i in Items.Where(i => i.State == ItemState.Done).ToList()) Items.Remove(i);
    }

    [RelayCommand]
    private void ClearAll()
    {
        foreach (var i in Items.Where(i => !i.IsRunning).ToList()) Items.Remove(i);
    }

    [RelayCommand]
    private void OpenOutput()
    {
        if (SelectedItem is { HasOutput: true } item) MainViewModel.Ui?.RevealInFinder(item.OutputPath);
    }

    // ------------------------------------------------------------------ engine panel

    public IReadOnlyList<EngineInfo> Engines { get; } = EngineCatalog.Available;
    public ObservableCollection<EngineModel> Models { get; } = [];
    public ObservableCollection<int> Scales { get; } = [];
    public ObservableCollection<NoiseOption> NoiseOptions { get; } = [];
    public ObservableCollection<GpuOption> GpuOptions { get; } = [];

    [ObservableProperty] private EngineInfo _selectedEngine;
    [ObservableProperty] private EngineModel? _selectedModel;
    /// <summary>Nullable: the list box writes null while <see cref="Scales"/> is refilled, and must be told the scale again even if it is the same.</summary>
    [ObservableProperty] private int? _selectedScale;
    [ObservableProperty] private NoiseOption? _selectedNoise;
    [ObservableProperty] private GpuOption? _selectedGpu;
    [ObservableProperty] private int _tileSize;
    [ObservableProperty] private bool _tta;
    [ObservableProperty] private bool _hasNoise;
    [ObservableProperty] private bool _fp16;
    [ObservableProperty] private bool _steady;
    [ObservableProperty] private bool _matchColours;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNcnn), nameof(CanPickScale), nameof(ResolutionHint))]
    private bool _isTorch;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNcnn), nameof(TileHint))]
    private bool _isDiffusion;
    [ObservableProperty] private int _steps;
    public bool IsNcnn => !IsTorch && !IsDiffusion;
    /// <summary>A spandrel model's scale is fixed; every other engine offers a choice.</summary>
    public bool CanPickScale => !IsTorch && !HasOutputSize;
    public bool IsSupir => _engine.Engine == EngineKind.Supir;
    public string TileHint => IsDiffusion ? "VAE tile; 0 = by memory (512 below 64 GB)" : "0 = automatic";
    [ObservableProperty] private string _engineWarning = "";

    /// <summary>True when the warning stops a run (something is missing); false when it is only a note, such as weights downloading on first use.</summary>
    public bool EngineBlocked { get; private set; }

    public string EngineDescription => SelectedEngine.Description;

    partial void OnSelectedEngineChanged(EngineInfo value)
    {
        if (_syncing) return;
        _engine.Engine = value.Kind;
        _engine.Model = "";
        RebuildEngineOptions();
        OnPropertyChanged(nameof(EngineDescription));
    }

    partial void OnSelectedModelChanged(EngineModel? value)
    {
        if (_syncing || value is null) return;
        _engine.Model = value.Id;
        RebuildEngineOptions();
    }

    partial void OnSelectedScaleChanged(int? value)
    {
        if (_syncing || value is not { } scale) return;
        _engine.Scale = scale;
        RebuildEngineOptions();
    }

    partial void OnSelectedNoiseChanged(NoiseOption? value)
    {
        if (_syncing || value is null) return;
        _engine.Noise = value.Value;
    }

    partial void OnSelectedGpuChanged(GpuOption? value)
    {
        if (_syncing || value is null) return;
        _engine.Gpu = value.Value;
    }

    partial void OnTileSizeChanged(int value) => _engine.TileSize = Math.Max(0, value);
    partial void OnTtaChanged(bool value) => _engine.Tta = value;
    partial void OnFp16Changed(bool value) => _engine.Fp16 = value;
    partial void OnSteadyChanged(bool value) => _engine.Steady = value;
    partial void OnMatchColoursChanged(bool value) => _engine.MatchColours = value;
    partial void OnStepsChanged(int value) => _engine.Steps = Math.Max(0, value);

    /// <summary>Selects the PyTorch engine with a model from the Models tab.</summary>
    public void SelectTorchModel(string fileName)
    {
        _engine.Engine = EngineKind.PyTorch;
        _engine.Model = fileName;
        RebuildEngineOptions();
        OnPropertyChanged(nameof(EngineDescription));
    }

    /// <summary>The Models folder changed (download, delete, inspection finished): refresh the PyTorch model list.</summary>
    public void RefreshModels()
    {
        if (_engine.Engine == EngineKind.PyTorch && !IsRunning) RebuildEngineOptions();
    }

    [RelayCommand]
    private void OpenModels() => _main.SelectedTab = MainViewModel.TabModels;

    /// <summary>Refills model / scale / denoise / GPU lists so only combinations the engine has model files for are offered.</summary>
    void RebuildEngineOptions()
    {
        _syncing = true;
        try
        {
            EngineCatalog.Normalize(_engine);
            var info = EngineCatalog.Get(_engine.Engine);
            SelectedEngine = info;

            IsTorch = info.IsTorch;
            IsDiffusion = info.IsDiffusion;
            OnPropertyChanged(nameof(IsSupir));
            var models = info.Models;
            if (!Models.Select(m => m.Id).SequenceEqual(models.Select(m => m.Id))) Replace(Models, models);
            var model = Models.FirstOrDefault(m => m.Id == _engine.Model);
            SelectedModel = model;

            Replace(Scales, model?.Scales ?? []);
            SelectedScale = model is null ? null : _engine.Scale;

            Replace(NoiseOptions, (model?.NoiseFor(_engine.Scale) ?? []).Select(n => new NoiseOption(n, EngineCatalog.NoiseLabel(info.Kind, n))));
            HasNoise = NoiseOptions.Count > 0;
            SelectedNoise = NoiseOptions.FirstOrDefault(n => n.Value == _engine.Noise);

            var gpus = new List<GpuOption>
            {
                info.IsTorch || info.IsDiffusion ? new("auto", Core.Hardware.SystemHardware.TorchDeviceLabel) : new("auto", Core.Hardware.SystemHardware.VulkanLabel),
            };
            if (info.SupportsCpu) gpus.Add(new("cpu", "CPU (slow)"));
            Replace(GpuOptions, gpus);
            SelectedGpu = GpuOptions.FirstOrDefault(g => g.Value == _engine.Gpu) ?? GpuOptions[0];

            RefreshEngineWarning();
        }
        finally { _syncing = false; }
    }

    public void RefreshEngineWarning()
    {
        var interp = _main.Settings.Interpolation;
        var ii = InterpolationCatalog.Get(interp.Engine);
        if (interp.Enabled && ToolManager.PathOf(ii.ToolId) is null)
        {
            EngineWarning = $"{ii.Name} (frame interpolation) is not installed yet. Open the Tools tab and click Install.";
            EngineBlocked = true;
            return;
        }
        if (interp is { Enabled: true, SkipUpscale: true } || _output.Grain.OnlyGrain || _output.CleanupOnly) { EngineWarning = ""; EngineBlocked = false; return; }
        var info = EngineCatalog.Get(_engine.Engine);
        if (info.IsDiffusion)
        {
            var dm = DiffusionCatalog.Get(info.Kind, _engine.Model);
            EngineWarning = ToolManager.PathOf(ToolCatalog.Python) is null
                ? $"{info.Name} runs in the app's Python: install \"Python + PyTorch + spandrel\" and {ToolCatalog.Get(info.ToolId).Name} in the Tools tab."
                : ToolManager.PathOf(info.ToolId) is null ? $"{ToolCatalog.Get(info.ToolId).Name} is not installed yet. Open the Tools tab and click Install."
                : "";
            EngineBlocked = EngineWarning.Length > 0;
            // Missing weights are only a note: the run downloads them first (Upscaler.RunAsync).
            if (!EngineBlocked && dm is not null && !DiffusionCatalog.IsDownloaded(dm))
                EngineWarning = $"The first file downloads the {dm.Label} weights ({DiffusionCatalog.MissingBytes(dm) / 1e9:0.0} GB) from Hugging Face.";
            return;
        }
        EngineWarning = ToolManager.PathOf(info.ToolId) is null
            ? info.IsTorch ? "Python + PyTorch is not installed yet. Open the Tools tab and click Install."
                : $"{info.Name} is not installed yet. Open the Tools tab and click Install."
            : info.IsTorch && Models.Count == 0 ? "No PyTorch models yet. Click \"Get models…\" to download some from OpenModelDB."
            : info.IsTorch && string.IsNullOrEmpty(_engine.Model) ? "Pick a model."
            : EngineCatalog.MissingModelFile(_engine) is { } m ? "Model file missing: " + Path.GetFileName(m) : "";
        EngineBlocked = EngineWarning.Length > 0;
    }

    static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        var list = items.ToList();
        if (target.SequenceEqual(list)) return;
        target.Clear();
        foreach (var i in list) target.Add(i);
    }

    // ------------------------------------------------------------------ output size

    public IReadOnlyList<ResolutionOption> Resolutions { get; } = OutputResolution.Options;
    public IReadOnlyList<FitOption> Fits { get; } = OutputResolution.Fits.Select(f => new FitOption(f.Fit, f.Label)).ToList();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOutputSize), nameof(IsCustomResolution), nameof(ShowFit), nameof(CanPickScale), nameof(ResolutionHint))]
    private ResolutionOption _selectedResolution = OutputResolution.Options[0];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowFit))] private int _customWidth;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowFit))] private int _customHeight;
    [ObservableProperty] private FitOption? _selectedFit;

    public bool HasOutputSize => SelectedResolution.Id != OutputResolution.Model;
    public bool IsCustomResolution => SelectedResolution.Id == OutputResolution.Custom;
    /// <summary>Fit / crop / pad only matter for a fixed box (custom with one side 0 keeps the aspect by itself).</summary>
    public bool ShowFit => SelectedResolution.Width > 0 || (IsCustomResolution && CustomWidth > 0 && CustomHeight > 0);
    public string ResolutionHint => SelectedResolution.Id switch
    {
        OutputResolution.Model => "",
        OutputResolution.Original => "Same size as the source: the engine upscales, then the result is scaled back down (cleaner detail, same resolution).",
        _ when SelectedResolution.Factor > 0 => $"{SelectedResolution.Factor}x the source size, pixel aspect kept.",
        OutputResolution.Custom => "Width or height 0 = follow the source's aspect ratio. Square pixels.",
        _ => "Square pixels; DVD-style anamorphic sources are corrected.",
    } + (HasOutputSize ? (IsTorch ? " The PyTorch model's own scale runs first; FFmpeg (Lanczos) resizes the rest."
        : " The engine runs at the smallest scale that reaches the size; FFmpeg (Lanczos) resizes the rest.") : "");

    void LoadResolution()
    {
        // Read everything first: each setter writes back into _output.
        var (res, w, h, fit, fields) = (_output.Resolution, _output.CustomWidth, _output.CustomHeight, _output.Fit, _output.Fields);
        RemoveRainbows = _output.RemoveRainbows;
        RemoveBlends = _output.RemoveBlends;
        SmoothLines = _output.SmoothLines;
        CleanupOnly = _output.CleanupOnly;
        SelectedResolution = OutputResolution.Get(res);
        CustomWidth = w;
        CustomHeight = h;
        SelectedFit = Fits.FirstOrDefault(f => f.Fit == fit) ?? Fits[0];
        SelectedFields = FieldOptions.FirstOrDefault(f => f.Mode == fields) ?? FieldOptions[0];
    }

    // ------------------------------------------------------------------ fields (deinterlace / inverse telecine)

    public IReadOnlyList<FieldOption> FieldOptions { get; } = FieldProcessing.Options.Select(o => new FieldOption(o.Mode, o.Label)).ToList();

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(FieldsHint))] private FieldOption? _selectedFields;

    partial void OnSelectedFieldsChanged(FieldOption? value) { if (value is not null) _output.Fields = value.Mode; }

    /// <summary>Cancels shimmering rainbow colours after deinterlacing (PAL video).</summary>
    [ObservableProperty] private bool _removeRainbows;

    partial void OnRemoveRainbowsChanged(bool value) => _output.RemoveRainbows = value;

    /// <summary>Keeps the clean field of each frame of PAL DVDs converted from NTSC (output at the source's frame rate).</summary>
    [ObservableProperty] private bool _removeBlends;

    partial void OnRemoveBlendsChanged(bool value) => _output.RemoveBlends = value;
    [ObservableProperty] private bool _smoothLines;
    partial void OnSmoothLinesChanged(bool value) => _output.SmoothLines = value;

    /// <summary>Videos: only deinterlacing / inverse telecine and the clean-up options run, at the source's size.</summary>
    [ObservableProperty] private bool _cleanupOnly;
    partial void OnCleanupOnlyChanged(bool value) { _output.CleanupOnly = value; RefreshEngineWarning(); }

    public string FieldsHint => SelectedFields?.Mode switch
    {
        FieldMode.Auto => "Videos are checked first: interlaced ones are deinterlaced to double rate (50 / 59.94 fps), telecined film gets inverse telecine (23.976 fps), mixed shows follow their larger part, and frames stored twice or more are removed. Clean progressive video is left alone.",
        FieldMode.Off => "Frames are upscaled as decoded; interlaced video keeps its combing.",
        FieldMode.Deinterlace => "bwdif, one frame per frame: the frame rate stays the same, half the motion samples are dropped.",
        FieldMode.DeinterlaceDouble => "bwdif, one frame per field (50 / 59.94 fps): smooth motion like QTGMC, twice the frames to upscale.",
        FieldMode.InverseTelecine => "fieldmatch + decimate (like TIVTC / VIVTC): 29.97 fps telecined film back to its 23.976 film frames.",
        FieldMode.RemoveRepeats => "For film or video that was converted to a higher frame rate by repeating frames: drops the repeats, so there is less to upscale.",
        _ => "",
    };

    partial void OnSelectedResolutionChanged(ResolutionOption value) { if (value is not null) _output.Resolution = value.Id; }
    partial void OnCustomWidthChanged(int value) => _output.CustomWidth = Math.Max(0, value);
    partial void OnCustomHeightChanged(int value) => _output.CustomHeight = Math.Max(0, value);
    partial void OnSelectedFitChanged(FitOption? value) { if (value is not null) _output.Fit = value.Fit; }

    // ------------------------------------------------------------------ output panel

    public IReadOnlyList<CodecOption> Codecs { get; } =
        Enum.GetValues<VideoCodec>().Select(c => new CodecOption(c, VideoCodecs.Label(c))).ToList();
    public IReadOnlyList<ImageFormat> ImageFormats { get; } = Enum.GetValues<ImageFormat>();
    public IReadOnlyList<VideoContainer> Containers { get; } = Enum.GetValues<VideoContainer>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ContainerEnabled), nameof(ContainerNote))]
    private CodecOption _selectedCodec;

    [ObservableProperty] private ImageFormat _selectedImageFormat;
    [ObservableProperty] private VideoContainer _selectedContainer;
    [ObservableProperty] private int _chunkFrames;
    [ObservableProperty] private bool _sendToVidz;
    [ObservableProperty] private string _outputDirectory;

    public bool ContainerEnabled => SelectedCodec.Codec is VideoCodec.ProRes422HQ or VideoCodec.ProRes4444;
    public string ContainerNote => ContainerEnabled
        ? "MKV keeps every subtitle and font attachment; MOV keeps text subtitles only."
        : SelectedCodec.Codec == VideoCodec.FFV1
            ? "Written to MKV. FFV1 is for further encoding: many players decode it too slowly, so the picture falls behind the sound. To watch the file itself, use ProRes."
            : "Lossless HEVC is written to MKV.";
    public bool VidzInstalled => VidzBridge.IsInstalled;
    public string VidzNote => VidzBridge.IsInstalled ? "Opens each finished video in Vidz for the x265 / AV1 encode."
        : VidzBridge.NotFoundMessage;

    partial void OnSelectedCodecChanged(CodecOption value) => _output.VideoCodec = value.Codec;
    partial void OnSelectedImageFormatChanged(ImageFormat value) => _output.ImageFormat = value;
    partial void OnSelectedContainerChanged(VideoContainer value) => _output.Container = value;
    partial void OnChunkFramesChanged(int value) => _output.ChunkFrames = Math.Max(0, value);
    partial void OnSendToVidzChanged(bool value) => _output.SendToVidz = value;
    partial void OnOutputDirectoryChanged(string value) => _main.Settings.DefaultOutputDirectory = value?.Trim() ?? "";

    [RelayCommand]
    private async Task BrowseOutput()
    {
        if (MainViewModel.Ui?.PickFolderAsync("Output folder") is { } t && await t is { } dir) OutputDirectory = dir;
    }

    // ------------------------------------------------------------------ progress, log, run

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand), nameof(StopAfterCurrentCommand))]
    private bool _isRunning;

    [ObservableProperty] private string _currentFile = "Idle";
    [ObservableProperty] private string _stageText = "";
    [ObservableProperty] private double _fileProgress;
    [ObservableProperty] private double _overallProgress;
    [ObservableProperty] private string _logText = "";

    public void AppendLog(string line)
    {
        var text = $"[{DateTime.Now:HH:mm:ss}] {line}\n";
        try { File.AppendAllText(_logFile, text); } catch { }
        Dispatcher.UIThread.Post(() =>
        {
            _log.Append(text);
            if (_log.Length > 400_000) _log.Remove(0, _log.Length - 300_000);
            LogText = _log.ToString();
        });
    }

    [RelayCommand]
    private void ClearLog()
    {
        _log.Clear();
        LogText = "";
    }

    [RelayCommand]
    private void OpenLogFolder() => MainViewModel.Ui?.OpenPath(AppPaths.Logs);

    bool CanStart() => !IsRunning;
    bool CanStop() => IsRunning;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task Start()
    {
        if (!Items.Any(i => i.IsPending)) { _main.Status = "Nothing to do: add files first."; return; }
        RefreshEngineWarning();
        if (EngineBlocked) { _main.Status = EngineWarning; return; }
        if (ToolManager.PathOf(ToolCatalog.FFmpeg) is null) { _main.Status = "FFmpeg is not installed. Open the Tools tab."; return; }

        IsRunning = true;
        _stopAfterCurrent = false;
        _main.Settings.Save();
        var batch = Items.Where(i => i.IsPending).ToList();
        int index = 0;
        try
        {
            foreach (var item in batch)
            {
                if (_stopAfterCurrent || !Items.Contains(item) || !item.IsPending) continue;
                index++;
                OverallProgress = (index - 1) * 100.0 / batch.Count;
                await RunItemAsync(item, index, batch.Count);
                if (_cts?.IsCancellationRequested == true) break;
            }
        }
        finally
        {
            IsRunning = false;
            _cts?.Dispose();
            _cts = null;
            CurrentFile = "Idle";
            StageText = "";
            OverallProgress = Items.Count == 0 ? 0 : Items.Count(i => i.State == ItemState.Done) * 100.0 / Items.Count;
            RefreshCounts();
            int failed = batch.Count(i => i.State == ItemState.Failed);
            _main.Status = failed > 0 ? $"Finished with {failed} failure(s). See the log." : "Queue finished.";
        }
    }

    async Task RunItemAsync(QueueItemViewModel item, int index, int count)
    {
        _cts = new CancellationTokenSource();
        item.State = ItemState.Running;
        item.Progress = 0;
        if (!ShowPlayer) SelectedItem = item;   // don't switch what the player shows
        CurrentFile = $"[{index}/{count}] {item.Name}";
        _main.Status = "Upscaling " + item.Name;
        var progress = new Progress<JobProgress>(p =>
        {
            item.Progress = p.Fraction * 100;
            item.Stage = p.Stage;
            FileProgress = p.Fraction * 100;
            StageText = p.Stage;
            OverallProgress = (index - 1 + p.Fraction) * 100.0 / count;
        });
        var ctx = new UpscaleContext
        {
            Engine = Json.Clone(_engine),
            Output = Json.Clone(_output),
            Interpolation = Json.Clone(_main.Settings.Interpolation),
            TempRoot = _main.Settings.ResolveTemp(),
            OutputDirectory = _main.Settings.DefaultOutputDirectory,
            Log = AppendLog,
            Progress = progress,
        };
        AppendLog($"---- {item.Name}");
        try
        {
            var token = _cts.Token;
            item.OutputPath = await Task.Run(() => Upscaler.RunAsync(item.Path, ctx, token));
            item.State = ItemState.Done;
            item.Progress = 100;
            item.Stage = Path.GetFileName(item.OutputPath);
            SendSelectedToVidzCommand.NotifyCanExecuteChanged();
            Player.OutputChanged(item);
            if (ctx.Output.SendToVidz && item.IsVideo)
            {
                var err = await VidzBridge.SendAsync(item.OutputPath);
                AppendLog(err is null ? "Sent to Vidz." : "Send to Vidz failed: " + err);
            }
        }
        catch (OperationCanceledException)
        {
            item.State = ItemState.Stopped;
            item.Stage = item.IsVideo ? "Stopped; Start resumes from the last finished chunk" : "Stopped";
            AppendLog("Stopped by user.");
        }
        catch (Exception ex)
        {
            item.State = ItemState.Failed;
            item.Stage = ex.Message;
            AppendLog("FAILED: " + ex.Message);
        }
        RefreshCounts();
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        _stopAfterCurrent = true;
        _cts?.Cancel();
        _main.Status = "Stopping...";
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void StopAfterCurrent()
    {
        _stopAfterCurrent = true;
        _main.Status = "The queue stops after the current file.";
    }

    bool CanSendSelected() => SelectedItem is { HasOutput: true, IsVideo: true };

    [RelayCommand(CanExecute = nameof(CanSendSelected))]
    private async Task SendSelectedToVidz()
    {
        if (SelectedItem is not { HasOutput: true } item) return;
        var err = await VidzBridge.SendAsync(item.OutputPath);
        _main.Status = err is null ? $"Opened {Path.GetFileName(item.OutputPath)} in Vidz." : "Send to Vidz failed: " + err;
    }

    public void OnShutdown()
    {
        Player.Close();
        _cts?.Cancel();
    }
}
