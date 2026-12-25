namespace TauSharp.Tui;

public partial class Editor
{
    private const int MinVisibleRows = 5;

    /// <summary>A row on the screen: a part of a line.</summary>
    private readonly record struct Row(int Line, int Start, int End)
    {
        public int Length => End - Start;
    }

    /// <summary>The wrapped text. Moving the cursor and drawing share it.</summary>
    private sealed record Layout(int Width, IReadOnlyList<string> Lines, PasteMarkers Pastes, Dictionary<string, List<WordWrap.Row>> Wrapped, List<Row> Rows, int[] FirstRows)
    {
        /// <summary>The row of a place. The end of a row belongs to the next row of the same line.</summary>
        public int RowOf(int line, int column)
        {
            var row = FirstRows[line];
            while (row + 1 < Rows.Count && Rows[row + 1].Line == line && Rows[row + 1].Start <= column) row++;
            return row;
        }

        public bool IsLastOfLine(int row) => row == Rows.Count - 1 || Rows[row + 1].Line != Rows[row].Line;
    }

    private Layout? _layout;
    private int _width = 80;
    private int _scrollTop;
    private int _visibleRows = 1, _listHeight;

    // Moving up and down keeps the column where possible, also over shorter rows.
    private int? _preferredColumn;
    // The cursor stands at the start of a paste marker, but would be here without it.
    private int? _columnInMarker;

    private void ForgetVerticalColumn() => _preferredColumn = _columnInMarker = null;

    public virtual void Invalidate() => _layout = null;

    private Layout GetLayout()
    {
        var reusable = _layout is not null && _layout.Width == _width && _layout.Pastes == _pastes ? _layout : null;
        if (reusable is not null && ReferenceEquals(reusable.Lines, _text.Lines)) return reusable;
        var wrapped = new Dictionary<string, List<WordWrap.Row>>();
        var rows = new List<Row>();
        var firstRows = new int[_text.Lines.Count];
        for (var i = 0; i < _text.Lines.Count; i++)
        {
            var line = _text.Lines[i];
            if (!wrapped.TryGetValue(line, out var parts))
            {
                if (reusable is null || !reusable.Wrapped.TryGetValue(line, out parts)) parts = WordWrap.Wrap(line, _width, _pastes.Graphemes(line));
                wrapped[line] = parts;
            }
            firstRows[i] = rows.Count;
            foreach (var part in parts) rows.Add(new(i, part.Start, part.End));
        }
        return _layout = new(_width, _text.Lines, _pastes, wrapped, rows, firstRows);
    }

    private int MaxVisibleRows => Math.Max(MinVisibleRows, _tui.Terminal.Rows * 3 / 10);

    // ---- Places ----

    private (int Line, int Column) PreviousPlace() => _text.Column > 0 ? (_text.Line, _text.Column - _pastes.Graphemes(_text.BeforeCursor).Last().Length)
        : _text.Line > 0 ? (_text.Line - 1, _text.Lines[_text.Line - 1].Length) : (0, 0);

    private (int Line, int Column) NextPlace() => _text.Column < _text.CurrentLine.Length ? (_text.Line, _text.Column + _pastes.Graphemes(_text.CurrentLine[_text.Column..]).First().Length)
        : _text.Line < _text.Lines.Count - 1 ? (_text.Line + 1, 0) : (_text.Line, _text.Column);

    private IEnumerable<WordSegment> Words(string text) => _pastes.Split(text, WordNavigation.Segment, marker => new WordSegment(marker, false));

    private (int Line, int Column) PreviousWord() => _text.Column == 0 ? PreviousPlace() : (_text.Line, WordNavigation.FindBackward(_text.CurrentLine, _text.Column, Words, _pastes.IsMarker));
    private (int Line, int Column) NextWord() => _text.Column == _text.CurrentLine.Length ? NextPlace() : (_text.Line, WordNavigation.FindForward(_text.CurrentLine, _text.Column, Words, _pastes.IsMarker));

    // ---- Moving ----

    private void MoveTo((int Line, int Column) place, bool updateList = false)
    {
        _lastEdit = Edit.None;
        SetCursor(place.Line, place.Column);
        // The list was made for the old place.
        if (updateList && IsShowingAutocomplete) UpdateAutocomplete();
    }

