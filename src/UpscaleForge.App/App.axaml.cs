using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using UpscaleForge.App.ViewModels;
using UpscaleForge.App.Views;

namespace UpscaleForge.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new MainViewModel();
            desktop.MainWindow = new MainWindow { DataContext = vm };
            desktop.ShutdownRequested += (_, _) => vm.OnShutdown();
            if (desktop.Args is { Length: > 0 } args) vm.Upscale.AddPaths(args);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
