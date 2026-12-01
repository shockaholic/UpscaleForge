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
        _checkToolUpdatesOnStart = s.CheckToolUpdatesOnStart;
    }

    [ObservableProperty] private string _tempDirectory;
    [ObservableProperty] private string _gitHubToken;
    [ObservableProperty] private bool _checkToolUpdatesOnStart;

    public string DataFolder => AppPaths.Root;
    public string TempInUse => _main.Settings.ResolveTemp();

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
        s.CheckToolUpdatesOnStart = CheckToolUpdatesOnStart;
        s.Save();
        OnPropertyChanged(nameof(TempInUse));
        _main.Status = "Settings saved. A new GitHub token is used after a restart.";
    }
}