    private void MoveRight()
    {
        if (_text.Line == _text.Lines.Count - 1 && _text.Column == _text.CurrentLine.Length)
        {
            // Nowhere to go, but going up from here should keep this column.
            var layout = GetLayout();
            _lastEdit = Edit.None;
            _preferredColumn = _text.Column - layout.Rows[layout.RowOf(_text.Line, _text.Column)].Start;
            if (IsShowingAutocomplete) UpdateAutocomplete();
        }
        else MoveTo(NextPlace(), updateList: true);
    }

    private void MoveUp()
    {
        var layout = GetLayout();
        var row = layout.RowOf(_text.Line, _text.Column);
        if (row > 0) MoveToRow(layout, row, row - 1);
        else if (_historyIndex >= 0 || _text.Column == 0) BrowseHistory(1);
        else MoveTo((_text.Line, 0));
    }

    private void MoveDown()
    {
        var layout = GetLayout();
        var row = layout.RowOf(_text.Line, _text.Column);
        if (row < layout.Rows.Count - 1) MoveToRow(layout, row, row + 1);
        else if (_historyIndex >= 0) BrowseHistory(-1);
        else MoveTo((_text.Line, _text.CurrentLine.Length));
    }

    private void MovePage(int direction)
    {
        var layout = GetLayout();
        var row = layout.RowOf(_text.Line, _text.Column);
        MoveToRow(layout, row, Math.Clamp(row + direction * MaxVisibleRows, 0, layout.Rows.Count - 1));
    }

    private void MoveToRow(Layout layout, int from, int to)
    {
        _lastEdit = Edit.None;
        var source = layout.Rows[from];
        var column = _columnInMarker is { } hidden ? hidden - layout.Rows[layout.RowOf(source.Line, hidden)].Start : _text.Column - source.Start;
        var maxSource = MaxColumn(layout, from);
        while (true)
        {
            var target = layout.Rows[to];
            var targetColumn = Math.Min(target.Start + VerticalColumn(column, maxSource, MaxColumn(layout, to)), _text.Lines[target.Line].Length);
            var start = 0;
            foreach (var part in _pastes.Graphemes(_text.Lines[target.Line]))
            {
                if (start + part.Length > targetColumn) break;
                start += part.Length;
            }
            var end = start < _text.Lines[target.Line].Length ? start + _pastes.Graphemes(_text.Lines[target.Line][start..]).First().Length : start;
            if (start < target.Start && start < targetColumn && to > from)
            {
                // A marker that started on an earlier row. The cursor was there already, so go on below it.
                var next = to + 1;
                while (next < layout.Rows.Count && layout.Rows[next].Line == target.Line && layout.Rows[next].Start < end) next++;
                if (next < layout.Rows.Count) { to = next; continue; }
            }
            _text = _text with { Line = target.Line, Column = start };
            _columnInMarker = start < targetColumn ? targetColumn : null;
            break;
        }
        if (IsShowingAutocomplete) UpdateAutocomplete();
    }

    /// <summary>The end of a wrapped row already belongs to the next one.</summary>
    private static int MaxColumn(Layout layout, int row) => layout.IsLastOfLine(row) ? layout.Rows[row].Length : Math.Max(0, layout.Rows[row].Length - 1);

    /// <summary>
    /// The column to go to. When the target row is too short, the column is remembered for the next rows, until the cursor moves sideways
    /// or is no longer at the end of its row.
    /// </summary>
    private int VerticalColumn(int current, int maxSource, int maxTarget)
    {
        if (_preferredColumn is { } preferred && current >= maxSource)
        {
            if (maxTarget < current || maxTarget < preferred) return maxTarget;
            _preferredColumn = null;
            return preferred;
        }
        _preferredColumn = maxTarget < current ? current : null;
        return Math.Min(current, maxTarget);
    }

    private void JumpTo(string target, int direction)
    {
        _lastEdit = Edit.None;
        for (var i = _text.Line; i >= 0 && i < _text.Lines.Count; i += direction)
        {
            var line = _text.Lines[i];
            var index = direction > 0
                ? (i == _text.Line ? _text.Column + 1 : 0) is var from && from <= line.Length ? line.IndexOf(target, from, StringComparison.Ordinal) : -1
                : line[..(i == _text.Line ? _text.Column : line.Length)].LastIndexOf(target, StringComparison.Ordinal);
            if (index < 0) continue;
            SetCursor(i, index);
            return;
        }
    }

    // ---- Drawing ----

