using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UpscaleForge.Core;
using UpscaleForge.Core.Hardware;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.App.ViewModels;

public partial class ToolViewModel : ObservableObject
{
    readonly ToolsViewModel _owner;
    public ToolStatus Status { get; }

    public ToolViewModel(ToolStatus status, ToolsViewModel owner)
    {
        Status = status;
        _owner = owner;
        Refresh();
    }

    public string Name => Status.Definition.Name;
    public string Category => Status.Definition.Category.ToString();
    public string Notes => Status.Definition.Notes;
    public bool Optional => Status.Definition.Optional;

    [ObservableProperty] private string _installed = "";
    [ObservableProperty] private string _latest = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private double _progress;
    [ObservableProperty] private bool _working;
    [ObservableProperty] private bool _updateAvailable;
    [ObservableProperty] private bool _canRollback;
    [ObservableProperty] private string _actionLabel = "Install";

    public void Refresh()
    {
        var i = Status.Installed;
        Installed = i is null ? "not installed" : i.Version;
        Latest = Status.Latest?.Version ?? "-";
        UpdateAvailable = Status.UpdateAvailable || (i is null && Status.Latest is null);
        ActionLabel = i is null ? "Install" : Status.UpdateAvailable ? "Update" : "Reinstall";
        CanRollback = ToolManager.CanRollback(Status.Definition);
        if (!Working) Message = Status.Error ?? (Status.UpdateAvailable && i is not null ? "Update available" : "");
    }

    [RelayCommand]
    public async Task InstallAsync()
    {
        if (Working) return;
        Working = true;
        Message = "Starting...";
        try
        {
            var progress = new Progress<InstallProgress>(p =>
            {
                Message = p.Stage;
                Progress = p.Fraction * 100;
            });
            await Task.Run(() => _owner.Manager.InstallAsync(Status, progress, CancellationToken.None));
            Status.Error = null;
            Message = "Installed " + Status.Installed?.Version;
        }
        catch (Exception ex) { Message = "Failed: " + ex.Message; }
        finally
        {
            Working = false;
            var msg = Message;
            Refresh();
            Message = msg;
            _owner.UpdateSummary();
        }
    }

    [RelayCommand]
    private void Rollback()
    {
        ToolManager.Rollback(Status.Definition);
        Status.Installed = ToolManager.GetInstalled(Status.Definition);
        Refresh();
        _owner.UpdateSummary();
        Message = "Restored previous version";
    }

    [RelayCommand]
    private void OpenFolder()
    {
        var dir = ToolManager.FolderOf(Status.Definition);
        if (Directory.Exists(dir)) MainViewModel.Ui?.OpenPath(dir);
    }

    [RelayCommand]
    private void OpenHomepage()
    {
        var url = Status.Latest?.PageUrl is { Length: > 0 } u ? u : Status.Definition.Homepage;
        if (url.Length > 0) MainViewModel.Ui?.OpenPath(url);
    }
}

public partial class ToolsViewModel : ObservableObject
{
    readonly MainViewModel _main;
    public ToolManager Manager => _main.Tools;
    public ObservableCollection<ToolViewModel> Items { get; } = [];

    [ObservableProperty] private bool _checking;
    [ObservableProperty] private string _summary = "";

    public string HardwareSummary => SystemHardware.Summary;
    public string BuildChoice =>
        OperatingSystem.IsWindows()
            ? "Windows x64: static FFmpeg build (BtbN); the ncnn engines run on any Vulkan GPU; PyTorch uses CUDA on NVIDIA cards."
            : "Apple Silicon: native arm64 FFmpeg; the ncnn engines are universal builds that run on the GPU through Vulkan (MoltenVK on Metal).";
    public string ToolsFolder => AppPaths.Tools;

    public ToolsViewModel(MainViewModel main)
    {
        _main = main;
        foreach (var s in Manager.GetStatuses()) Items.Add(new ToolViewModel(s, this));
        UpdateSummary();
    }

    int ToolUpdates => Items.Count(i => i.Status.IsInstalled && i.Status.UpdateAvailable);

    internal void UpdateSummary()
    {
        int installed = Items.Count(i => i.Status.IsInstalled);
        int updates = ToolUpdates;
        Summary = $"{installed} of {Items.Count} installed" + (updates > 0 ? $", {updates} update(s) available" : "");
        OnPropertyChanged(nameof(TabHeader));
        _main.Upscale?.RefreshEngineWarning();
        // Models copied in (or downloaded) before Python was installed are inspected once it is.
        if (ToolManager.PathOf(ToolCatalog.Python) is not null)
            _ = Task.Run(() => UpscaleForge.Core.Engines.ModelLibrary.ScanAsync(null, CancellationToken.None));
    }

    /// <summary>"Tools" or "Tools (2)" when updates are waiting.</summary>
    public string TabHeader => ToolUpdates > 0 ? $"Tools ({ToolUpdates})" : "Tools";

    [RelayCommand]
    private Task Check() => CheckAsync(onlyIfStale: false);

    public async Task CheckAsync(bool onlyIfStale)
    {
        if (Checking || (onlyIfStale && Manager.CacheIsFresh)) return;
        Checking = true;
        _main.Status = "Checking for tool updates...";
        try
        {
            var statuses = Items.Select(i => i.Status).ToList();
            await Task.Run(() => Manager.CheckAllAsync(statuses, CancellationToken.None));
            int t = ToolUpdates;
            _main.Status = t == 0 ? "Tools are up to date." : $"{t} tool update(s) available. Open the Tools tab to update.";
        }
        catch (Exception ex) { _main.Status = "Update check failed: " + ex.Message; }
        finally
        {
            Checking = false;
            foreach (var i in Items) i.Refresh();
            UpdateSummary();
        }
    }

    /// <summary>Installs everything missing (required tools) and updates everything installed.</summary>
    [RelayCommand]
    private async Task UpdateAll()
    {
        if (!Manager.CacheIsFresh) await CheckAsync(false);
        var targets = Items.Where(i => (i.Status.IsInstalled && i.Status.UpdateAvailable) || (!i.Status.IsInstalled && !i.Optional)).ToList();
        if (targets.Count == 0) { _main.Status = "Everything is up to date."; return; }
        using var gate = new SemaphoreSlim(3);
        await Task.WhenAll(targets.Select(async t =>
        {
            await gate.WaitAsync();
            try { await t.InstallAsync(); } finally { gate.Release(); }
        }));
        UpdateSummary();
        _main.Status = "Tools updated.";
    }

    [RelayCommand]
    private void OpenToolsFolder() => MainViewModel.Ui?.OpenPath(AppPaths.Tools);
}
