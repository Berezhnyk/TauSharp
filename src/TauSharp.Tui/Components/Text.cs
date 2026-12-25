namespace TauSharp.Tui;

/// <summary>Text wrapped at words, with padding and an optional background.</summary>
public class Text(string text = "", int paddingX = 1, int paddingY = 1, Func<string, string>? background = null) : IComponent
{
    private string _text = text;
    private int _paddingX = paddingX;
    private Func<string, string>? _background = background;
    private IReadOnlyList<string>? _lines;
    private int _width;

    public string Value => _text;

    public void SetText(string text)
    {
        if (text == _text) return;
        _text = text;
        _lines = null;
    }

    public void SetBackground(Func<string, string>? background)
    {
        _background = background;
        _lines = null;
    }

    public void SetPaddingX(int padding)
    {
        _paddingX = padding;
        _lines = null;
    }

    public virtual void Invalidate() => _lines = null;

    public virtual IReadOnlyList<string> Render(int width)
    {
        if (_lines is not null && _width == width) return _lines;
        _width = width;
        if (string.IsNullOrWhiteSpace(_text)) return _lines = [];

        // Narrow the margins when they would leave no room for text.
        var margin = Math.Clamp(_paddingX, 0, Math.Max(0, (width - 1) / 2));
        var wrapped = AnsiText.Wrap(_text.Replace("\t", "   "), Math.Max(1, width - margin * 2));
        var side = new string(' ', margin);
        var lines = new List<string>(wrapped.Count + paddingY * 2);
        var empty = Paint("");
        for (var i = 0; i < paddingY; i++) lines.Add(empty);
        foreach (var line in wrapped) lines.Add(Paint(side + line + side));
        for (var i = 0; i < paddingY; i++) lines.Add(empty);
        return _lines = lines;

        string Paint(string line)
        {
            line += new string(' ', Math.Max(0, width - AnsiText.VisibleWidth(line)));
            return _background is null ? line : _background(line);
        }
    }
}

/// <summary>One line of text, cut to the width.</summary>
public sealed class TruncatedText(string text, int paddingX = 0, int paddingY = 0) : IComponent
{
    private string _text = text;
    private IReadOnlyList<string>? _lines;
    private int _width;

    public void SetText(string text)
    {
        if (text == _text) return;
        _text = text;
        _lines = null;
    }

    public void Invalidate() => _lines = null;

    public IReadOnlyList<string> Render(int width)
    {
        if (_lines is not null && _width == width) return _lines;
        _width = width;
        var end = _text.IndexOf('\n');
        var side = new string(' ', paddingX);
        var line = side + AnsiText.Truncate(end < 0 ? _text : _text[..end], Math.Max(1, width - paddingX * 2)) + side;
        line += new string(' ', Math.Max(0, width - AnsiText.VisibleWidth(line)));
        var padding = Enumerable.Repeat(new string(' ', width), paddingY).ToArray();
        return _lines = [.. padding, line, .. padding];
    }
}

/// <summary>Empty lines.</summary>
public sealed class Spacer(int lines = 1) : IComponent
{
    private IReadOnlyList<string> _lines = Create(lines);

    private static string[] Create(int count)
    {
        var lines = new string[Math.Max(0, count)];
        Array.Fill(lines, "");
        return lines;
    }

    public void SetLines(int count)
    {
        if (_lines.Count != Math.Max(0, count)) _lines = Create(count);
    }

    public IReadOnlyList<string> Render(int width) => _lines;
}
