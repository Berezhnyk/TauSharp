using System.Text;

namespace TauSharp.Tui;

/// <summary>A part of a match on one row, in cells.</summary>
internal readonly record struct SearchSegment(int Row, int Start, int End);

internal sealed record SearchMatch(IReadOnlyList<SearchSegment> Segments)
{
    public int FirstRow => Segments[0].Row;
    public int LastRow => Segments[^1].Row;
    /// <summary>Whether it is at the same place, to keep the selection when the transcript grows.</summary>
    public bool IsAt(SearchMatch? other) => other is not null && Segments[0].Row == other.Segments[0].Row && Segments[0].Start == other.Segments[0].Start
        && LastRow == other.LastRow && Segments[^1].End == other.Segments[^1].End;
}

/// <summary>
/// Finds text in rendered lines. White space of any length counts as one space, so that a match can go over a line break. Text and matches
/// are kept while the lines stay the same.
/// </summary>
internal sealed class TranscriptSearch
{
    /// <summary>A piece of the searched text and its cells. In a piece of plain ASCII each character is one cell.</summary>
    private readonly record struct Span(int TextStart, int TextEnd, int Row, int Start, int End, bool IsLinear);

    private string[]? _lines;
    private string _text = "";
    private readonly List<Span> _spans = [];
    private string? _query;
    private IReadOnlyList<SearchMatch> _matches = [];

    public (IReadOnlyList<SearchMatch> Matches, bool Changed) Search(IReadOnlyList<string> lines, string query)
    {
        var changed = _lines is null || !_lines.SequenceEqual(lines);
        if (changed)
        {
            _lines = [.. lines];
            BuildText();
        }
        query = string.Join(' ', query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (changed || query != _query)
        {
            changed = true;
            _query = query;
            _matches = query.Length == 0 ? [] : Find(query);
        }
        return (_matches, changed);
    }

    private void BuildText()
    {
        var text = new StringBuilder();
        _spans.Clear();
        var separate = false;
        for (var row = 0; row < _lines!.Length; row++)
        {
            var line = AnsiText.Strip(_lines[row]);
            var column = 0;
            if (AnsiText.IsPrintableAscii(line))
            {
                while (column < line.Length)
                {
                    if (line[column] == ' ') { separate = true; column++; continue; }
                    var end = line.IndexOf(' ', column);
                    if (end < 0) end = line.Length;
                    Add(line.AsSpan(column, end - column), row, column, end, isLinear: true);
                    column = end;
                }
            }
            else
            {
                foreach (var grapheme in Graphemes.Enumerate(line))
                {
                    var width = AnsiText.VisibleWidth(grapheme);
                    if (string.IsNullOrWhiteSpace(grapheme)) separate = true;
                    else Add(grapheme, row, column, column + width, isLinear: false);
                    column += width;
                }
            }
            separate = true;
        }
        _text = text.ToString();

        void Add(ReadOnlySpan<char> part, int row, int start, int end, bool isLinear)
        {
            if (separate && text.Length > 0) text.Append(' ');
            separate = false;
            _spans.Add(new(text.Length, text.Length + part.Length, row, start, end, isLinear));
            text.Append(part);
        }
    }

    private List<SearchMatch> Find(string query)
    {
        var matches = new List<SearchMatch>();
        var spanIndex = 0;
        for (var start = 0; (start = _text.IndexOf(query, start, StringComparison.OrdinalIgnoreCase)) >= 0;)
        {
            var end = start + query.Length;
            while (spanIndex < _spans.Count && _spans[spanIndex].TextEnd <= start) spanIndex++;
            var segments = new List<SearchSegment>();
            for (var i = spanIndex; i < _spans.Count && _spans[i].TextStart < end; i++)
            {
                var span = _spans[i];
                var from = span.IsLinear ? span.Start + Math.Max(0, start - span.TextStart) : span.Start;
                var to = span.IsLinear ? span.Start + Math.Min(end, span.TextEnd) - span.TextStart : span.End;
                if (segments.Count > 0 && segments[^1] is var last && last.Row == span.Row && from <= last.End) segments[^1] = last with { End = Math.Max(last.End, to) };
                else segments.Add(new(span.Row, from, to));
            }
            if (segments.Count > 0) matches.Add(new(segments));
            start = end;
        }
        return matches;
    }
}

/// <summary>The search box at the top right.</summary>
internal sealed class SearchBox : IFocusable
{
    private readonly Input _input = new(new() { Prompt = " ", Placeholder = "Find in transcript", PlaceholderStyle = text => $"\x1b[2m{text}\x1b[22m" });
    private readonly Action<string> _onQuery;
    private readonly Func<string, bool, string> _buttonStyle;
    private (int Start, int End) _previousButton, _nextButton;
    private int _hovered;

