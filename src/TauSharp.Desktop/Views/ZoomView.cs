using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using SkiaSharp;
using TauSharp.Desktop.Hosting;
using TauSharp.Ui;

namespace TauSharp.Desktop.Views;

/// <summary>Something that can be made larger and moved around. It fits the window until the user zooms.</summary>
public abstract class ZoomView : UserControl
{
    private const double Least = 0.05, Most = 16;
    private Point? _grip;
    private Vector _gripOffset;
    private bool _fits = true;

    protected ScrollViewer Scroll { get; } = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = true };
    public double Zoom { get; private set; } = 1;
    public event Action? ZoomChanged;

    protected ZoomView()
    {
        Content = Scroll;
        Scroll.SizeChanged += (_, _) => { if (_fits) Fit(); };
        Scroll.AddHandler(PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);
        Scroll.AddHandler(PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
        Scroll.AddHandler(PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel);
        Scroll.AddHandler(PointerReleasedEvent, (_, _) => _grip = null, RoutingStrategies.Tunnel);
    }

    /// <summary>The zoom at which everything that matters is in view.</summary>
    protected abstract double FitZoom(Size viewport);
    protected abstract void Resize();
    /// <summary>Whether the wheel zooms, or scrolls and zooms only with Ctrl.</summary>
    protected virtual bool WheelZooms => false;

    public void Fit() { if (Scroll.Bounds.Width > 0) { _fits = true; Set(FitZoom(Scroll.Bounds.Size), null); } }
    public void ZoomBy(double factor, Point? around = null) { _fits = false; Set(Zoom * factor, around); }
    public void ActualSize() { _fits = false; Set(1, null); }

    private void Set(double zoom, Point? around)
    {
        zoom = Math.Clamp(zoom, Least, Most);
        var ratio = zoom / Zoom;
        var at = around ?? new Point(Scroll.Viewport.Width / 2, _fits ? 0 : Scroll.Viewport.Height / 2);
        // What lies under the pointer stays there.
        var offset = new Vector((Scroll.Offset.X + at.X) * ratio - at.X, (Scroll.Offset.Y + at.Y) * ratio - at.Y);
        Zoom = zoom;
        Resize();
        Scroll.UpdateLayout();
        Scroll.Offset = offset;
        ZoomChanged?.Invoke();
    }

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!WheelZooms && !e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Meta)) return;
        ZoomBy(Math.Pow(1.2, e.Delta.Y), e.GetPosition(Scroll));
        e.Handled = true;
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(Scroll).Properties.IsLeftButtonPressed || e.Source is Visual v && v.GetType().Namespace == typeof(ScrollBar).Namespace) return;
        (_grip, _gripOffset) = (e.GetPosition(Scroll), Scroll.Offset);
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_grip is not { } from || !e.GetCurrentPoint(Scroll).Properties.IsLeftButtonPressed) return;
        Scroll.Offset = _gripOffset + (from - e.GetPosition(Scroll));
    }

    /// <summary>Scrolls by keyboard. Returns false when there is nothing to scroll in that direction.</summary>
    public bool ScrollBy(Key key)
    {
        var (o, page) = (Scroll.Offset, Scroll.Viewport.Height * 0.9);
        var next = key switch
        {
            Key.Up => o.WithY(o.Y - 60), Key.Down => o.WithY(o.Y + 60), Key.Left => o.WithX(o.X - 60), Key.Right => o.WithX(o.X + 60),
            Key.PageUp => o.WithY(o.Y - page), Key.PageDown or Key.Space => o.WithY(o.Y + page), Key.Home => o.WithY(0), Key.End => o.WithY(Scroll.Extent.Height), _ => o,
        };
        Scroll.Offset = next;
        return Scroll.Offset != o;
    }
}

/// <summary>A picture, moving if it is an animation.</summary>
public sealed class PictureView : ZoomView
{
    private const int MostPixels = 12_000;
    private readonly Image _image = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Size _size;
    private readonly Animation? _animation;
    private readonly DispatcherTimer _timer = new();

    private PictureView(Bitmap bitmap, Animation? animation)
    {
        (_animation, _size) = (animation, bitmap.PixelSize.ToSize(1));
        _image.Source = bitmap;
        RenderOptions.SetBitmapInterpolationMode(_image, BitmapInterpolationMode.HighQuality);
        Scroll.Content = _image;
        _timer.Tick += (_, _) => { _timer.Interval = _animation!.Next(); _image.InvalidateVisual(); };
    }

    /// <summary>Reads the file on another thread.</summary>
    public static async Task<PictureView> OpenAsync(byte[] data)
    {
        var (bitmap, animation) = await Task.Run(() =>
        {
            if (Animation.TryRead(data) is { } moving) return ((Bitmap)moving.Bitmap, moving);
            using var s = new MemoryStream(data);
            using var codec = SKCodec.Create(new SKMemoryStream(data)) ?? throw new InvalidDataException("This file is damaged or is not an image.");
            return (codec.Info.Width > MostPixels ? Bitmap.DecodeToWidth(s, MostPixels) : new Bitmap(s), (Animation?)null);
        });
        return new(bitmap, animation);
    }

