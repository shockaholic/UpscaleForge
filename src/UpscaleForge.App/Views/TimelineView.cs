using System.Collections;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace UpscaleForge.App.Views;

/// <summary>
/// The player's timeline: a time ruler, a strip of thumbnails, the playhead (click or drag anywhere to scrub), the
/// selected preview's section and, faintly, the section a new preview would cover from the playhead.
/// </summary>
public sealed class TimelineView : Control
{
    public static readonly StyledProperty<long> TotalProperty = AvaloniaProperty.Register<TimelineView, long>(nameof(Total), 1);
    public static readonly StyledProperty<long> CurrentProperty =
        AvaloniaProperty.Register<TimelineView, long>(nameof(Current), defaultBindingMode: BindingMode.TwoWay);
    public static readonly StyledProperty<double> FpsProperty = AvaloniaProperty.Register<TimelineView, double>(nameof(Fps), 25);
    public static readonly StyledProperty<IList?> ThumbnailsProperty = AvaloniaProperty.Register<TimelineView, IList?>(nameof(Thumbnails));
    public static readonly StyledProperty<int> ThumbnailVersionProperty = AvaloniaProperty.Register<TimelineView, int>(nameof(ThumbnailVersion));
    public static readonly StyledProperty<long> RangeStartProperty = AvaloniaProperty.Register<TimelineView, long>(nameof(RangeStart), -1);
    public static readonly StyledProperty<long> RangeEndProperty = AvaloniaProperty.Register<TimelineView, long>(nameof(RangeEnd), -1);
    public static readonly StyledProperty<long> PendingLengthProperty = AvaloniaProperty.Register<TimelineView, long>(nameof(PendingLength));

    public long Total { get => GetValue(TotalProperty); set => SetValue(TotalProperty, value); }
    public long Current { get => GetValue(CurrentProperty); set => SetValue(CurrentProperty, value); }
    public double Fps { get => GetValue(FpsProperty); set => SetValue(FpsProperty, value); }
    public IList? Thumbnails { get => GetValue(ThumbnailsProperty); set => SetValue(ThumbnailsProperty, value); }
    public int ThumbnailVersion { get => GetValue(ThumbnailVersionProperty); set => SetValue(ThumbnailVersionProperty, value); }
    public long RangeStart { get => GetValue(RangeStartProperty); set => SetValue(RangeStartProperty, value); }
    public long RangeEnd { get => GetValue(RangeEndProperty); set => SetValue(RangeEndProperty, value); }
    public long PendingLength { get => GetValue(PendingLengthProperty); set => SetValue(PendingLengthProperty, value); }

    static TimelineView()
    {
        AffectsRender<TimelineView>(TotalProperty, CurrentProperty, FpsProperty, ThumbnailsProperty, ThumbnailVersionProperty,
            RangeStartProperty, RangeEndProperty, PendingLengthProperty);
        FocusableProperty.OverrideDefaultValue<TimelineView>(true);
    }

    const double Ruler = 18, Pad = 8;
    bool _dragging;

    static readonly IBrush Strip = new SolidColorBrush(Color.FromRgb(28, 28, 32));
    static readonly IBrush Tick = new SolidColorBrush(Color.FromArgb(140, 160, 160, 170));
    static readonly IBrush Pending = new SolidColorBrush(Color.FromArgb(50, 255, 255, 255));
    static readonly IPen PendingPen = new Pen(new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)), 1, DashStyle.Dash);

    IBrush Accent => this.TryFindResource("SystemAccentColor", ActualThemeVariant, out var c) && c is Color col
        ? new SolidColorBrush(col) : Brushes.DodgerBlue;

    double Width0 => Math.Max(1, Bounds.Width - 2 * Pad);
    double X(long frame) => Pad + Width0 * frame / Math.Max(1, Total - 1);

    public override void Render(DrawingContext ctx)
    {
        var accent = Accent;
        double h = Bounds.Height, top = Ruler, stripH = h - Ruler - 2;
        var strip = new Rect(Pad, top, Width0, stripH);
        ctx.FillRectangle(Strip, strip, 4);

        // thumbnails, cropped to fill their cells
        if (Thumbnails is { Count: > 0 } thumbs)
        {
            double cw = Width0 / thumbs.Count;
            using (ctx.PushClip(new RoundedRect(strip, 4)))
                for (int i = 0; i < thumbs.Count; i++)
                {
                    if (thumbs[i] is not Bitmap b) continue;
                    var cell = new Rect(Pad + i * cw, top, cw + 0.5, stripH);
                    double sw = b.PixelSize.Width, sh = b.PixelSize.Height, want = cell.Width / cell.Height;
                    var src = sw / sh > want ? new Rect((sw - sh * want) / 2, 0, sh * want, sh) : new Rect(0, (sh - sw / want) / 2, sw, sw / want);
                    ctx.DrawImage(b, src, cell);
                }
        }

        // ruler: ticks and times
        double fps = Math.Max(1e-6, Fps), seconds = Total / fps;
        double[] steps = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200];
        double step = steps.FirstOrDefault(s => seconds / s <= Math.Max(2, Width0 / 90), 7200);
        for (double t = 0; t <= seconds + 1e-9; t += step)
        {
            double x = Pad + Width0 * Math.Min(1, t / Math.Max(1e-6, seconds));
            ctx.FillRectangle(Tick, new Rect(x, Ruler - 6, 1, 6));
            var ft = Text(Format(t), 10.5, Tick);
            if (x + 3 + ft.Width < Bounds.Width) ctx.DrawText(ft, new Point(x + 3, 0));
        }

        // section a new preview would cover, then the selected preview's section
        if (PendingLength > 0 && Total > 1)
        {
            long s = Math.Clamp(Current, 0, Math.Max(0, Total - PendingLength));
            var r = new Rect(X(s), top, Math.Max(2, X(Math.Min(Total - 1, s + PendingLength)) - X(s)), stripH);
            ctx.DrawRectangle(Pending, PendingPen, r);
        }
        if (RangeStart >= 0 && RangeEnd > RangeStart)
        {
            var r = new Rect(X(RangeStart), top, Math.Max(2, X(Math.Min(Total - 1, RangeEnd)) - X(RangeStart)), stripH);
            ctx.FillRectangle(new SolidColorBrush(((ISolidColorBrush)accent).Color, 0.28), r);
            ctx.FillRectangle(accent, new Rect(r.X, top, r.Width, 3));
        }

        // playhead
        double px = X(Math.Clamp(Current, 0, Math.Max(0, Total - 1)));
        ctx.FillRectangle(accent, new Rect(px - 1, Ruler - 4, 2, h - Ruler + 4));
        var head = new StreamGeometry();
        using (var g = head.Open())
        {
            g.BeginFigure(new Point(px - 6, Ruler - 10), true);
            g.LineTo(new Point(px + 6, Ruler - 10));
            g.LineTo(new Point(px, Ruler - 2));
            g.EndFigure(true);
        }
        ctx.DrawGeometry(accent, null, head);
    }

    static FormattedText Text(string s, double size, IBrush brush) =>
        new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, size, brush);

    static string Format(double t)
    {
        var ts = TimeSpan.FromSeconds(Math.Round(t));
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
    }

    void SeekTo(Point p)
    {
        double f = Math.Clamp((p.X - Pad) / Width0, 0, 1);
        Current = (long)Math.Round(f * Math.Max(0, Total - 1));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        _dragging = true;
        e.Pointer.Capture(this);
        SeekTo(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragging) SeekTo(e.GetPosition(this));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _dragging = false;
        e.Pointer.Capture(null);
    }
}