    public SearchBox(Action<string> onQuery, Func<string, bool, string> buttonStyle) => (_onQuery, _buttonStyle) = (onQuery, buttonStyle);

    public int ResultIndex { get; set; } = -1;
    public int ResultCount { get; set; }
    public bool Focused { get => _input.Focused; set => _input.Focused = value; }

    /// <summary>-1 for the button to the previous match, 1 for the next one, 0 for none.</summary>
    public int ButtonAt(int row, int column) => row != 2 ? 0
        : column >= _previousButton.Start && column < _previousButton.End ? -1
        : column >= _nextButton.Start && column < _nextButton.End ? 1 : 0;

    public bool SetHovered(int button)
    {
        if (button == _hovered) return false;
        _hovered = button;
        return true;
    }

    public bool HandleKey(KeyEvent key)
    {
        var before = _input.Value;
        var handled = _input.HandleKey(key);
        if (_input.Value != before) _onQuery(_input.Value);
        return handled;
    }

    private static string KeyName(string binding) => Keybindings.Current.GetKeys(binding) is [var key, ..]
        ? string.Join('+', key.Split('+').Select(part => OperatingSystem.IsMacOS() && part == "alt" ? "Option" : part.Length == 0 ? "+" : char.ToUpperInvariant(part[0]) + part[1..]))
        : "Unbound";

    public IReadOnlyList<string> Render(int width)
    {
        if (width <= 1) return ["┌", "│", "└"];
        var inner = width - 2;
        var result = _input.Value.Length == 0 ? "" : ResultCount == 0 ? "No matches" : $"{ResultIndex + 1}/{ResultCount}";
        result = AnsiText.Truncate(result, Math.Max(0, inner - 3), "");
        if (result.Length > 0) result = $"\x1b[2m {result} \x1b[22m";
        var inputWidth = Math.Max(0, inner - AnsiText.VisibleWidth(result));
        var input = AnsiText.Truncate(_input.Render(Math.Max(1, inputWidth))[0], inputWidth, "", pad: true);

        string previous = "↑ " + KeyName(TuiKeybindings.AltScreenSearchPrevious), next = "↓ " + KeyName(TuiKeybindings.AltScreenSearchNext), separator = " · ";
        if (Controls() > inner - 3) (previous, next, separator) = ("↑", "↓", " ");
        if (Controls() > inner - 3)
        {
            _previousButton = _nextButton = (-1, -1);
            return [Top(), Middle(), $"└{new string('─', inner)}┘"];
        }
        var right = inner > Controls() + 2 ? 1 : 0;
        var left = inner - Controls() - 2 - right;
        var start = left + 2;
        _previousButton = (start, start + AnsiText.VisibleWidth(previous));
        _nextButton = (_previousButton.End + separator.Length, _previousButton.End + separator.Length + AnsiText.VisibleWidth(next));
        return [Top(), Middle(), $"└{new string('─', left)} {_buttonStyle(previous, _hovered < 0)}{separator}{_buttonStyle(next, _hovered > 0)} {new string('─', right)}┘"];

        int Controls() => AnsiText.VisibleWidth(previous) + separator.Length + AnsiText.VisibleWidth(next);
        string Top() => $"┌{new string('─', inner)}┐";
        string Middle() => $"│{input}{result}│";
    }
}
