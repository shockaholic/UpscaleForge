using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UpscaleForge.Core;
using UpscaleForge.Core.Media;
using UpscaleForge.Core.Pipeline;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.App.ViewModels;

public enum CompareMode { Original, Processed, Split }

/// <summary>Something the player can show next to the source: a preview encode or the finished output.</summary>
public sealed class CompareOption
{
    public required string Label { get; init; }
    public string Path { get; init; } = "";
    /// <summary>Source frame where this file's first frame is (0 for the finished output).</summary>
    public long StartFrame { get; init; }
    public PreviewInfo? Preview { get; init; }
    public MediaInfo? Info { get; set; }
    public bool IsNone => Path.Length == 0;
    public override string ToString() => Label;
}

/// <summary>
/// The player in the Upscale tab: scrub through a video frame by frame (no deinterlacing, so interlacing shows as
/// combing), play it, make preview encodes of 10/20/30 seconds at the playhead with the current settings, and compare
/// a preview or the finished output with the source (side by side with a split line, or switching between them).
/// </summary>
public partial class PlayerViewModel : ObservableObject
{
    readonly UpscaleViewModel _upscale;
    CancellationTokenSource? _loadCts, _playCts;
    long _wanted = -1, _shownOriginal = -1, _shownCompare = -2;
    bool _fetching, _fromPlayback;
    WriteableBitmap? _original, _processed;

    public PlayerViewModel(UpscaleViewModel upscale) => _upscale = upscale;

    // ------------------------------------------------------------------ what is shown

    [ObservableProperty] private QueueItemViewModel? _item;
    [ObservableProperty] private MediaInfo? _info;
    [ObservableProperty] private string _title = "Select a file in the queue, then open the player.";
    [ObservableProperty] private string _details = "";
    [ObservableProperty] private bool _isVideo;
    [ObservableProperty] private bool _hasFile;

