using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using UpscaleForge.Core;
using UpscaleForge.Core.Engines;
using UpscaleForge.Core.Tools;

namespace UpscaleForge.App.ViewModels;

/// <summary>One OpenModelDB entry in the browser list.</summary>
public partial class CatalogItemViewModel : ObservableObject
{
    public OmdbModel Model { get; }
    readonly IReadOnlyDictionary<string, string> _tagNames;

    public CatalogItemViewModel(OmdbModel model, IReadOnlyDictionary<string, string> tagNames)
    {
        Model = model;
        _tagNames = tagNames;
    }

    public string Name => Model.Name;
    public string Id => Model.Id;
    public string Line => $"{Model.Scale}x · {Model.ArchitectureName} · {Model.Author}";
    public string TagsText => string.Join(", ", Model.Tags.Select(t => _tagNames.TryGetValue(t, out var n) ? n : t));
    public string SizeText => Model.DownloadSize > 0 ? $"{Model.DownloadSize / 1e6:0.#} MB" : "";
    public string Meta => string.Join(" · ", new[]
    {
        Model.Author.Length > 0 ? "by " + Model.Author : "", Model.License.Length > 0 ? Model.License : "no license given", Model.Date,
    }.Where(s => s.Length > 0));
    public string ArchText => $"{Model.ArchitectureName}, {Model.Scale}x" + (Model.SizeTags.Count > 0 ? $" ({string.Join(", ", Model.SizeTags)})" : "")
                              + (SizeText.Length > 0 ? $", {SizeText}" : "");
    public string? Unsupported => Model.Unsupported;
    public bool BrowserOnly => Model.Unsupported is null && Model.DownloadUrl is null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status), nameof(CanDownload))]
    private bool _installed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status), nameof(CanDownload))]
    private bool _downloading;

    [ObservableProperty] private double _progress;
    [ObservableProperty] private string _message = "";

    public bool CanDownload => !Installed && !Downloading && Model.Unsupported is null && Model.DownloadUrl is not null;

    public string Status =>
        Installed ? "Installed"
        : Downloading ? "Downloading…"
        : Model.Unsupported is not null ? "Not supported"
        : Model.DownloadUrl is null ? "Browser only"
        : SizeText;
}

public sealed class LocalModelViewModel(LocalModel model)
{
    public LocalModel Model { get; } = model;
    public string Name => Model.DisplayName;
    public string FileName => Model.FileName;
    public string Summary => $"{Model.Summary} · {Model.Size / 1e6:0.#} MB";
    public bool Usable => Model.Usable;
}

/// <summary>
/// The Models tab: the OpenModelDB catalog (search, filter, download) and the models installed in the Models folder.
/// </summary>
public partial class ModelsViewModel : ObservableObject
{
    const string Any = "Any";
    readonly MainViewModel _main;
    List<CatalogItemViewModel> _all = [];
    OmdbCatalog? _catalog;
    bool _loaded;

    public ModelsViewModel(MainViewModel main)
    {
        _main = main;
        ModelLibrary.Changed += () => Dispatcher.UIThread.Post(RefreshInstalled);
        RefreshInstalled();
    }

    // ------------------------------------------------------------------ catalog

    public ObservableCollection<CatalogItemViewModel> Filtered { get; } = [];
    public ObservableCollection<string> ScaleFilters { get; } = [Any];
    public ObservableCollection<string> ArchFilters { get; } = [Any];
    public ObservableCollection<string> TagFilters { get; } = [Any];

    [ObservableProperty] private string _search = "";
    [ObservableProperty] private string _scaleFilter = Any;
    [ObservableProperty] private string _archFilter = Any;
    [ObservableProperty] private string _tagFilter = Any;
    [ObservableProperty] private bool _onlyRunnable = true;
    [ObservableProperty] private bool _onlyDirect;
    [ObservableProperty] private bool _loading;
    [ObservableProperty] private string _catalogStatus = "The OpenModelDB catalog loads when this tab opens.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private CatalogItemViewModel? _selected;

    public bool HasSelection => Selected is not null;

