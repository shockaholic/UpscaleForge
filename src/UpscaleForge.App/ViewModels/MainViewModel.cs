using CommunityToolkit.Mvvm.ComponentModel;
using UpscaleForge.Core;
using UpscaleForge.Core.Hardware;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.App.ViewModels;

/// <summary>Window-level services provided by the view (file pickers, opening files).</summary>
public interface IUiServices
{
    Task<IReadOnlyList<string>> PickOpenFilesAsync(string title);
    Task<string?> PickFolderAsync(string title);
    void OpenPath(string path);
    void RevealInFinder(string path);
}

public partial class MainViewModel : ObservableObject
{
    public AppSettings Settings { get; }
    public ToolManager Tools { get; }

    public UpscaleViewModel Upscale { get; }
    public ToolsViewModel ToolsView { get; }
    public SettingsViewModel SettingsView { get; }

    public static IUiServices? Ui { get; set; }

    [ObservableProperty] private string _status = "Ready";
    [ObservableProperty] private int _selectedTab;

    public string HardwareSummary => MacHardware.Summary;

    public MainViewModel()
    {
        Settings = AppSettings.Load();
        Tools = new ToolManager(Settings);

        Upscale = new UpscaleViewModel(this);
        ToolsView = new ToolsViewModel(this);
        SettingsView = new SettingsViewModel(this);

        // First run: send the user to Tools when nothing is installed yet.
        if (ToolManager.PathOf(ToolCatalog.FFmpeg) is null) SelectedTab = 1;
        if (Settings.CheckToolUpdatesOnStart) _ = ToolsView.CheckAsync(onlyIfStale: true);
    }

    public void OnShutdown()
    {
        Upscale.OnShutdown();
        Settings.Save();
    }
}