    /// <summary>Source frame and processed frame; FrameVersion changes whenever their pixels do.</summary>
    [ObservableProperty] private Bitmap? _originalFrame;
    [ObservableProperty] private Bitmap? _processedFrame;
    [ObservableProperty] private int _frameVersion;
    [ObservableProperty] private double _pixelAspect = 1;
    [ObservableProperty] private string _overlay = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Timecode))]
    private long _currentFrame;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Timecode))]
    private long _totalFrames = 1;

    public ObservableCollection<Bitmap?> Thumbnails { get; } = [];
    [ObservableProperty] private int _thumbnailVersion;

    /// <summary>"00:02:49;08   frame 5,076 / 40,000": hours:minutes:seconds;frame within the second.</summary>
    public string Timecode
    {
        get
        {
            if (Info is not { } m || !IsVideo) return "";
            double fps = Math.Max(1e-6, m.Fps), t = CurrentFrame / fps, whole = Math.Floor(t + 1e-9);
            var ts = TimeSpan.FromSeconds(whole);
            int ff = (int)Math.Floor((t - whole) * fps + 1e-6);
            return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00};{ff:00}   frame {CurrentFrame + 1:N0} / {TotalFrames:N0}";
        }
    }

    // ------------------------------------------------------------------ compare

    public ObservableCollection<CompareOption> CompareOptions { get; } = [];
    public IReadOnlyList<CompareMode> CompareModes { get; } = Enum.GetValues<CompareMode>();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompare), nameof(CompareStart), nameof(CompareEnd), nameof(ProcessedAspect))]
    [NotifyCanExecuteChangedFor(nameof(RevealCompareCommand))]
    private CompareOption? _selectedCompare;
    [ObservableProperty] private CompareMode _compareMode = CompareMode.Split;

    public bool HasCompare => SelectedCompare is { IsNone: false };
    /// <summary>Display aspect of the compared file (0 until it is probed).</summary>
    public double ProcessedAspect => SelectedCompare is { IsNone: false, Info: { Width: > 0, Height: > 0 } ci }
        ? ci.Width * ci.PixelAspect / ci.Height : 0;
    /// <summary>The source frames the selected preview covers (highlighted on the timeline), or -1.</summary>
    public long CompareStart => SelectedCompare is { IsNone: false, Preview: not null } c ? c.StartFrame : -1;
    public long CompareEnd => SelectedCompare is { IsNone: false, Preview: { } p } c && Info is { } m
        ? c.StartFrame + (long)Math.Round(p.Seconds * m.Fps) : -1;

    partial void OnSelectedCompareChanged(CompareOption? value)
    {
        _shownCompare = -2;
        if (value is { IsNone: false, Info: null }) _ = ProbeCompareAsync(value);
        else Refresh();
    }

    partial void OnCompareModeChanged(CompareMode value) => Refresh();

    async Task ProbeCompareAsync(CompareOption c)
    {
        try { c.Info = await Task.Run(() => MediaProbe.ProbeAsync(c.Path)); }
        catch (Exception ex) { Overlay = "Cannot read " + System.IO.Path.GetFileName(c.Path) + ": " + ex.Message; return; }
        if (SelectedCompare == c) { OnPropertyChanged(nameof(ProcessedAspect)); Refresh(); }
    }

    // ------------------------------------------------------------------ preview encodes

    public IReadOnlyList<int> PreviewLengths => PreviewEncoder.Lengths;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PreviewButtonLabel), nameof(PendingLength))]
    private int _previewSeconds = 10;

    public string PreviewButtonLabel => $"Preview {PreviewSeconds} s";
    /// <summary>Frames a new preview would cover from the playhead (shown faintly on the timeline).</summary>
    public long PendingLength => Info is { } m && IsVideo ? (long)Math.Round(PreviewSeconds * m.Fps) : 0;

    [RelayCommand]
    private async Task MakePreview()
    {
        if (Item is not { IsVideo: true } item || Info is not { } m) return;
        Pause();
        long start = PreviewEncoder.ClampStart(m, CurrentFrame, PreviewSeconds);
        var path = await _upscale.RunPreviewAsync(item, start, PreviewSeconds);
        if (path is null || Item != item) return;
        LoadCompareOptions(select: path);
        if (CurrentFrame < start || CurrentFrame >= start + PendingLength) Seek(start);
    }

    [RelayCommand(CanExecute = nameof(HasCompare))]
    private void RevealCompare()
    {
        if (SelectedCompare is { IsNone: false } c) MainViewModel.Ui?.RevealInFinder(c.Path);
    }

    void LoadCompareOptions(string? select = null)
    {
        var keep = select ?? SelectedCompare?.Path;
        CompareOptions.Clear();
        CompareOptions.Add(new CompareOption { Label = "(source only)" });
        if (Item is not { } item) { SelectedCompare = CompareOptions[0]; return; }
        if (item.HasOutput && File.Exists(item.OutputPath))
            CompareOptions.Add(new CompareOption { Label = "Finished output: " + System.IO.Path.GetFileName(item.OutputPath), Path = item.OutputPath });
        if (item.IsVideo && Info is { } m)
            foreach (var p in PreviewEncoder.List(_upscale.TempRoot, item.Path))
                CompareOptions.Add(new CompareOption { Label = "Preview " + p.Label(m.Fps), Path = p.Path, StartFrame = p.StartFrame, Preview = p });
        SelectedCompare = CompareOptions.FirstOrDefault(c => c.Path == keep && keep is { Length: > 0 })
                          ?? (select is null ? CompareOptions.Skip(1).FirstOrDefault() : null) ?? CompareOptions[0];
    }

    /// <summary>A job finished for this item: offer its output.</summary>
    public void OutputChanged(QueueItemViewModel item)
    {
        if (item == Item) LoadCompareOptions();
    }

    // ------------------------------------------------------------------ loading

    public void Load(QueueItemViewModel? item)
    {
        if (item == Item && Info is not null) return;
        Pause();
        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();
        Item = item;
        Info = null;
        HasFile = false;
        IsVideo = false;
        Thumbnails.Clear();
        ThumbnailVersion++;
        OriginalFrame = ProcessedFrame = null;
        _original = _processed = null;
        _wanted = -1; _shownOriginal = -1; _shownCompare = -2;
        CompareOptions.Clear();
        SelectedCompare = null;
        Overlay = "";
        if (item is null) { Title = "Select a file in the queue, then open the player."; Details = ""; return; }
        Title = item.Name;
        Details = "Reading…";
        _ = LoadAsync(item, _loadCts.Token);
    }

    async Task LoadAsync(QueueItemViewModel item, CancellationToken ct)
    {
        if (ToolManager.FFprobePath() is null) { Details = "Install FFmpeg in the Tools tab to view files."; return; }
        MediaInfo m;
        try { m = await Task.Run(() => MediaProbe.ProbeAsync(item.Path, ct), ct); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { Details = "Cannot read the file: " + ex.Message; return; }
        if (ct.IsCancellationRequested) return;
        Info = m;
        IsVideo = item.IsVideo && m.Duration > 0;
        HasFile = true;
        PixelAspect = m.PixelAspect;
        TotalFrames = Math.Max(1, IsVideo ? m.FrameCountEstimate : 1);
        _fromPlayback = true;   // set without fetching; Refresh() below fetches once
        CurrentFrame = 0;
        _fromPlayback = false;
        OnPropertyChanged(nameof(PendingLength));
        var details = IsVideo
            ? $"{m.Summary} · {m.VideoCodec} {m.PixFmt}" + (Math.Abs(m.PixelAspect - 1) > 0.01 ? $" · pixel aspect {m.SampleAspect}" : "")
            : $"{m.Width}x{m.Height} · {m.VideoCodec} {m.PixFmt}";
        Details = IsVideo ? $"{details} · {m.ScanLabel} (checking…)" : details;
        LoadCompareOptions();
        Refresh();
        if (IsVideo)
        {
            _ = ScanAsync(m, details, ct);
            await LoadThumbnailsAsync(m, ct);
        }
    }

    /// <summary>Replaces the container's scan flag with what the frames show (cached per file), and what to do about it.</summary>
    async Task ScanAsync(MediaInfo m, string details, CancellationToken ct)
    {
        try
        {
            var scan = await Task.Run(() => ScanAnalysis.AnalyzeAsync(m, ct), ct);
            if (!ct.IsCancellationRequested)
                Details = $"{details} · {scan.SourceLabel} · {scan.Label}: {scan.Advice}" + (scan.RateWarning is { } w ? $" · Warning: {w}" : "") + (scan.Cleanup is { } c ? $" · {c.Summary}" : "")
                    + (scan.Shimmer is { } s ? $" · {s.Summary}" : "");
        }
        catch (OperationCanceledException) { }
        catch { if (!ct.IsCancellationRequested) Details = $"{details} · {m.ScanLabel}"; }
    }

    async Task LoadThumbnailsAsync(MediaInfo m, CancellationToken ct)
    {
        const int count = 24;
        for (int i = 0; i < count; i++) Thumbnails.Add(null);
        for (int i = 0; i < count && !ct.IsCancellationRequested; i++)
        {
            long frame = (long)((i + 0.5) * TotalFrames / count);
            try
            {
                var f = await Task.Run(() => FrameReader.GrabAsync(m, frame, 192, 108, ct, keyframe: true), ct);
                if (f is null || ct.IsCancellationRequested) continue;
                Thumbnails[i] = ToBitmap(f, null);
                ThumbnailVersion++;
            }
            catch (OperationCanceledException) { return; }
            catch { }
        }
    }

    // ------------------------------------------------------------------ seeking and frame fetching

    partial void OnCurrentFrameChanged(long value)
    {
        if (_fromPlayback) return;
        if (IsPlaying) Pause();   // scrubbing while playing stops playback at the new position
        Refresh();
    }

    public void Seek(long frame) => CurrentFrame = Math.Clamp(frame, 0, Math.Max(0, TotalFrames - 1));

    /// <summary>Shows the current frame (and the processed one): the newest request wins while one decode runs.</summary>
    void Refresh()
    {
        if (Info is null || IsPlaying) return;
        _wanted = CurrentFrame;
        if (!_fetching) _ = FetchLoopAsync();
    }

    long CompareIndex(CompareOption c, long frame)
    {
        if (c.Info is not { } ci || Info is not { } m) return -1;
        if (!IsVideo) return 0;
        long p = (long)Math.Round((frame - c.StartFrame) * ci.Fps / m.Fps);
        return p >= 0 && p < Math.Max(1, ci.FrameCountEstimate) ? p : -1;
    }

    async Task FetchLoopAsync()
    {
        _fetching = true;
        try
        {
            while (true)
            {
                var m = Info;
                var item = Item;
                if (m is null || item is null) return;
                long frame = _wanted;
                var compare = HasCompare && CompareMode != CompareMode.Original ? SelectedCompare : null;
                long ci = compare is null ? -1 : CompareIndex(compare, frame);
                long compareKey = compare is null ? -2 : ci < 0 ? -1 : ci + ((long)compare.Path.GetHashCode() << 32);
                bool needOriginal = frame != _shownOriginal;
                bool needCompare = compareKey != _shownCompare;
                if (!needOriginal && !needCompare) return;

                var ct = _loadCts?.Token ?? CancellationToken.None;
                Task<RawFrame?> orig = needOriginal ? Task.Run(() => GrabNearAsync(m, frame, ct)) : Task.FromResult<RawFrame?>(null);
                Task<RawFrame?> proc = needCompare && compare?.Info is { } cinfo && ci >= 0
                    ? Task.Run(() => GrabNearAsync(cinfo, ci, ct)) : Task.FromResult<RawFrame?>(null);
                RawFrame? o, p;
                try { o = await orig; p = await proc; }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { Overlay = "Decoding failed: " + ex.Message; return; }
                if (Item != item) return;
                if (needOriginal && o is not null) { _original = ToBitmap(o, _original); OriginalFrame = _original; _shownOriginal = frame; }
                else if (needOriginal) _shownOriginal = frame;
                if (needCompare)
                {
                    _processed = p is null ? null : ToBitmap(p, _processed);
                    ProcessedFrame = _processed;
                    _shownCompare = compareKey;
                }
                Overlay = compare is not null && ci < 0 && IsVideo ? "Outside the preview: showing the source" : "";
                FrameVersion++;
                if (_wanted == frame) return;
            }
        }
        finally { _fetching = false; }
    }

    /// <summary>The frame count is an estimate: past the real end, show the last frame there is.</summary>
    static async Task<RawFrame?> GrabNearAsync(MediaInfo m, long frame, CancellationToken ct)
    {
        for (long f = frame; f >= Math.Max(0, frame - 8); f--)
            if (await FrameReader.GrabAsync(m, f, 0, 0, ct) is { } r) return r;
        return null;
    }

    static WriteableBitmap ToBitmap(RawFrame f, WriteableBitmap? reuse)
    {
        var bmp = reuse is not null && reuse.PixelSize.Width == f.Width && reuse.PixelSize.Height == f.Height
            ? reuse : new WriteableBitmap(new PixelSize(f.Width, f.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using var fb = bmp.Lock();
        int row = f.Width * 4;
        if (fb.RowBytes == row) Marshal.Copy(f.Bgra, 0, fb.Address, f.Bgra.Length);
        else
            for (int y = 0; y < f.Height; y++) Marshal.Copy(f.Bgra, y * row, fb.Address + y * fb.RowBytes, row);
        return bmp;
    }

    // ------------------------------------------------------------------ transport

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayLabel))]
    private bool _isPlaying;

    public string PlayLabel => IsPlaying ? "❚❚" : "▶";

    [RelayCommand] private void StepBack() { Pause(); Seek(CurrentFrame - 1); }
    [RelayCommand] private void StepForward() { Pause(); Seek(CurrentFrame + 1); }
    [RelayCommand] private void JumpBack() { Pause(); Seek(CurrentFrame - (long)Math.Round(Info?.Fps ?? 25)); }
    [RelayCommand] private void JumpForward() { Pause(); Seek(CurrentFrame + (long)Math.Round(Info?.Fps ?? 25)); }
    [RelayCommand] private void GoStart() { Pause(); Seek(0); }
    [RelayCommand] private void GoEnd() { Pause(); Seek(TotalFrames - 1); }

    [RelayCommand]
    private void TogglePlay()
    {
        if (IsPlaying) Pause();
        else if (IsVideo && Info is not null)
        {
            if (CurrentFrame >= TotalFrames - 1) Seek(0);
            _playCts = new CancellationTokenSource();
            IsPlaying = true;
            _ = PlayAsync(_playCts.Token);
        }
    }

    public void Pause()
    {
        _playCts?.Cancel();
        _playCts = null;
        if (IsPlaying) { IsPlaying = false; Refresh(); }
    }

    /// <summary>
    /// Plays from the playhead at the source frame rate (frames are dropped when decoding falls behind). Frames are
    /// decoded at up to 1920x1080 for speed; pausing shows the full-size frame again. No sound.
    /// </summary>
    async Task PlayAsync(CancellationToken ct)
    {
        var m = Info!;
        long start = CurrentFrame;
        var compare = HasCompare && CompareMode != CompareMode.Original && SelectedCompare?.Info is not null ? SelectedCompare : null;
        FrameReader.FrameStream? src = null, cmp = null;
        try
        {
            src = await Task.Run(() => new FrameReader.FrameStream(m, start, 1920, 1080), ct);
            long ci = compare is null ? -1 : CompareIndex(compare, start);
            if (compare is not null && ci >= 0) cmp = await Task.Run(() => new FrameReader.FrameStream(compare.Info!, ci, 1920, 1080), ct);
            int cmpStep = compare?.Info is { } cinf ? Math.Max(1, (int)Math.Round(cinf.Fps / m.Fps)) : 1;
            var clock = Stopwatch.StartNew();
            for (long i = 0; !ct.IsCancellationRequested; i++)
            {
                var o = await src.ReadAsync(ct);
                if (o is null) break;
                RawFrame? p = null;
                if (cmp is not null)
                {
                    // With frame interpolation the preview has several frames per source frame: show the first.
                    p = await cmp.ReadAsync(ct);
                    for (int k = 1; k < cmpStep && p is not null; k++)
                        if (!await cmp.SkipAsync(ct)) break;
                    if (p is null) { cmp.Dispose(); cmp = null; }
                }
                double due = i / m.Fps, now = clock.Elapsed.TotalSeconds;
                if (now > due + 1.5 / m.Fps) continue;            // behind: drop this frame
                if (due > now) await Task.Delay(TimeSpan.FromSeconds(due - now), ct);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (ct.IsCancellationRequested) return;
                    _original = ToBitmap(o, _original);
                    OriginalFrame = _original;
                    if (compare is not null)
                    {
                        _processed = p is null ? null : ToBitmap(p, _processed);
                        ProcessedFrame = _processed;
                        Overlay = p is null ? "Outside the preview: showing the source" : "";
                    }
                    _fromPlayback = true;
                    CurrentFrame = start + i;
                    _fromPlayback = false;
                    FrameVersion++;
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Overlay = "Playback failed: " + ex.Message; }
        finally
        {
            src?.Dispose();
            cmp?.Dispose();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_playCts?.Token == ct || _playCts is null) { _playCts = null; IsPlaying = false; }
                // Back to full-size frames at the position playback stopped on.
                _shownOriginal = -1; _shownCompare = -2;
                Refresh();
            });
        }
    }

    public void Close()
    {
        Pause();
        _loadCts?.Cancel();
    }
}
