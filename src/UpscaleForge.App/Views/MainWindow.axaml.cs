using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using UpscaleForge.App.ViewModels;
using Path = System.IO.Path;

namespace UpscaleForge.App.Views;

public partial class MainWindow : Window, IUiServices
{
    public MainWindow()
    {
        InitializeComponent();
        MainViewModel.Ui = this;
        AddHandler(DragDrop.DragOverEvent, (_, e) => e.DragEffects = DragDropEffects.Copy);
        AddHandler(DragDrop.DropEvent, OnDrop);
        // Double-clicking a file in the queue opens it in the player.
        QueueList.DoubleTapped += (_, _) =>
        {
            if (DataContext is MainViewModel { Upscale: { SelectedItem: not null } up }) up.ShowPlayer = true;
        };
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
        GrainExpander.IsExpanded = true;
        await Task.Delay(2500); // let probes and the tool check fill in
        // UPSCALEFORGE_SCREENSHOT_WAIT=60 waits that many seconds more (scans of files added on the command line).
        if (int.TryParse(Environment.GetEnvironmentVariable("UPSCALEFORGE_SCREENSHOT_WAIT"), out var wait) && wait > 0)
            await Task.Delay(wait * 1000);
        // UPSCALEFORGE_AUTOSTART=1 also runs the queue first (tests the UI's run loop end to end).
        if (Environment.GetEnvironmentVariable("UPSCALEFORGE_AUTOSTART") == "1")
            await vm.Upscale.StartCommand.ExecuteAsync(null);
        void Shot(string name)
        {
            var size = new Avalonia.PixelSize((int)Bounds.Width, (int)Bounds.Height);
            using var bmp = new Avalonia.Media.Imaging.RenderTargetBitmap(size);
            bmp.Render(this);
            bmp.Save($"{prefix}-{name}.png");
        }
        for (int tab = 0; tab < 4; tab++)
        {
            vm.SelectedTab = tab;
            await Task.Delay(tab == MainViewModel.TabModels ? 2500 : 700);
            Shot(tab.ToString());
        }
        // The list of grain looks opens in its own window, so it is rendered separately (only with grain on).
        vm.SelectedTab = 0;
        GrainLookBox.IsDropDownOpen = true;
        await Task.Delay(700);
        if (GrainLookBox.ContainerFromIndex(0) is { } look && Avalonia.VisualTree.VisualExtensions.GetVisualRoot(look) is Avalonia.Visual list && list != this
            && list.Bounds is { Width: >= 1, Height: >= 1 } lb)
        {
            using var bmp = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize((int)lb.Width, (int)lb.Height));
            bmp.Render(list);
            bmp.Save($"{prefix}-looks.png");
        }
        GrainLookBox.IsDropDownOpen = false;
        // UPSCALEFORGE_SCREENSHOT_PLAYER=<video>:<frame> also opens that file in the player at that frame and renders each
        // compare mode (with its newest preview), then plays two seconds and prints how far playback got.
        if (Environment.GetEnvironmentVariable("UPSCALEFORGE_SCREENSHOT_PLAYER") is { Length: > 0 } spec)
        {
            // <video>:<frame>[:preview] - with ":preview" the Preview button is pressed first (10 s from that frame).
            bool makePreview = spec.EndsWith(":preview");
            if (makePreview) spec = spec[..^":preview".Length];
            int colon = spec.LastIndexOf(':');
            var file = Path.GetFullPath(spec[..colon]);
            long frame = long.Parse(spec[(colon + 1)..]);
            vm.SelectedTab = 0;
            var up = vm.Upscale;
            up.AddPaths([file]);
            up.SelectedItem = up.Items.First(i => i.Path == file);
            up.ShowPlayer = true;
            var pl = up.Player;
            for (int i = 0; i < 100 && pl.Thumbnails.Any(t => t is null) | pl.Thumbnails.Count == 0; i++) await Task.Delay(100);
            pl.Seek(frame);
            await Task.Delay(800);
            if (makePreview)
            {
                var sw = Stopwatch.StartNew();
                await pl.MakePreviewCommand.ExecuteAsync(null);
                Console.WriteLine($"preview: {vm.Status} ({sw.Elapsed.TotalSeconds:0.0} s), {pl.CompareOptions.Count - 1} compare option(s)");
                await Task.Delay(800);
            }
            Console.WriteLine($"player: {pl.Title} | {pl.Details} | {pl.Timecode} | compare: {pl.SelectedCompare} | " +
                              $"frame {pl.OriginalFrame?.PixelSize} processed {pl.ProcessedFrame?.PixelSize}");
            foreach (var mode in Enum.GetValues<CompareMode>())
            {
                pl.CompareMode = mode;
                await Task.Delay(700);
                Shot("player-" + mode.ToString().ToLowerInvariant());
            }
            long before = pl.CurrentFrame;
            var clock = Stopwatch.StartNew();
            pl.TogglePlayCommand.Execute(null);
            await Task.Delay(2000);
            long during = pl.CurrentFrame;
            pl.TogglePlayCommand.Execute(null);
            Console.WriteLine($"playback: {during - before} frames in {clock.Elapsed.TotalSeconds:0.0} s (source {pl.Info?.Fps:0.###} fps)");
            await Task.Delay(800);
            Console.WriteLine($"after pause: {pl.Timecode} processed {pl.ProcessedFrame?.PixelSize}");
            Shot("player-paused");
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
        try
        {
            if (OperatingSystem.IsWindows()) Process.Start("explorer.exe", $"/select,\"{path}\"");
            else Process.Start("/usr/bin/open", ["-R", path]);
        }
        catch { }
    }
}