    partial void OnSearchChanged(string value) => ApplyFilter();
    partial void OnScaleFilterChanged(string value) => ApplyFilter();
    partial void OnArchFilterChanged(string value) => ApplyFilter();
    partial void OnTagFilterChanged(string value) => ApplyFilter();
    partial void OnOnlyRunnableChanged(bool value) => ApplyFilter();
    partial void OnOnlyDirectChanged(bool value) => ApplyFilter();

    /// <summary>Called when the tab is shown; loads the catalog once (from the day-old cache when there is one).</summary>
    public void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        _ = LoadAsync(false);
        if (ToolManager.PathOf(ToolCatalog.Python) is not null)
            _ = Task.Run(() => ModelLibrary.ScanAsync(null, CancellationToken.None));
    }

    [RelayCommand]
    private Task Refresh() => LoadAsync(true);

    async Task LoadAsync(bool refresh)
    {
        Loading = true;
        CatalogStatus = "Loading the OpenModelDB catalog…";
        try
        {
            _catalog = await Task.Run(() => OpenModelDb.LoadAsync(refresh, CancellationToken.None));
            _all = _catalog.Models.OrderByDescending(m => m.Date, StringComparer.Ordinal)
                .Select(m => new CatalogItemViewModel(m, _catalog.Tags)).ToList();

            var scale = ScaleFilter; var arch = ArchFilter; var tag = TagFilter;
            Reset(ScaleFilters, _all.Select(i => i.Model.Scale).Distinct().Order().Select(s => $"{s}x"));
            Reset(ArchFilters, _all.Select(i => i.Model.ArchitectureName).Distinct().Order(StringComparer.OrdinalIgnoreCase));
            Reset(TagFilters, _all.SelectMany(i => i.Model.Tags).Distinct()
                .Select(t => _catalog.Tags.TryGetValue(t, out var n) ? n : t).Distinct().Order(StringComparer.OrdinalIgnoreCase));
            ScaleFilter = ScaleFilters.Contains(scale) ? scale : Any;
            ArchFilter = ArchFilters.Contains(arch) ? arch : Any;
            TagFilter = TagFilters.Contains(tag) ? tag : Any;
            MarkInstalled();
            ApplyFilter();
        }
        catch (Exception ex)
        {
            CatalogStatus = "Could not load the OpenModelDB catalog: " + ex.Message;
        }
        finally { Loading = false; }
    }

    static void Reset(ObservableCollection<string> target, IEnumerable<string> values)
    {
        target.Clear();
        target.Add(Any);
        foreach (var v in values) target.Add(v);
    }

    void ApplyFilter()
    {
        if (_catalog is null) return;
        var words = Search.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string? tagId = TagFilter == Any ? null
            : _catalog.Tags.FirstOrDefault(kv => kv.Value == TagFilter).Key ?? TagFilter;
        var keep = Selected;
        var list = _all.Where(i =>
            (!OnlyRunnable || i.Model.Unsupported is null)
            && (!OnlyDirect || i.Model.DownloadUrl is not null)
            && (ScaleFilter == Any || $"{i.Model.Scale}x" == ScaleFilter)
            && (ArchFilter == Any || i.Model.ArchitectureName == ArchFilter)
            && (tagId is null || i.Model.Tags.Contains(tagId))
            && words.All(w => i.Model.SearchText.Contains(w))).ToList();
        Filtered.Clear();
        foreach (var i in list) Filtered.Add(i);
        Selected = keep is not null && list.Contains(keep) ? keep : list.FirstOrDefault();
        int runnable = _all.Count(i => i.Model.Unsupported is null);
        CatalogStatus = $"{list.Count} shown · {_all.Count} models on OpenModelDB, {runnable} run on the PyTorch engine · " +
                        $"catalog from {_catalog.FetchedUtc.ToLocalTime():g}";
    }

    void MarkInstalled()
    {
        var files = ModelLibrary.List();
        var ids = files.Select(f => f.Source?.Id).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stems = files.Select(f => Path.GetFileNameWithoutExtension(f.FileName)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var i in _all) i.Installed = ids.Contains(i.Id) || stems.Contains(i.Id);
    }

    [RelayCommand]
    private async Task Download(CatalogItemViewModel? item)
    {
        item ??= Selected;
        if (item is null || !item.CanDownload) return;
        if (ToolManager.PathOf(ToolCatalog.Python) is null)
        {
            item.Message = "Install \"Python + PyTorch\" in the Tools tab first (it checks every model after download).";
            return;
        }
        item.Downloading = true;
        item.Message = "";
        item.Progress = 0;
        var progress = new Progress<(long Done, long Total)>(p =>
            item.Progress = p.Total > 0 ? p.Done * 100.0 / p.Total : 0);
        try
        {
            var file = await Task.Run(() => OpenModelDb.DownloadAsync(item.Model, progress, CancellationToken.None));
            item.Installed = true;
            item.Message = $"Saved as {file}.";
            _main.Status = $"Downloaded {item.Name}.";
            _main.Upscale.RefreshModels();
        }
        catch (Exception ex)
        {
            item.Message = ex.Message;
            _main.Status = $"Download of {item.Name} failed.";
        }
        finally { item.Downloading = false; }
    }

    // ------------------------------------------------------------------ add from link

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddFromLinkCommand))]
    private string _link = "";
    [ObservableProperty] private string _linkMessage = "";
    [ObservableProperty] private bool _linkBusy;
    [ObservableProperty] private double _linkProgress;

    bool CanAddFromLink() => !string.IsNullOrWhiteSpace(Link) && !LinkBusy;

    /// <summary>An openmodeldb.info page (catalog entry, checksum verified) or a direct model file link.</summary>
    [RelayCommand(CanExecute = nameof(CanAddFromLink))]
    private async Task AddFromLink()
    {
        if (ToolManager.PathOf(ToolCatalog.Python) is null)
        {
            LinkMessage = "Install \"Python + PyTorch\" in the Tools tab first (it checks every model after download).";
            return;
        }
        LinkBusy = true;
        AddFromLinkCommand.NotifyCanExecuteChanged();
        LinkProgress = 0;
        LinkMessage = "Looking up the link…";
        try
        {
            var model = await Task.Run(() => OpenModelDb.ResolveLinkAsync(Link, CancellationToken.None));
            if (model.Unsupported is { } why) { LinkMessage = $"{model.Name}: not supported ({why})."; return; }
            if (model.DownloadUrl is null)
            {
                LinkMessage = $"{model.Name} is only on a site that needs a browser. Open {model.ManualUrl}, download it there and use Add files….";
                return;
            }
            var item = _all.FirstOrDefault(i => i.Model.LinkUrl is null && i.Id == model.Id);
            if (item is not null) { Search = ""; Selected = item; }
            LinkMessage = $"Downloading {model.Name}…";
            var progress = new Progress<(long Done, long Total)>(p => LinkProgress = p.Total > 0 ? p.Done * 100.0 / p.Total : 0);
            var file = await Task.Run(() => OpenModelDb.DownloadAsync(model, progress, CancellationToken.None));
            var local = ModelLibrary.Find(file);
            LinkMessage = local is { Usable: true }
                ? $"Added {file} ({local.Summary}). Select it under Installed and click Use for upscaling."
                : $"Saved {file}, but {local?.Summary ?? "it could not be checked"}.";
            if (item is not null) item.Installed = true;
            Link = "";
            _main.Status = $"Added {file}.";
            _main.Upscale.RefreshModels();
            SelectedInstalled = Installed.FirstOrDefault(m => m.FileName == file);
        }
        catch (Exception ex)
        {
            LinkMessage = ex.Message;
        }
        finally
        {
            LinkBusy = false;
            AddFromLinkCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand]
    private void OpenWebPage(CatalogItemViewModel? item)
    {
        item ??= Selected;
        if (item is not null) MainViewModel.Ui?.OpenPath(item.BrowserOnly ? item.Model.ManualUrl ?? item.Model.WebPage : item.Model.WebPage);
    }

    [RelayCommand]
    private void UseSelected()
    {
        if (Selected is not { Installed: true } item) return;
        var file = ModelLibrary.List().FirstOrDefault(f => string.Equals(f.Source?.Id, item.Id, StringComparison.OrdinalIgnoreCase)
                                                        || string.Equals(Path.GetFileNameWithoutExtension(f.FileName), item.Id, StringComparison.OrdinalIgnoreCase));
        if (file is not null) Use(file.FileName);
    }

    // ------------------------------------------------------------------ installed models

    public ObservableCollection<LocalModelViewModel> Installed { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasInstalledSelection))]
    private LocalModelViewModel? _selectedInstalled;

    public bool HasInstalledSelection => SelectedInstalled is not null;

    [ObservableProperty] private string _installedSummary = "";

    void RefreshInstalled()
    {
        var keep = SelectedInstalled?.FileName;
        Installed.Clear();
        foreach (var m in ModelLibrary.List()) Installed.Add(new LocalModelViewModel(m));
        SelectedInstalled = Installed.FirstOrDefault(m => m.FileName == keep);
        long bytes = Installed.Sum(m => m.Model.Size);
        InstalledSummary = Installed.Count == 0
            ? "No models yet. Download some from the catalog, or add .pth / .safetensors files."
            : $"{Installed.Count} model(s), {bytes / 1e9:0.00} GB in {AppPaths.Models}";
        MarkInstalled();
        _main.Upscale.RefreshModels();
    }

    [RelayCommand]
    private void UseInstalled()
    {
        if (SelectedInstalled is { Usable: true } m) Use(m.FileName);
        else if (SelectedInstalled is { } bad) _main.Status = $"{bad.FileName}: {bad.Model.Summary}";
    }

    void Use(string fileName)
    {
        _main.Upscale.SelectTorchModel(fileName);
        _main.SelectedTab = 0;
        _main.Status = $"PyTorch model {fileName} selected.";
    }

    [RelayCommand]
    private void DeleteInstalled()
    {
        if (SelectedInstalled is not { } m) return;
        try
        {
            ModelLibrary.Delete(m.FileName);
            _main.Status = $"Deleted {m.FileName}.";
        }
        catch (Exception ex) { _main.Status = "Delete failed: " + ex.Message; }
    }

    public string RevealLabel => OperatingSystem.IsWindows() ? "Show in Explorer" : "Show in Finder";

    [RelayCommand]
    private void RevealInstalled()
    {
        if (SelectedInstalled is { } m) MainViewModel.Ui?.RevealInFinder(m.Model.Path);
        else MainViewModel.Ui?.OpenPath(AppPaths.Models);
    }

    [RelayCommand]
    private async Task AddModelFiles()
    {
        if (MainViewModel.Ui is null) return;
        var files = await MainViewModel.Ui.PickModelFilesAsync();
        int added = 0;
        foreach (var f in files.Where(ModelLibrary.IsModelFile))
        {
            var target = Path.Combine(AppPaths.Models, Path.GetFileName(f));
            if (Path.GetFullPath(f) == target) continue;
            File.Copy(f, target, true);
            added++;
        }
        if (added == 0) return;
        _main.Status = $"Added {added} model file(s); checking them…";
        ModelLibrary.NotifyChanged();
        if (ToolManager.PathOf(ToolCatalog.Python) is null)
        {
            _main.Status = "Added. Install \"Python + PyTorch\" in the Tools tab to check and use them.";
            return;
        }
        await Task.Run(() => ModelLibrary.ScanAsync(null, CancellationToken.None));
        _main.Status = $"Added {added} model file(s).";
    }

    [RelayCommand]
    private Task Rescan() => Task.Run(() => ModelLibrary.ScanAsync(null, CancellationToken.None));
}

public static class Converters
{
    public static readonly Avalonia.Data.Converters.IValueConverter WebButtonLabel =
        new Avalonia.Data.Converters.FuncValueConverter<bool, string>(browserOnly => browserOnly ? "Open download page" : "Web page");
}
