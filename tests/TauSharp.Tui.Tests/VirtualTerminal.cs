namespace TauSharp.Tui.Tests;

/// <summary>A terminal in memory. It understands what the renderers write, and keeps the screen and the lines that scrolled off it.</summary>
public sealed partial class VirtualTerminal(int columns = 80, int rows = 24) : ITerminal
{
    private List<Cell[]> _screen = NewScreen(columns, rows);
    private List<Cell[]>? _mainScreen;
    private readonly SortedDictionary<string, string> _style = [];
    private string _styleText = "";
    private (int Row, int Column) _savedCursor;
    private bool _wrapPending;
    private Action<string>? _onInput;
    private Action? _onResize;

    [System.Text.RegularExpressions.GeneratedRegex(@"\G\x1b(?:\[[0-?]*[ -/]*[@-~]|[\]_P][^\a\x1b]*(?:\a|\x1b\\))")]
    private static partial System.Text.RegularExpressions.Regex Sequence { get; }

    public int Columns { get; private set; } = columns;
    public int Rows { get; private set; } = rows;
    public int CursorRow { get; private set; }
    public int CursorColumn { get; private set; }
    public bool CursorVisible { get; private set; } = true;
    public bool IsStarted { get; private set; }
    public bool IsAltScreen => _mainScreen is not null;
    public List<string> Scrollback { get; } = [];
    /// <summary>All that was written since the last <see cref="TakeOutput"/>.</summary>
    public string Output { get; private set; } = "";
    public string? Title { get; private set; }

    /// <param name="Text">A character. Empty for the second half of a wide one.</param>
    private readonly record struct Cell(string Text, string Style = "");

    private static Cell[] NewLine(int columns) => Enumerable.Repeat(new Cell(" "), columns).ToArray();
    private static string TextOf(Cell[] line) => string.Concat(line.Select(cell => cell.Text)).TrimEnd();
    private static List<Cell[]> NewScreen(int columns, int rows) => [.. Enumerable.Range(0, rows).Select(_ => NewLine(columns))];

    public IReadOnlyList<string> Screen => [.. _screen.Select(TextOf)];

    /// <summary>The screen with a note in braces wherever the style changes.</summary>
    public IReadOnlyList<string> StyledScreen => [.. _screen.Select(line =>
    {
        var text = new System.Text.StringBuilder();
        var style = "";
        foreach (var cell in line)
        {
            if (cell.Text.Length > 0 && cell.Style != style) text.Append('{').Append(style = cell.Style).Append('}');
            text.Append(cell.Text);
        }
        return text.ToString().TrimEnd();
    })];

    public string TakeOutput()
    {
        var output = Output;
        Output = "";
        return output;
    }

    public void Start(Action<string> onInput, Action onResize)
    {
        (_onInput, _onResize) = (onInput, onResize);
        IsStarted = true;
    }

    public void Stop() => IsStarted = false;
    public Task DrainInputAsync(TimeSpan? maximum = null, TimeSpan? idle = null) => Task.CompletedTask;
    public void RestoreOnExit(string before, string after) { }
    public void SetProgress(bool active) { }
    public void SetProgramStatus(ProgramStatus status) { }
    public void Send(string input) => _onInput!(input);

    /// <summary>Changes the size as terminals do: lines at the top move to the scrollback when the screen gets too low for them.</summary>
    public void Resize(int columns, int rows)
    {
        _screen = [.. _screen.Select(line => line.Take(columns).Concat(NewLine(Math.Max(0, columns - line.Length))).ToArray())];
        while (_screen.Count > rows)
        {
            if (CursorRow < _screen.Count - 1) { _screen.RemoveAt(_screen.Count - 1); continue; }
            if (!IsAltScreen) Scrollback.Add(TextOf(_screen[0]));
            _screen.RemoveAt(0);
            ScrollImages();
            CursorRow--;
        }
        while (_screen.Count < rows) _screen.Add(NewLine(columns));
        (Columns, Rows, _wrapPending) = (columns, rows, false);
        CursorColumn = Math.Min(CursorColumn, columns - 1);
        CursorRow = Math.Clamp(CursorRow, 0, rows - 1);
        if (_mainScreen is not null)
        {
            _mainScreen = [.. _mainScreen.Take(rows).Select(line => line.Take(columns).Concat(NewLine(Math.Max(0, columns - line.Length))).ToArray())];
            while (_mainScreen.Count < rows) _mainScreen.Add(NewLine(columns));
            _savedCursor = (Math.Min(_savedCursor.Row, rows - 1), Math.Min(_savedCursor.Column, columns - 1));
        }
        _onResize?.Invoke();
    }

