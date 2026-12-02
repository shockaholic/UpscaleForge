using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using UpscaleForge.App.ViewModels;

namespace UpscaleForge.App.Views;

public partial class MainWindow : Window, IUiServices
{
    public MainWindow()
    {
        InitializeComponent();
        MainViewModel.Ui = this;
        AddHandler(DragDrop.DragOverEvent, (_, e) => e.DragEffects = DragDropEffects.Copy);
        AddHandler(DragDrop.DropEvent, OnDrop);
        if (Environment.GetEnvironmentVariable("UPSCALEFORGE_SCREENSHOT") is { Length: > 0 } shot)
            Opened += async (_, _) => await SaveScreenshotsAsync(shot);
        else
            Opened += (_, _) => (DataContext as MainViewModel)?.Upscale.AutoStartIfWanted();
    }

    /// <summary>
    /// UPSCALEFORGE_SCREENSHOT=/path/prefix renders every tab to prefix-0.png, prefix-1.png... and quits.
    /// Used by CI and for checking the layout without screen-recording permission.
    /// </summary>
    async Task SaveScreenshotsAsync(string prefix)
    {
        if (DataContext is not MainViewModel vm) return;
        // UPSCALEFORGE_SCREENSHOT_HEIGHT=1400 makes the window taller, to see the cards below the fold.
        if (int.TryParse(Environment.GetEnvironmentVariable("UPSCALEFORGE_SCREENSHOT_HEIGHT"), out var h) && h > 0) Height = h;
        await Task.Delay(2500); // let probes and the tool check fill in
        // UPSCALEFORGE_AUTOSTART=1 also runs the queue first (tests the UI's run loop end to end).
        if (Environment.GetEnvironmentVariable("UPSCALEFORGE_AUTOSTART") == "1")
            await vm.Upscale.StartCommand.ExecuteAsync(null);
        for (int tab = 0; tab < 4; tab++)
        {
            vm.SelectedTab = tab;
            await Task.Delay(tab == MainViewModel.TabModels ? 2500 : 700);
            var size = new Avalonia.PixelSize((int)Bounds.Width, (int)Bounds.Height);
            using var bmp = new Avalonia.Media.Imaging.RenderTargetBitmap(size);
            bmp.Render(this);
            bmp.Save($"{prefix}-{tab}.png");
        }
        Close();
    }

    void OnDrop(object? sender, DragEventArgs e)
    {
#pragma warning disable CS0618 // IDataObject API is fine on 11.3
        var paths = e.Data.GetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
#pragma warning restore CS0618
        if (paths is { Count: > 0 } && DataContext is MainViewModel vm)
        {
            vm.SelectedTab = 0;
            vm.Upscale.AddPaths(paths);
        }
    }

    public async Task<IReadOnlyList<string>> PickOpenFilesAsync(string title)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("Images and videos")
                {
                    Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp", "*.tga", "*.tif", "*.tiff", "*.heic", "*.gif",
                                "*.mp4", "*.mkv", "*.mov", "*.m4v", "*.avi", "*.webm", "*.ts", "*.m2ts", "*.mts", "*.mpg", "*.mpeg", "*.wmv", "*.flv", "*.vob", "*.y4m"],
                },
                FilePickerFileTypes.All,
            ],
        });
        return files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
    }

    public async Task<string?> PickFolderAsync(string title)
    {
        var dirs = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title });
        return dirs.FirstOrDefault()?.TryGetLocalPath();
    }

    public async Task<IReadOnlyList<string>> PickModelFilesAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Add PyTorch models",
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("PyTorch models") { Patterns = ["*.pth", "*.safetensors", "*.pt", "*.ckpt"] }],
        });
        return files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
    }

    public void OpenPath(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
    }

    public void RevealInFinder(string path)
    {
        try { Process.Start("/usr/bin/open", ["-R", path]); } catch { }
    }
}