    protected override bool WheelZooms => true;
    // One pixel of the picture is one of the screen, so that small text in it is sharp.
    private double PixelsPerUnit => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
    protected override double FitZoom(Size viewport) => Math.Min(1, Math.Min((viewport.Width - 48) / _size.Width, (viewport.Height - 48) / _size.Height) * PixelsPerUnit);
    protected override void Resize() => (_image.Width, _image.Height) = (_size.Width * Zoom / PixelsPerUnit, _size.Height * Zoom / PixelsPerUnit);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_animation is null) return;
        _timer.Interval = _animation.Next();
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer.Stop();
        _animation?.Dispose();
    }

    private sealed class Animation : IDisposable
    {
        private readonly SKCodec _codec;
        private readonly SKCodecFrameInfo[] _frames;
        private readonly SKImageInfo _info;
        private int _next;
        public WriteableBitmap Bitmap { get; }

        private Animation(SKCodec codec)
        {
            (_codec, _frames) = (codec, codec.FrameInfo);
            _info = new(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            Bitmap = new(new PixelSize(_info.Width, _info.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        }

        public static Animation? TryRead(byte[] data)
        {
            var codec = SKCodec.Create(new SKMemoryStream(data));
            if (codec is { FrameCount: > 1 } && (long)codec.Info.Width * codec.Info.Height < 20_000_000) return new(codec);
            codec?.Dispose();
            return null;
        }

        /// <summary>Draws the next frame over the last one and returns how long it stays.</summary>
        public TimeSpan Next()
        {
            var frame = _next;
            _next = (_next + 1) % _frames.Length;
            using (var target = Bitmap.Lock())
                // The bitmap holds the frame before, which is what most frames build on.
                _codec.GetPixels(_info, target.Address, target.RowBytes, _frames[frame].RequiredFrame == frame - 1 && frame > 0 ? new(frame, frame - 1) : new SKCodecOptions(frame));
            // Browsers show frames without a sensible time for a tenth of a second too.
            return TimeSpan.FromMilliseconds(_frames[frame].Duration is > 10 and var ms ? ms : 100);
        }

        public void Dispose() => _codec.Dispose();
    }
}

/// <summary>The pages of a PDF below each other. Only those near the visible part are drawn.</summary>
public sealed class PdfView : ZoomView
{
    private const double UnitsPerPoint = 96 / 72.0;
    private readonly PdfDocument _document;
    private readonly List<PageView> _pages;
    private readonly StackPanel _stack = new() { Spacing = 16, Margin = new(24), HorizontalAlignment = HorizontalAlignment.Center };

    private PdfView(PdfDocument document)
    {
        _document = document;
        _pages = [.. document.Pages.Select((_, i) => new PageView(i))];
        foreach (var p in _pages) { Avalonia.Automation.AutomationProperties.SetName(p, $"Page {p.Index + 1}"); _stack.Children.Add(p); }
        Scroll.Content = _stack;
        Scroll.ScrollChanged += (_, _) => Draw();
    }

    public static async Task<PdfView> OpenAsync(byte[] data) => new(await Task.Run(() => new PdfDocument(data)));

    public int PageCount => _pages.Count;
    public int Page => _pages.FindIndex(p => p.Bounds.Bottom + _stack.Margin.Top > Scroll.Offset.Y + Scroll.Viewport.Height / 3) is >= 0 and var i ? i + 1 : _pages.Count;
    internal int Drawn => _pages.Count(p => p.Source is not null);

    // On a wide screen, a page as wide as the window would be too large to read.
    protected override double FitZoom(Size viewport) => _pages.Count == 0 ? 1 : Math.Min(1.4, (viewport.Width - 72) / (_document.Pages.Max(p => p.Width) * UnitsPerPoint));

    protected override void Resize()
    {
        foreach (var p in _pages) (p.Width, p.Height) = (_document.Pages[p.Index].Width * UnitsPerPoint * Zoom, _document.Pages[p.Index].Height * UnitsPerPoint * Zoom);
        Dispatcher.UIThread.Post(Draw, DispatcherPriority.Loaded);
    }

    private void Draw()
    {
        var (top, height, scaling) = (Scroll.Offset.Y - _stack.Margin.Top, Scroll.Viewport.Height, TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
        if (height <= 0) return;
        foreach (var p in _pages)
        {
            if (p.Bounds.Bottom < top - height || p.Bounds.Top > top + 2 * height) { p.Clear(); continue; }
            p.Draw(_document, (int)Math.Clamp(p.Width * scaling, 1, 5000));
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        // Waits for a page that is being drawn.
        _ = Task.Run(_document.Dispose);
    }

    private sealed class PageView : Border
    {
        private readonly Image _image = new() { Stretch = Stretch.Fill };
        private int _wanted;
        public PageView(int index) => (Index, Child, Background) = (index, _image, Brushes.White);
        public int Index { get; }
        public IImage? Source => _image.Source;

        public void Clear() { _wanted = 0; _image.Source = null; }

        public async void Draw(PdfDocument document, int width)
        {
            if (_wanted == width) return;
            _wanted = width;
            // While someone keeps zooming, only the last size is worth drawing. Until then the old picture is stretched.
            if (_image.Source is not null) await Task.Delay(120);
            if (_wanted != width) return;
            var drawn = await Task.Run(() => document.Draw(Index, width));
            if (_wanted == width) _image.Source = drawn;
        }
    }
}
