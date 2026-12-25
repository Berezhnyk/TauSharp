using System.Text;

namespace TauSharp.Tui;

/// <summary>Follows SGR styling and OSC 8 hyperlinks through a text, so that a cut line can close and reopen them.</summary>
internal sealed class AnsiStyleTracker
{
    [Flags]
    private enum Attributes { None = 0, Bold = 1, Dim = 2, Italic = 4, Underline = 8, Blink = 16, Inverse = 32, Hidden = 64, Strikethrough = 128 }

    private static readonly (Attributes Attribute, char Code)[] Codes =
    [
        (Attributes.Bold, '1'), (Attributes.Dim, '2'), (Attributes.Italic, '3'), (Attributes.Underline, '4'),
        (Attributes.Blink, '5'), (Attributes.Inverse, '7'), (Attributes.Hidden, '8'), (Attributes.Strikethrough, '9'),
    ];

    private Attributes _attributes;
    private string? _foreground;
    private string? _background;
    private string? _hyperlink; // The complete opening sequence
    private string _hyperlinkClose = "";

    public string BackgroundCode => _background is null ? "" : $"\x1b[{_background}m";

    public void Clear()
    {
        ResetStyle();
        _hyperlink = null;
    }

    private void ResetStyle()
    {
        _attributes = Attributes.None;
        _foreground = _background = null;
    }

    public void ProcessText(string text)
    {
        for (var i = text.IndexOf('\x1b'); i >= 0; i = i < text.Length ? text.IndexOf('\x1b', i) : -1)
        {
            var length = AnsiText.SequenceLength(text, i);
            if (length > 0) Process(text.AsSpan(i, length));
            i += Math.Max(length, 1);
        }
    }

    public void Process(ReadOnlySpan<char> code)
    {
        if (code.StartsWith("\x1b]8;"))
        {
            // Keep the terminator: some terminals only make BEL-terminated links clickable.
            var terminator = code[^1] == '\a' ? "\a" : "\x1b\\";
            var body = code[4..^terminator.Length];
            var separator = body.IndexOf(';');
            if (separator < 0) return;
            _hyperlink = separator == body.Length - 1 ? null : code.ToString();
            _hyperlinkClose = $"\x1b]8;;{terminator}";
            return;
        }
        if (!code.StartsWith("\x1b[") || code[^1] != 'm') return;
        var parameters = code[2..^1];
        if (parameters.IndexOfAnyExcept("0123456789;") >= 0) return;
        if (parameters.IsEmpty || parameters is "0") { ResetStyle(); return; }

        var parts = parameters.ToString().Split(';');
        for (var i = 0; i < parts.Length; i++)
        {
            _ = int.TryParse(parts[i], out var value);
            if (value is 38 or 48)
            {
                var take = i + 2 < parts.Length && parts[i + 1] == "5" ? 3 : i + 4 < parts.Length && parts[i + 1] == "2" ? 5 : 0;
                if (take > 0)
                {
                    var color = string.Join(';', parts, i, take);
                    if (value == 38) _foreground = color; else _background = color;
                    i += take - 1;
                    continue;
                }
            }
            switch (value)
            {
                case 0: ResetStyle(); break;
                case 1: _attributes |= Attributes.Bold; break;
                case 2: _attributes |= Attributes.Dim; break;
                case 3: _attributes |= Attributes.Italic; break;
                case 4: _attributes |= Attributes.Underline; break;
                case 5: _attributes |= Attributes.Blink; break;
                case 7: _attributes |= Attributes.Inverse; break;
                case 8: _attributes |= Attributes.Hidden; break;
                case 9: _attributes |= Attributes.Strikethrough; break;
                case 21: _attributes &= ~Attributes.Bold; break;
                case 22: _attributes &= ~(Attributes.Bold | Attributes.Dim); break;
                case 23: _attributes &= ~Attributes.Italic; break;
                case 24: _attributes &= ~Attributes.Underline; break;
                case 25: _attributes &= ~Attributes.Blink; break;
                case 27: _attributes &= ~Attributes.Inverse; break;
                case 28: _attributes &= ~Attributes.Hidden; break;
                case 29: _attributes &= ~Attributes.Strikethrough; break;
                case 39: _foreground = null; break;
                case 49: _background = null; break;
                case >= 30 and <= 37 or >= 90 and <= 97: _foreground = parts[i]; break;
                case >= 40 and <= 47 or >= 100 and <= 107: _background = parts[i]; break;
            }
        }
    }

    /// <summary>Sequences that switch on everything active now.</summary>
    public string ActiveCodes()
    {
        if (_attributes == Attributes.None && _foreground is null && _background is null) return _hyperlink ?? "";
        var result = new StringBuilder("\x1b[");
        foreach (var (attribute, code) in Codes)
            if ((_attributes & attribute) != 0) result.Append(code).Append(';');
        if (_foreground is not null) result.Append(_foreground).Append(';');
        if (_background is not null) result.Append(_background).Append(';');
        result[^1] = 'm';
        return result.Append(_hyperlink).ToString();
    }

    /// <summary>Closes what would show in the padding after a line: underline, strikethrough and hyperlinks.</summary>
    public string LineEndReset()
    {
        var result = "";
        if ((_attributes & Attributes.Underline) != 0) result += "\x1b[24m";
        if ((_attributes & Attributes.Strikethrough) != 0) result += "\x1b[29m";
        return result + HyperlinkClose;
    }

    public string HyperlinkClose => _hyperlink is null ? "" : _hyperlinkClose;
}
