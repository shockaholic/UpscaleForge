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
    Task<IReadOnlyList<string>> PickModelFilesAsync();
    void OpenPath(string path);
    void RevealInFinder(string path);
}

public partial class MainViewModel : ObservableObject
{
    public AppSettings Settings { get; }
    public ToolManager Tools { get; }

    public UpscaleViewModel Upscale { get; }
    public ModelsViewModel ModelsView { get; }
    public ToolsViewModel ToolsView { get; }
    public SettingsViewModel SettingsView { get; }

    public static IUiServices? Ui { get; set; }

    [ObservableProperty] private string _status = "Ready";
    [ObservableProperty] private int _selectedTab;

    public const int TabUpscale = 0, TabModels = 1, TabTools = 2, TabSettings = 3;

    partial void OnSelectedTabChanged(int value)
    {
        if (value == TabModels) ModelsView.EnsureLoaded();
        if (value == TabUpscale) Upscale.RefreshModels();
    }

    public string HardwareSummary => SystemHardware.Summary;
    public static string WindowTitle => "UpscaleForge " + AppVersion.Short;
    public static string VersionText => "UpscaleForge " + AppVersion.Full;

    public MainViewModel()
    {
        Settings = AppSettings.Load();
        Tools = new ToolManager(Settings);

        Upscale = new UpscaleViewModel(this);
        ModelsView = new ModelsViewModel(this);
        ToolsView = new ToolsViewModel(this);
        SettingsView = new SettingsViewModel(this);

        // First run: send the user to Tools when nothing is installed yet.
        if (ToolManager.PathOf(ToolCatalog.FFmpeg) is null) SelectedTab = TabTools;
        if (Settings.CheckToolUpdatesOnStart) _ = ToolsView.CheckAsync(onlyIfStale: true);
    }

    public void OnShutdown()
    {
        Upscale.OnShutdown();
        Settings.Save();
    }
}
