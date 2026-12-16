#pragma warning disable MVVMTK0034 // direct field writes on purpose: they must not re-run the change handlers
using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UpscaleForge.Core;
using UpscaleForge.Core.Engines;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.App.ViewModels;

public sealed record InterpModelOption(string Id, string Label) { public override string ToString() => Label; }

/// <summary>Step 3 parts of the Upscale tab: presets, frame interpolation and the saved batch queue.</summary>
public partial class UpscaleViewModel
{
    // ------------------------------------------------------------------ saved queue

    bool _restoring;

    /// <summary>Puts back the queue of the last session (files that no longer exist are dropped).</summary>
    void RestoreQueue()
    {
        _restoring = true;
        try
        {
            foreach (var e in QueueStore.Load())
            {
                var item = new QueueItemViewModel(e.Path)
                {
                    State = Enum.TryParse<ItemState>(e.State, out var st) ? st : ItemState.Waiting,
                    OutputPath = e.OutputPath,
                    Stage = e.Stage,
                };
                if (item.State == ItemState.Done) item.Progress = 100;
                Items.Add(item);
                _ = ProbeAsync(item);
            }
        }
        finally { _restoring = false; }
        if (Items.Count > 0) _main.Status = $"Restored {Items.Count} file(s) from the last session.";
    }

    void WatchItem(QueueItemViewModel item) => item.PropertyChanged += OnItemChanged;

