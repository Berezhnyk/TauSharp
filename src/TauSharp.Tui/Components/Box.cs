namespace TauSharp.Tui;

/// <summary>Puts padding and a background around components.</summary>
public class Box(int paddingX = 1, int paddingY = 1, Func<string, string>? background = null) : Container
{
    private int _paddingX = paddingX;
    private Func<string, string>? _background = background;
    private (IReadOnlyList<string> Source, int Width, IReadOnlyList<string> Lines)? _cache;

    /// <summary>Sets the background and paints again. When the output of the same function changes, call <see cref="Invalidate"/>.</summary>
    public void SetBackground(Func<string, string>? background)
    {
        _background = background;
        _cache = null;
    }

    public void SetPaddingX(int padding)
    {
        _paddingX = padding;
        _cache = null;
    }

    public override void Invalidate()
    {
        _cache = null;
        base.Invalidate();
    }

    private int ContentWidth(int width) => Math.Max(1, width - _paddingX * 2);

    public override MouseResult? HandleMouse(MouseEvent e)
    {
        int x = e.X - _paddingX, y = e.Y - paddingY, width = ContentWidth(e.Width);
        return x < 0 || x >= width || y < 0 ? null : base.HandleMouse(e with { X = x, Y = y, Width = width, Height = Math.Max(0, e.Height - paddingY) });
    }

    public override IReadOnlyList<string> Render(int width)
    {
        // The children stay unpadded here, so that an unchanged frame is one comparison.
        var content = RenderChildLines(ContentWidth(width)).Join();
        if (content.Count == 0) return [];
        if (_cache is { } cache && ReferenceEquals(cache.Source, content) && cache.Width == width) return cache.Lines;

        var side = new string(' ', _paddingX);
        var lines = new string[content.Count + paddingY * 2];
        Array.Fill(lines, Paint(""));
        for (var i = 0; i < content.Count; i++) lines[paddingY + i] = Paint(side + content[i]);
        _cache = (content, width, lines);
        return lines;

        string Paint(string line)
        {
            line += new string(' ', Math.Max(0, width - AnsiText.VisibleWidth(line)));
            return _background is null ? line : _background(line);
        }
    }
}

/// <summary>Adds mouse handling to a component without changing how it looks.</summary>
public sealed class MouseRegion(IComponent child, Func<MouseEvent, MouseResult?> onMouse) : IMouseComponent
{
    public IReadOnlyList<string> Render(int width) => child.Render(width);
    public MouseResult? HandleMouse(MouseEvent e) => MouseDispatch.Dispatch(child, e) ?? onMouse(e);
    public void Invalidate() => child.Invalidate();
}
