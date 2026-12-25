using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace TauSharp.Desktop.Controls;

/// <summary>Three cells with one lit in turn: something is running. It stops drawing frames while it is not visible.</summary>
public sealed class WorkingMark : Control
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(260) };
    private int _step;

    public WorkingMark() => _timer.Tick += (_, _) => { _step = (_step + 1) % 3; if (IsEffectivelyVisible) InvalidateVisual(); };

    protected override Size MeasureOverride(Size available) => new(22, 8);
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); _timer.Start(); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); _timer.Stop(); }

    public override void Render(DrawingContext context)
    {
        IBrush Find(string key) => this.TryFindResource(key, ActualThemeVariant, out var v) && v is IBrush b ? b : Brushes.Gray;
        for (var i = 0; i < 3; i++)
        {
            // Yellow needs an edge on white. On dark it stands out by itself, and an edge would only wash it out.
            var edge = i == _step && ActualThemeVariant != Avalonia.Styling.ThemeVariant.Dark ? new Pen(Find("Ink"), 1) : null;
            var cell = new Rect(i * 8, 1, 6, 6);
            context.DrawRectangle(Find(i == _step ? "Signal" : "MarkOff"), edge, edge is null ? cell : cell.Deflate(0.5));
        }
    }
}
