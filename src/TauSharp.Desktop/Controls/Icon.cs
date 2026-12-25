using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace TauSharp.Desktop.Controls;

/// <summary>A stroked 24 x 24 icon from <c>Theme/Icons.axaml</c>, by name. It takes the inherited text color.</summary>
public sealed class Icon : Control
{
    public static readonly StyledProperty<string?> NameKeyProperty = AvaloniaProperty.Register<Icon, string?>(nameof(NameKey));
    public static readonly StyledProperty<double> SizeProperty = AvaloniaProperty.Register<Icon, double>(nameof(Size), 16);
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TextBlock.ForegroundProperty.AddOwner<Icon>();

    static Icon()
    {
        AffectsRender<Icon>(NameKeyProperty, ForegroundProperty);
        AffectsMeasure<Icon>(SizeProperty);
    }

    public string? NameKey { get => GetValue(NameKeyProperty); set => SetValue(NameKeyProperty, value); }
    public double Size { get => GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    protected override Size MeasureOverride(Size available) => new(Size, Size);

    public override void Render(DrawingContext context)
    {
        if (NameKey is not { } key || !this.TryFindResource("i-" + key, out var found) || found is not Geometry geometry) return;
        var scale = Size / 24;
        using (context.PushTransform(Matrix.CreateScale(scale, scale)))
            context.DrawGeometry(null, new Pen(Foreground, 1.5 / scale, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), geometry);
    }
}
