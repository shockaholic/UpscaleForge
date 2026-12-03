using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using UpscaleForge.App.ViewModels;

namespace UpscaleForge.App.Views;

/// <summary>
/// Draws the source frame and, when there is one, the processed frame in the same rectangle (pixel aspect applied):
/// one or the other, or split by a line you drag. Mouse wheel zooms around the pointer, dragging pans, double-click
/// toggles fit / 100 %. Magnified pixels are drawn as blocks, so interlacing combs stay visible.
/// </summary>
public sealed class FrameView : Control
{
    public static readonly StyledProperty<Bitmap?> OriginalProperty = AvaloniaProperty.Register<FrameView, Bitmap?>(nameof(Original));
    public static readonly StyledProperty<Bitmap?> ProcessedProperty = AvaloniaProperty.Register<FrameView, Bitmap?>(nameof(Processed));
    public static readonly StyledProperty<int> VersionProperty = AvaloniaProperty.Register<FrameView, int>(nameof(Version));
    public static readonly StyledProperty<CompareMode> ModeProperty = AvaloniaProperty.Register<FrameView, CompareMode>(nameof(Mode));
    public static readonly StyledProperty<double> PixelAspectProperty = AvaloniaProperty.Register<FrameView, double>(nameof(PixelAspect), 1);
    /// <summary>Display aspect (width / height) of the processed file; 0 = the source's. Differs after a resize to square pixels.</summary>
    public static readonly StyledProperty<double> ProcessedAspectProperty = AvaloniaProperty.Register<FrameView, double>(nameof(ProcessedAspect));

    public Bitmap? Original { get => GetValue(OriginalProperty); set => SetValue(OriginalProperty, value); }
    public Bitmap? Processed { get => GetValue(ProcessedProperty); set => SetValue(ProcessedProperty, value); }
    public int Version { get => GetValue(VersionProperty); set => SetValue(VersionProperty, value); }
    public CompareMode Mode { get => GetValue(ModeProperty); set => SetValue(ModeProperty, value); }
    public double PixelAspect { get => GetValue(PixelAspectProperty); set => SetValue(PixelAspectProperty, value); }
    public double ProcessedAspect { get => GetValue(ProcessedAspectProperty); set => SetValue(ProcessedAspectProperty, value); }

    static FrameView()
    {
        AffectsRender<FrameView>(OriginalProperty, ProcessedProperty, VersionProperty, ModeProperty, PixelAspectProperty, ProcessedAspectProperty);
        FocusableProperty.OverrideDefaultValue<FrameView>(true);
        ClipToBoundsProperty.OverrideDefaultValue<FrameView>(true);
    }

    double _zoom;            // screen units per reference pixel; 0 = fit
    Vector _pan;             // offset of the image centre from the view centre
    double _split = 0.5;     // split line, as a fraction of the image width
    Point _last;
    enum Drag { None, Pan, Split }
    Drag _drag;