    public void Write(string data)
    {
        Output += data;
        for (var i = 0; i < data.Length;)
        {
            var length = data[i] == '\x1b' && Sequence.Match(data, i) is { Success: true } match ? match.Length : 0;
            if (length > 0)
            {
                Control(data.Substring(i, length));
                i += length;
                continue;
            }
            switch (data[i])
            {
                case '\r': CursorColumn = 0; _wrapPending = false; i++; continue;
                case '\n': LineFeed(); i++; continue;
                case '\a': i++; continue;
                case '\b': CursorColumn = Math.Max(0, CursorColumn - 1); i++; continue;
                case '\x1b' or '\t': throw new InvalidOperationException($"Unexpected control character in {data[i..Math.Min(data.Length, i + 20)].Replace("\x1b", "ESC")}");
            }
            var size = Graphemes.NextLength(data.AsSpan(i));
            Put(data.Substring(i, size));
            i += size;
        }
    }

    private void LineFeed()
    {
        _wrapPending = false;
        if (CursorRow < Rows - 1) { CursorRow++; return; }
        ScrollImages();
        if (!IsAltScreen) Scrollback.Add(TextOf(_screen[0]));
        _screen.RemoveAt(0);
        _screen.Add(NewLine(Columns));
    }

    private void Put(string cluster)
    {
        var width = Graphemes.Width(cluster);
        if (width == 0) return;
        if (AutoWrap && (_wrapPending || CursorColumn + width > Columns))
        {
            CursorColumn = 0;
            LineFeed();
        }
        var line = _screen[CursorRow];
        line[CursorColumn] = new(cluster, _styleText);
        for (var i = 1; i < width && CursorColumn + i < Columns; i++) line[CursorColumn + i] = new("", _styleText);
        CursorColumn += width;
        if (CursorColumn < Columns) return;
        CursorColumn = Columns - 1;
        _wrapPending = true;
    }

    private bool AutoWrap { get; set; } = true;

    private void Control(string sequence)
    {
        if (sequence.StartsWith("\x1b]", StringComparison.Ordinal))
        {
            if (sequence.StartsWith("\x1b]8;", StringComparison.Ordinal)) SetStyle("link", sequence.TrimEnd('\a', '\\', '\x1b')[(sequence.IndexOf(';', 4) + 1)..]);
            if (sequence.StartsWith("\x1b]0;", StringComparison.Ordinal)) Title = sequence[4..].TrimEnd('\a');
            return;
        }
        if (sequence.StartsWith("\x1b_G", StringComparison.Ordinal)) { Graphics(sequence[3..^2].Split(';')[0].Split(',')); return; }
        if (!sequence.StartsWith("\x1b[", StringComparison.Ordinal)) return;
        var body = sequence[2..^1];
        var numbers = body.TrimStart('?', '>', '<', '=').Split(';').Select(part => int.TryParse(part, out var number) ? number : 0).ToArray();
        var first = Math.Max(1, numbers[0]);
        if (sequence[^1] != 'm') _wrapPending = false;
        switch (sequence[^1])
        {
            case 'm': SelectGraphics(numbers); break;
            case 'A': CursorRow = Math.Max(0, CursorRow - first); break;
            case 'B': CursorRow = Math.Min(Rows - 1, CursorRow + first); break;
            case 'C': CursorColumn = Math.Min(Columns - 1, CursorColumn + first); break;
            case 'D': CursorColumn = Math.Max(0, CursorColumn - first); break;
            case 'G': CursorColumn = Math.Min(Columns, first) - 1; break;
            case 'H' or 'f':
                CursorRow = Math.Min(Rows, first) - 1;
                CursorColumn = Math.Min(Columns, numbers.Length > 1 ? Math.Max(1, numbers[1]) : 1) - 1;
                break;
            case 'J':
                if (numbers[0] == 3) { Scrollback.Clear(); break; }
                if (numbers[0] == 2) _images.Clear();
                if (numbers[0] == 0) ClearLine(CursorRow, CursorColumn);
                for (var row = numbers[0] == 2 ? 0 : CursorRow + 1; row < Rows; row++) ClearLine(row, 0);
                break;
            case 'K':
                ClearLine(CursorRow, numbers[0] == 2 ? 0 : CursorColumn);
                break;
            case 'h' or 'l' when body.StartsWith('?'):
                foreach (var mode in numbers) SetMode(mode, sequence[^1] == 'h');
                break;
        }
    }

