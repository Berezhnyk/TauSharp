using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Net.Codecrete.QrCodeGenerator;

namespace TauSharp.Desktop.Views;

/// <summary>A QR code. It is black on white in the dark theme too, because cameras expect that.</summary>
public sealed class QrCodeView : Control
{
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<QrCodeView, string?>(nameof(Text));
    private const int Quiet = 4;
    private QrCode? _code;

    static QrCodeView() => AffectsRender<QrCodeView>(TextProperty);
    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty) _code = Text is { } t ? QrCode.EncodeText(t, QrCode.Ecc.Low) : null;
    }

    public override void Render(DrawingContext context)
    {
        if (_code is not { } code) return;
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        // Whole pixels, so that all squares are equally large and sharp.
        var cell = Math.Max(1, Math.Floor(Bounds.Width * scale / (code.Size + 2 * Quiet))) / scale;
        var side = cell * (code.Size + 2 * Quiet);
        var at = Math.Round((Bounds.Width - side) / 2 * scale) / scale;
        context.DrawRectangle(Brushes.White, null, new Rect(Bounds.Size), 8, 8);
        for (var y = 0; y < code.Size; y++)
            for (var x = 0; x < code.Size; x++)
                if (code.GetModule(x, y)) context.FillRectangle(Brushes.Black, new(at + (x + Quiet) * cell, at + (y + Quiet) * cell, cell, cell));
    }
}
