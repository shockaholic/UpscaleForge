using CommunityToolkit.Mvvm.ComponentModel;
using UpscaleForge.Core.Pipeline;

namespace UpscaleForge.App.ViewModels;

/// <summary>The film grain card: a look and an amount, with every value of the look open for fine-tuning.</summary>
public partial class UpscaleViewModel
{
    // Presets replace the object, so it is always read through the output settings.
    GrainSettings Grain => _output.Grain;

    public IReadOnlyList<GrainLook> GrainLooks => FilmGrain.Looks;

    public bool GrainEnabled
    {
        get => Grain.Enabled;
        set { if (Grain.Enabled != value) { Grain.Enabled = value; GrainModeChanged(); } }
    }

    public bool GrainOnly
    {
        get => Grain.Only;
        set { if (Grain.Only != value) { Grain.Only = value; GrainModeChanged(); } }
    }

    public GrainLook? SelectedGrainLook
    {
        get => FilmGrain.Get(Grain.Look);
        set { if (value is not null && value.Id != Grain.Look) { FilmGrain.ApplyLook(Grain, value.Id); GrainChanged(); } }
    }

    public double GrainAmount
    {
        get => Grain.Amount;
        set { int v = (int)Math.Round(value); if (Grain.Amount != v) { Grain.Amount = v; GrainChanged(); } }
    }

    public string GrainAmountLabel => $"{Grain.Amount}%";

    public decimal? GrainShadowStrength { get => (decimal)Grain.ShadowStrength; set => Tune(value, Grain.ShadowStrength, v => Grain.ShadowStrength = v); }
    public decimal? GrainMidStrength { get => (decimal)Grain.MidStrength; set => Tune(value, Grain.MidStrength, v => Grain.MidStrength = v); }
    public decimal? GrainHighlightStrength { get => (decimal)Grain.HighlightStrength; set => Tune(value, Grain.HighlightStrength, v => Grain.HighlightStrength = v); }
    public decimal? GrainShadowSize { get => (decimal)Grain.ShadowSize; set => Tune(value, Grain.ShadowSize, v => Grain.ShadowSize = v); }
    public decimal? GrainMidSize { get => (decimal)Grain.MidSize; set => Tune(value, Grain.MidSize, v => Grain.MidSize = v); }
    public decimal? GrainHighlightSize { get => (decimal)Grain.HighlightSize; set => Tune(value, Grain.HighlightSize, v => Grain.HighlightSize = v); }
    public decimal? GrainShadowMixStart { get => Grain.ShadowMixStart; set => Tune(value, Grain.ShadowMixStart, v => Grain.ShadowMixStart = (int)v); }
    public decimal? GrainShadowMixEnd { get => Grain.ShadowMixEnd; set => Tune(value, Grain.ShadowMixEnd, v => Grain.ShadowMixEnd = (int)v); }
    public decimal? GrainHighlightMixStart { get => Grain.HighlightMixStart; set => Tune(value, Grain.HighlightMixStart, v => Grain.HighlightMixStart = (int)v); }
    public decimal? GrainHighlightMixEnd { get => Grain.HighlightMixEnd; set => Tune(value, Grain.HighlightMixEnd, v => Grain.HighlightMixEnd = (int)v); }
    public decimal? GrainColor { get => Grain.Color; set => Tune(value, Grain.Color, v => Grain.Color = (int)v); }

    /// <summary>The pattern only; not part of a look.</summary>
    public decimal? GrainSeed { get => Grain.Seed; set { if (value is { } v && (int)v != Grain.Seed) { Grain.Seed = (int)v; OnPropertyChanged(); } } }

    /// <summary>A value changed by hand turns the look into "Custom". An emptied box (null) keeps the old value.</summary>
    void Tune(decimal? value, double current, Action<double> set)
    {
        if (value is not { } v || Math.Abs((double)v - current) < 1e-6) return;
        set((double)v);
        Grain.Look = FilmGrain.CustomLook;
        GrainChanged();
    }

    public string GrainNote => !Grain.Enabled ? "Off. Adds fine, moving noise after upscaling, so smooth, plastic-looking areas get a natural texture. It adds no detail."
        : FilmGrain.Get(Grain.Look).Description + " Amount: 100% is the look as designed, 50% is half as strong." + (Grain.Only
            ? " Files keep their size and only get grain: for videos and images that are already upscaled."
            : " Not sure? Make a preview with each look: one that changes only the grain reuses the upscaled frames, so it takes seconds.");

    void GrainChanged()
    {
        foreach (var name in GrainProperties) OnPropertyChanged(name);
    }

    static readonly string[] GrainProperties =
    [
        nameof(GrainEnabled), nameof(GrainOnly), nameof(SelectedGrainLook), nameof(GrainAmount), nameof(GrainAmountLabel), nameof(GrainNote),
        nameof(GrainShadowStrength), nameof(GrainMidStrength), nameof(GrainHighlightStrength),
        nameof(GrainShadowSize), nameof(GrainMidSize), nameof(GrainHighlightSize),
        nameof(GrainShadowMixStart), nameof(GrainShadowMixEnd), nameof(GrainHighlightMixStart), nameof(GrainHighlightMixEnd),
        nameof(GrainColor), nameof(GrainSeed),
    ];

    /// <summary>Grain only switches the engine card off, and a missing engine no longer matters.</summary>
    void GrainModeChanged()
    {
        GrainChanged();
        OnPropertyChanged(nameof(UpscaleControlsEnabled));
        RefreshEngineWarning();
    }
}