    protected virtual string RenderTopBorder(int width, int hiddenRows) => BorderColor(Border('↑', hiddenRows, width));
    protected virtual string RenderBottomBorder(int width, int hiddenRows) => BorderColor(Border('↓', hiddenRows, width));

    private static string Border(char arrow, int hiddenRows, int width)
    {
        if (hiddenRows == 0) return new('─', width);
        var label = $" {arrow} {hiddenRows} more ";
        if (label.Length + 2 <= width)
        {
            var left = (width - label.Length) / 2;
            return new string('─', left) + label + new string('─', width - left - label.Length);
        }
        label = "───" + label;
        return label.Length <= width ? label.PadRight(width, '─') : label[..Math.Max(0, width - 3)] + "..."[..Math.Min(3, width)];
    }

    private (int Padding, int ContentWidth) Measure(int width)
    {
        var padding = Math.Min(PaddingX, Math.Max(0, (width - 1) / 2));
        return (padding, Math.Max(1, width - padding * 2));
    }

    public virtual IReadOnlyList<string> Render(int width)
    {
        var (padding, contentWidth) = Measure(width);
        // The cursor behind the last character needs a cell: the padding, or one that the text leaves free.
        _width = Math.Max(1, contentWidth - (padding > 0 ? 0 : 1));
        var layout = GetLayout();
        var cursorRow = layout.RowOf(_text.Line, _text.Column);
        var maxRows = MaxVisibleRows;
        _scrollTop = Math.Clamp(Math.Clamp(_scrollTop, cursorRow - maxRows + 1, cursorRow), 0, Math.Max(0, layout.Rows.Count - maxRows));
        _visibleRows = Math.Min(maxRows, layout.Rows.Count - _scrollTop);

        var side = new string(' ', padding);
        var result = new List<string>(_visibleRows + 2) { RenderTopBorder(width, _scrollTop) };
        for (var i = _scrollTop; i < _scrollTop + _visibleRows; i++)
        {
            var row = layout.Rows[i];
            var text = _text.Lines[row.Line][row.Start..row.End];
            var textWidth = AnsiText.VisibleWidth(text);
            if (i == cursorRow)
            {
                var cursor = Math.Clamp(_text.Column - row.Start, 0, text.Length);
                var length = 0;
                if (cursor < text.Length) length = _pastes.Graphemes(text[cursor..]).First().Length;
                else textWidth++;
                text = text[..cursor] + (Focused ? LineComposer.CursorMarker : "") + LineComposer.FakeCursor(length > 0 ? text.Substring(cursor, length) : " ") + text[(cursor + length)..];
            }
            result.Add(side + text + new string(' ', Math.Max(0, width - padding - textWidth)));
        }
        result.Add(RenderBottomBorder(width, layout.Rows.Count - _scrollTop - _visibleRows));

        _listHeight = 0;
        if (_list is not null)
        {
            var list = _list.Render(contentWidth);
            _listHeight = list.Count;
            foreach (var line in list) result.Add(side + line + new string(' ', Math.Max(0, width - padding - AnsiText.VisibleWidth(line))));
        }
        return result;
    }

    public virtual MouseResult? HandleMouse(MouseEvent e)
    {
        var (padding, contentWidth) = Measure(e.Width);
        var listTop = _visibleRows + 2;
        if (_list is not null && e.Y >= listTop && e.Y < listTop + _listHeight)
            return _list.HandleMouse(e with { X = e.X - padding, Y = e.Y - listTop, Width = contentWidth, Height = _listHeight }) is { } used ? used with { Focus = true } : null;
        // Leave pressing and dragging to the text selection. A press without movement arrives here as a click.
        if (e is not { Type: MouseEventType.Click, Button: MouseButton.Left }) return null;
        var layout = GetLayout();
        var index = _scrollTop + e.Y - 1;
        if (e.Y <= 0 || e.Y > _visibleRows || index >= layout.Rows.Count) return new(Focus: true);

        var row = layout.Rows[index];
        int column = 0, target = row.Start, last = row.Start;
        foreach (var part in _pastes.Graphemes(_text.Lines[row.Line][row.Start..row.End]))
        {
            column += AnsiText.VisibleWidth(part);
            last = target;
            if (e.X - padding < column) break;
            target += part.Length;
        }
        if (target == row.End && !layout.IsLastOfLine(index)) target = last;
        LeaveHistory();
        MoveTo((row.Line, target), updateList: true);
        return new(Focus: true);
    }
}