    /// <summary>A Kitty image on the screen.</summary>
    public sealed record PlacedImage(int Id, int Row, int Column, int Rows, string Crop);

    private readonly HashSet<int> _uploads = [];
    private List<PlacedImage> _images = [], _mainImages = [];
    public IEnumerable<PlacedImage> Images => _images.OrderBy(image => image.Row).ThenBy(image => image.Id);

    private void ScrollImages() => _images = [.. _images.Select(image => image with { Row = image.Row - 1 }).Where(image => image.Row + image.Rows > 0)];

    private void Graphics(string[] controls)
    {
        string? Get(string key) => controls.FirstOrDefault(control => control.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..];
        var id = int.Parse(Get("i") ?? "0");
        switch (Get("a"))
        {
            case "d" when Get("d") is "a" or "A":
                _images.Clear();
                if (Get("d") == "A") _uploads.Clear();
                break;
            case "d":
                _images.RemoveAll(image => image.Id == id);
                _uploads.Remove(id);
                break;
            case "p" when !_uploads.Contains(id): throw new InvalidOperationException($"Image {id} was not uploaded.");
            case "T" or "p":
                _uploads.Add(id);
                _images.RemoveAll(image => image.Id == id && image.Row == CursorRow);
                _images.Add(new(id, CursorRow, CursorColumn, int.Parse(Get("r") ?? "1"), $"{Get("c")} {Get("y")} {Get("h")}"));
                break;
        }
    }

    private void ClearLine(int row, int from)
    {
        for (var i = from; i < Columns; i++) _screen[row][i] = new(" ", _style.TryGetValue("background", out var background) ? background : "");
    }

    private void SetStyle(string kind, string? value)
    {
        if (string.IsNullOrEmpty(value)) _style.Remove(kind);
        else _style[kind] = value;
        _styleText = string.Join(' ', _style.Values);
    }

    private void SelectGraphics(int[] codes)
    {
        for (var i = 0; i < codes.Length; i++)
        {
            var code = codes[i];
            if (code == 0) { var link = _style.GetValueOrDefault("link"); _style.Clear(); SetStyle("link", link); continue; }
            var value = code.ToString();
            if (code is 38 or 48)
            {
                var length = codes[i + 1] == 5 ? 3 : 5;
                value = string.Join(':', codes[i..(i + length)]);
                i += length - 1;
            }
            switch (code)
            {
                case 1: SetStyle("bold", "bold"); break;
                case 2: SetStyle("dim", "dim"); break;
                case 22: SetStyle("bold", null); SetStyle("dim", null); break;
                case 3 or 4 or 7 or 9: SetStyle($"mode{code}", value); break;
                case 23 or 24 or 27 or 29: SetStyle($"mode{code - 20}", null); break;
                case (>= 30 and <= 38) or (>= 90 and <= 97): SetStyle("color", value); break;
                case 39: SetStyle("color", null); break;
                case (>= 40 and <= 48) or (>= 100 and <= 107): SetStyle("background", value); break;
                case 49: SetStyle("background", null); break;
            }
        }
    }

    private void SetMode(int mode, bool on)
    {
        if (mode == 25) CursorVisible = on;
        if (mode == 7) AutoWrap = on;
        if (mode != 1049 || on == IsAltScreen) return;
        if (on)
        {
            (_mainScreen, _savedCursor) = (_screen, (CursorRow, CursorColumn));
            _screen = NewScreen(Columns, Rows);
            (_mainImages, _images) = (_images, []);
        }
        else
        {
            _screen = _mainScreen!;
            _mainScreen = null;
            _images = _mainImages;
            (CursorRow, CursorColumn) = _savedCursor;
        }
    }
}