    void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(QueueItemViewModel.State) or nameof(QueueItemViewModel.OutputPath)) SaveQueue();
    }

    void SaveQueue()
    {
        if (_restoring) return;
        QueueStore.Save(Items.Select(i => new QueueEntry
        {
            Path = i.Path, State = i.State.ToString(), OutputPath = i.OutputPath,
            Stage = i.State is ItemState.Failed or ItemState.Stopped ? i.Stage : "",
        }).ToList());
    }

    bool CanMove() => SelectedItem is not null;

    [RelayCommand]
    private void MoveUp()
    {
        if (SelectedItem is not { } item) return;
        int i = Items.IndexOf(item);
        if (i > 0) { Items.Move(i, i - 1); SaveQueue(); }
    }

    [RelayCommand]
    private void MoveDown()
    {
        if (SelectedItem is not { } item) return;
        int i = Items.IndexOf(item);
        if (i >= 0 && i < Items.Count - 1) { Items.Move(i, i + 1); SaveQueue(); }
    }

    [RelayCommand]
    private void RetrySelected()
    {
        if (SelectedItem is { IsRunning: false } item)
        {
            item.State = ItemState.Waiting;
            item.Progress = 0;
            item.Stage = "";
        }
    }

    /// <summary>Called once the window is up: starts the restored queue when the user asked for that.</summary>
    public void AutoStartIfWanted()
    {
        if (_main.Settings.ResumeQueueOnStart && Items.Any(i => i.IsPending) && !IsRunning)
            _ = StartCommand.ExecuteAsync(null);
    }

    // ------------------------------------------------------------------ frame interpolation

    public IReadOnlyList<InterpolatorInfo> Interpolators => InterpolationCatalog.All;
    public ObservableCollection<InterpModelOption> InterpModels { get; } = [];
    public ObservableCollection<int> Multipliers { get; } = [];
    public ObservableCollection<GpuOption> InterpGpuOptions { get; } = [];

    [ObservableProperty] private bool _interpEnabled;
    [ObservableProperty] private InterpolatorInfo _selectedInterpolator = InterpolationCatalog.All[0];
    [ObservableProperty] private InterpModelOption? _selectedInterpModel;
    [ObservableProperty] private int _selectedMultiplier = 2;
    [ObservableProperty] private bool _skipUpscale;
    [ObservableProperty] private GpuOption? _selectedInterpGpu;
    [ObservableProperty] private string _interpNote = "";
    bool _interpSyncing;

    InterpolationSettings Interp => _main.Settings.Interpolation;

    void LoadInterpolation()
    {
        _interpEnabled = Interp.Enabled;
        _skipUpscale = Interp.SkipUpscale;
        RebuildInterpOptions();
    }

    partial void OnInterpEnabledChanged(bool value) { Interp.Enabled = value; RebuildInterpOptions(); }
    partial void OnSkipUpscaleChanged(bool value) { Interp.SkipUpscale = value; RebuildInterpOptions(); }

    partial void OnSelectedInterpolatorChanged(InterpolatorInfo value)
    {
        if (_interpSyncing) return;
        Interp.Engine = value.Kind;
        Interp.Model = "";
        RebuildInterpOptions();
    }

    partial void OnSelectedInterpModelChanged(InterpModelOption? value)
    {
        if (_interpSyncing || value is null) return;
        Interp.Model = value.Id;
        RebuildInterpOptions();
    }

    partial void OnSelectedMultiplierChanged(int value)
    {
        if (_interpSyncing || value <= 0) return;
        Interp.Multiplier = value;
    }

    partial void OnSelectedInterpGpuChanged(GpuOption? value)
    {
        if (_interpSyncing || value is null) return;
        Interp.Gpu = value.Value;
    }

    void RebuildInterpOptions()
    {
        _interpSyncing = true;
        try
        {
            InterpolationCatalog.Normalize(Interp);
            var info = InterpolationCatalog.Get(Interp.Engine);
            SelectedInterpolator = info;
            Replace(InterpModels, info.Models.Select(m => new InterpModelOption(m.Id, m.Label)));
            SelectedInterpModel = InterpModels.FirstOrDefault(m => m.Id == Interp.Model);
            Replace(Multipliers, InterpolationCatalog.Multipliers(Interp));
            SelectedMultiplier = Interp.Multiplier;
            var gpus = new List<GpuOption> { new("auto", Core.Hardware.SystemHardware.VulkanLabel) };
            if (info.SupportsCpu) gpus.Add(new("cpu", "CPU (slow)"));
            Replace(InterpGpuOptions, gpus);
            SelectedInterpGpu = InterpGpuOptions.FirstOrDefault(g => g.Value == Interp.Gpu) ?? InterpGpuOptions[0];
            InterpNote = !Interp.Enabled ? "Off. Applies to videos only."
                : ToolManager.PathOf(info.ToolId) is null ? $"{info.Name} is not installed yet: open the Tools tab."
                : $"{info.Description} Output frame rate = source x {Interp.Multiplier}" +
                  (Interp.SkipUpscale ? "; no upscaling." : ", after upscaling.");
        }
        finally { _interpSyncing = false; }
        OnPropertyChanged(nameof(UpscaleControlsEnabled));
        RefreshEngineWarning();
    }

    /// <summary>The engine card is greyed out in "interpolation only" and "grain only" mode.</summary>
    public bool UpscaleControlsEnabled => !(Interp.Enabled && Interp.SkipUpscale) && !Grain.OnlyGrain;

    // ------------------------------------------------------------------ presets

    public ObservableCollection<Preset> PresetList { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PresetDescription), nameof(CanDeletePreset))]
    private Preset? _selectedPreset;

    [ObservableProperty] private string _newPresetName = "";
    [ObservableProperty] private bool _applyingPreset;

    public string PresetDescription => SelectedPreset is { } p
        ? p.Description + (p.OmdbModelId.Length > 0 ? $" Model: {p.OmdbModelId} (downloaded on first use)." : "")
        : $"Presets for {Core.Hardware.SystemHardware.MachineNoun} ({Core.Hardware.SystemHardware.MemoryGB} GB budget): tile sizes and the heaviest models depend on memory.";

    public bool CanDeletePreset => SelectedPreset is { BuiltIn: false };

    void LoadPresets()
    {
        var keep = _main.Settings.Preset;
        PresetList.Clear();
        foreach (var p in Presets.All()) PresetList.Add(p);
        _selectedPreset = PresetList.FirstOrDefault(p => p.Name == keep);
        OnPropertyChanged(nameof(SelectedPreset));
        OnPropertyChanged(nameof(PresetDescription));
    }

    [RelayCommand]
    private async Task ApplyPreset()
    {
        if (SelectedPreset is not { } p || IsRunning) return;
        ApplyingPreset = true;
        try
        {
            Presets.Apply(p, _main.Settings);
            if (p.Engine.Engine == EngineKind.PyTorch && p.OmdbModelId.Length > 0)
            {
                if (ToolManager.PathOf(ToolCatalog.Python) is null)
                {
                    _main.Status = "This preset uses the PyTorch engine: install Python + PyTorch in the Tools tab first.";
                }
                else
                {
                    _main.Status = $"Getting {p.OmdbModelId} from OpenModelDB…";
                    var progress = new Progress<(long Done, long Total)>(d =>
                        _main.Status = d.Total > 0 ? $"Downloading {p.OmdbModelId}: {d.Done * 100 / d.Total}%" : $"Downloading {p.OmdbModelId}…");
                    _engine.Model = await Task.Run(() => Presets.EnsureModelAsync(p, progress, CancellationToken.None));
                }
            }
            SyncFromSettings();
            _main.Settings.Save();
            if (!_main.Status.StartsWith("This preset")) _main.Status = $"Preset \"{p.Name}\" applied.";
        }
        catch (Exception ex)
        {
            _main.Status = $"Preset \"{p.Name}\": {ex.Message}";
            SyncFromSettings();
        }
        finally { ApplyingPreset = false; }
    }

    [RelayCommand]
    private void SavePreset()
    {
        var name = NewPresetName.Trim();
        if (name.Length == 0) { _main.Status = "Type a name for the preset first."; return; }
        var user = Presets.LoadUser();
        user.RemoveAll(p => p.Name == name);
        var preset = Presets.FromCurrent(name, _main.Settings);
        user.Add(preset);
        Presets.SaveUser(user);
        _main.Settings.Preset = name;
        NewPresetName = "";
        LoadPresets();
        _main.Status = $"Saved preset \"{name}\".";
    }

    [RelayCommand]
    private void DeletePreset()
    {
        if (SelectedPreset is not { BuiltIn: false } p) return;
        var user = Presets.LoadUser();
        user.RemoveAll(x => x.Name == p.Name);
        Presets.SaveUser(user);
        LoadPresets();
        _main.Status = $"Deleted preset \"{p.Name}\".";
    }

    /// <summary>Re-reads engine, interpolation and codec from the settings after a preset changed them.</summary>
    void SyncFromSettings()
    {
        _tileSize = _engine.TileSize; OnPropertyChanged(nameof(TileSize));
        _tta = _engine.Tta; OnPropertyChanged(nameof(Tta));
        _fp16 = _engine.Fp16; OnPropertyChanged(nameof(Fp16));
        _steady = _engine.Steady; OnPropertyChanged(nameof(Steady));
        _matchColours = _engine.MatchColours; OnPropertyChanged(nameof(MatchColours));
        _steps = _engine.Steps; OnPropertyChanged(nameof(Steps));
        RebuildEngineOptions();
        OnPropertyChanged(nameof(EngineDescription));
        _interpEnabled = Interp.Enabled; OnPropertyChanged(nameof(InterpEnabled));
        _skipUpscale = Interp.SkipUpscale; OnPropertyChanged(nameof(SkipUpscale));
        RebuildInterpOptions();
        SelectedCodec = Codecs.First(c => c.Codec == _output.VideoCodec);
        LoadResolution();
        GrainModeChanged();
    }
}
