using CommunityToolkit.Mvvm.ComponentModel;
using UpscaleForge.Core.Media;

namespace UpscaleForge.App.ViewModels;

public enum ItemState { Waiting, Running, Done, Stopped, Failed }

public partial class QueueItemViewModel : ObservableObject
{
    public QueueItemViewModel(string path)
    {
        Path = path;
        Kind = MediaProbe.KindOf(path);
    }

    public string Path { get; }
    public string Name => System.IO.Path.GetFileName(Path);
    public MediaKind Kind { get; }
    public string KindLabel => Kind == MediaKind.Video ? "Video" : "Image";
    public bool IsVideo => Kind == MediaKind.Video;

    [ObservableProperty] private string _info = "";
    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _stage = "";
    [ObservableProperty] private string _outputPath = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateLabel), nameof(HasOutput), nameof(IsRunning))]
    private ItemState _state = ItemState.Waiting;

    public string StateLabel => State switch
    {
        ItemState.Stopped => IsVideo ? "Stopped (resumable)" : "Stopped",
        _ => State.ToString(),
    };

    public bool IsRunning => State == ItemState.Running;
    public bool HasOutput => State == ItemState.Done && OutputPath.Length > 0;

    /// <summary>Waiting, stopped (resumes from the last finished chunk) and failed items are picked up by Start.</summary>
    public bool IsPending => State is ItemState.Waiting or ItemState.Stopped or ItemState.Failed;
}