    static readonly IBrush Back = new SolidColorBrush(Color.FromRgb(16, 16, 18));
    static readonly IPen SplitPen = new Pen(Brushes.White, 1.5);
    static readonly IBrush LabelBack = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0));

    /// <summary>The size the image is laid out at: the processed frame's when there is one, so both line up.</summary>
    Size Reference()
    {
        var o = Original;
        if (Processed is { } p)
        {
            // The processed file may have another pixel aspect (resized to square pixels): lay it out by its display shape.
            double da = ProcessedAspect > 0 ? ProcessedAspect
                : o is not null ? o.PixelSize.Width * Math.Max(0.1, PixelAspect) / o.PixelSize.Height
                : p.PixelSize.Width / (double)p.PixelSize.Height;
            return new Size(p.PixelSize.Height * da, p.PixelSize.Height);
        }
        if (o is null) return default;
        return new Size(o.PixelSize.Width * Math.Max(0.1, PixelAspect), o.PixelSize.Height);
    }

    double FitScale(Size r) => r.Width <= 0 ? 1 : Math.Min(Bounds.Width / r.Width, Bounds.Height / r.Height);
    double Scale(Size r) => _zoom > 0 ? _zoom : FitScale(r);

    Rect ImageRect()
    {
        var r = Reference();
        if (r.Width <= 0) return default;
        double s = Scale(r);
        var size = new Size(r.Width * s, r.Height * s);
        var centre = new Point(Bounds.Width / 2, Bounds.Height / 2) + (_zoom > 0 ? _pan : default);
        return new Rect(centre.X - size.Width / 2, centre.Y - size.Height / 2, size.Width, size.Height);
    }

    public override void Render(DrawingContext ctx)
    {
        ctx.FillRectangle(Back, new Rect(Bounds.Size));
        var rect = ImageRect();
        if (rect.Width <= 0) return;
        bool showProcessed = Processed is not null && Mode != CompareMode.Original;
        if (!showProcessed || Mode == CompareMode.Split || Processed is null) DrawBitmap(ctx, Original, rect);
        if (showProcessed && Mode == CompareMode.Processed) DrawBitmap(ctx, Processed, rect);
        if (showProcessed && Mode == CompareMode.Split)
        {
            double x = rect.X + rect.Width * _split;
            using (ctx.PushClip(new Rect(x, rect.Y, Math.Max(0, rect.Right - x), rect.Height))) DrawBitmap(ctx, Processed, rect);
            double top = Math.Max(rect.Y, 0), bottom = Math.Min(rect.Bottom, Bounds.Height);
            ctx.DrawLine(SplitPen, new Point(x, top), new Point(x, bottom));
            ctx.DrawEllipse(Brushes.White, null, new Point(x, (top + bottom) / 2), 7, 7);
            Label(ctx, "Source", new Point(Math.Max(6, x - 70), top + 6));
            Label(ctx, "Processed", new Point(x + 8, top + 6));
        }
        string zoom = _zoom > 0 ? $"{_zoom * 100:0}%" : "Fit";
        Label(ctx, zoom, new Point(Bounds.Width - 52, Bounds.Height - 26));
    }

    void DrawBitmap(DrawingContext ctx, Bitmap? bmp, Rect dest)
    {
        if (bmp is null) return;
        double perPixel = dest.Height / bmp.PixelSize.Height;
        var mode = perPixel >= 1.9 ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality;
        using (ctx.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = mode }))
            ctx.DrawImage(bmp, new Rect(0, 0, bmp.PixelSize.Width, bmp.PixelSize.Height), dest);
    }

    static void Label(DrawingContext ctx, string text, Point at)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, 11.5, Brushes.White);
        ctx.FillRectangle(LabelBack, new Rect(at.X - 4, at.Y - 2, ft.Width + 8, ft.Height + 4), 4);
        ctx.DrawText(ft, at);
    }

    bool NearSplit(Point p)
    {
        if (Processed is null || Mode != CompareMode.Split) return false;
        var rect = ImageRect();
        return Math.Abs(p.X - (rect.X + rect.Width * _split)) < 10 && p.Y >= rect.Y && p.Y <= rect.Bottom;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var p = e.GetPosition(this);
        if (e.ClickCount == 2) { ToggleZoom(p); e.Handled = true; return; }
        _drag = NearSplit(p) || (Processed is not null && Mode == CompareMode.Split && _zoom == 0) ? Drag.Split : Drag.Pan;
        _last = p;
        if (_drag == Drag.Split) MoveSplit(p);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        Cursor = _drag == Drag.Split || NearSplit(p) ? new Cursor(StandardCursorType.SizeWestEast)
            : _zoom > 0 ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
        if (_drag == Drag.Split) MoveSplit(p);
        else if (_drag == Drag.Pan && _zoom > 0)
        {
            _pan += p - _last;
            _last = p;
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _drag = Drag.None;
        e.Pointer.Capture(null);
    }

    void MoveSplit(Point p)
    {
        var rect = ImageRect();
        if (rect.Width <= 0) return;
        _split = Math.Clamp((p.X - rect.X) / rect.Width, 0, 1);
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var r = Reference();
        if (r.Width <= 0) return;
        double fit = FitScale(r), old = Scale(r);
        double next = Math.Clamp(old * Math.Pow(1.2, e.Delta.Y), fit, 32);
        ZoomAround(e.GetPosition(this), old, next <= fit * 1.001 ? 0 : next);
        e.Handled = true;
    }

    void ToggleZoom(Point at)
    {
        var r = Reference();
        if (r.Width <= 0) return;
        // 100 % = one screen point per pixel of the larger (processed) frame.
        ZoomAround(at, Scale(r), _zoom > 0 ? 0 : 1);
    }

    void ZoomAround(Point at, double oldScale, double newZoom)
    {
        var r = Reference();
        var centre = new Point(Bounds.Width / 2, Bounds.Height / 2);
        if (newZoom <= 0) { _zoom = 0; _pan = default; InvalidateVisual(); return; }
        // Keep the image point under the pointer where it is.
        var imgCentre = centre + (_zoom > 0 ? _pan : default);
        var rel = (at - imgCentre) / oldScale;
        _zoom = newZoom;
        _pan = at - rel * newZoom - centre;
        InvalidateVisual();
    }
}
