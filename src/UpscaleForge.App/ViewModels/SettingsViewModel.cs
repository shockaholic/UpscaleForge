using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UpscaleForge.Core;

namespace UpscaleForge.App.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    readonly MainViewModel _main;

    public SettingsViewModel(MainViewModel main)
    {
        _main = main;
        var s = main.Settings;
        _tempDirectory = s.TempDirectory;
        _gitHubToken = s.GitHubToken;
        _vidzPath = s.VidzPath;
        Core.Pipeline.VidzBridge.CustomPath = s.VidzPath;
        _checkToolUpdatesOnStart = s.CheckToolUpdatesOnStart;
        _resumeQueueOnStart = s.ResumeQueueOnStart;
        RefreshJobs();
    }

    [ObservableProperty] private bool _resumeQueueOnStart;
    [ObservableProperty] private string _jobsSummary = "";

    /// <summary>Unfinished video jobs keep their segments in the temp folder until they finish or are deleted here.</summary>
    void RefreshJobs()
    {
        var dirs = Directory.Exists(_main.Settings.ResolveTemp())
            ? Directory.GetDirectories(_main.Settings.ResolveTemp(), "video-*") : [];
        long bytes = dirs.Sum(d => Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length));
        JobsSummary = dirs.Length == 0 ? "No unfinished video jobs."
            : $"{dirs.Length} unfinished video job(s) keep {bytes / 1e9:0.00} GB of finished segments for resuming.";
    }

    [RelayCommand]
    private void DeleteUnfinishedJobs()
    {
        if (_main.Upscale.IsRunning) { _main.Status = "Stop the queue first."; return; }
        foreach (var d in Directory.GetDirectories(_main.Settings.ResolveTemp(), "video-*"))
            try { Directory.Delete(d, true); } catch { }
        RefreshJobs();
        _main.Status = "Deleted the unfinished video jobs; those files start from the beginning next time.";
    }

    [ObservableProperty] private string _tempDirectory;
    [ObservableProperty] private string _gitHubToken;
    [ObservableProperty] private bool _checkToolUpdatesOnStart;

    [ObservableProperty] private string _vidzPath;

    public string DataFolder => AppPaths.Root;
    public string TempInUse => _main.Settings.ResolveTemp();
    public string TempWatermark => $"(default: {AppPaths.DefaultTemp})";
    public string VidzWatermark => Core.Pipeline.VidzBridge.FindVidz() is { } v && string.IsNullOrWhiteSpace(VidzPath)
        ? $"(found: {v})"
        : OperatingSystem.IsWindows() ? "path of Vidz.exe, for \"Send to Vidz\"" : "path of Vidz.app, for \"Send to Vidz\"";

    [RelayCommand]
    private async Task BrowseVidz()
    {
        if (MainViewModel.Ui is not { } ui) return;
        if (OperatingSystem.IsWindows())
        {
            if ((await ui.PickOpenFilesAsync("Vidz.exe")).FirstOrDefault() is { } exe) VidzPath = exe;
        }
        else if (await ui.PickFolderAsync("Vidz.app") is { } app) VidzPath = app;
    }

    [RelayCommand]
    private async Task BrowseTemp()
    {
        if (MainViewModel.Ui?.PickFolderAsync("Temp folder (needs room for two chunks of frames)") is { } t && await t is { } dir)
            TempDirectory = dir;
    }

    [RelayCommand]
    private void OpenDataFolder() => MainViewModel.Ui?.OpenPath(AppPaths.Root);

    [RelayCommand]
    private void Save()
    {
        var s = _main.Settings;
        s.TempDirectory = TempDirectory.Trim();
        s.GitHubToken = GitHubToken.Trim();
        s.VidzPath = VidzPath.Trim();
        Core.Pipeline.VidzBridge.CustomPath = s.VidzPath;
        s.CheckToolUpdatesOnStart = CheckToolUpdatesOnStart;
        s.ResumeQueueOnStart = ResumeQueueOnStart;
        s.Save();
        OnPropertyChanged(nameof(TempInUse));
        _main.Status = "Settings saved. A new GitHub token is used after a restart.";
    }
}
