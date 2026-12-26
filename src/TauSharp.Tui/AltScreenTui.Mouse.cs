using System.Text;

namespace TauSharp.Tui;

public sealed partial class AltScreenTui
{
    private const int AltWheelFactor = 5;
    private static readonly TimeSpan DoubleClickTime = TimeSpan.FromMilliseconds(500), AutoScrollInterval = TimeSpan.FromMilliseconds(50);

    // A component that used a press also gets the drag and the release.
    private MouseTarget? _capture, _pressTarget;
    private (int X, int Y) _pressPoint;
    private bool _pressMoved;
    private (TimeSpan Time, int Count, IComponent Component, int X, int Y)? _lastComponentClick;

    private (ScrollView View, int GrabOffset)? _scrollbarDrag;
    private ScrollView? _scrollbarHover;

    private void ResetMouse()
    {
        StopAutoScroll();
        _selecting = false;
        SetScrollbarHover(null);
        _scrollbarDrag = null;
        EndComponentGesture();
        _lastComponentClick = null;
    }

    private void EndComponentGesture()
    {
        _capture = _pressTarget = null;
        _pressMoved = false;
    }

    protected override bool HandleSequence(string data)
    {
        if (data == "\x1b[I") return true;
        if (data == "\x1b[O")
        {
            // The release will not arrive here.
            var wasSelecting = _selecting;
            ResetMouse();
            if (_search?.Box.SetHovered(0) == true) RequestRender();
            if (wasSelecting)
            {
                ClearSelection();
                RequestViewRender();
            }
            _lastClick = null;
            return true;
        }
        if (MouseReport.Parse(data) is not { } report) return MouseReport.IsReport(data);
        if (report.IsWheel) HandleWheel(report);
        else HandleMouseReport(report);
        return true;
    }

    private MouseEvent CreateEvent(MouseEventType type, MouseReport report) => new()
    {
        Type = type, Button = type == MouseEventType.Wheel ? MouseButton.None : report.Button,
        X = report.X, Y = report.Y, ScreenX = report.X, ScreenY = report.Y, Width = Math.Max(1, Terminal.Columns), Height = Math.Max(1, Terminal.Rows),
        Shift = report.Shift, Alt = report.Alt, Ctrl = report.Ctrl,
    };

    private void HandleWheel(MouseReport report)
    {
        if ((report.Code & 3) > 1) return; // Sideways
        var direction = (report.Code & 3) == 0 ? -1 : 1;
        if (direction < 0) Reveal();
        var delta = direction * _wheel.Next(direction, Dispatcher.Now.TotalMilliseconds) * (report.Alt ? AltWheelFactor : 1);
        var e = CreateEvent(MouseEventType.Wheel, report) with { WheelDelta = delta };
        if (DispatchMouse(e).Result is { } result)
        {
            if (Apply(e, result)) RequestRender();
            return;
        }
        var primary = PrimaryView;
        var sawPrimary = false;
        foreach (var view in _layout?.ScrollViewsAt(report.X, report.Y) ?? [])
        {
            sawPrimary |= view == primary;
            delta = view.ScrollBy(delta);
            if (delta != 0 && !view.Options.ContainOverscroll) continue;
            break;
        }
        if (delta != 0 && !sawPrimary) primary.ScrollBy(delta);
        SetScrollbarHover(ScrollbarAt(report.X, report.Y, includeHidden: true)?.View);
        RequestViewRender();
    }

    private (bool OnOverlay, MouseResult? Result) DispatchMouse(MouseEvent e)
    {
        var (hit, result) = DispatchMouseToOverlay(e);
        return (hit, result ?? (hit ? null : DispatchMouseToLayout(e)));
    }

    private MouseResult? DispatchMouseToLayout(MouseEvent e)
    {
        if (_layout is null) return null;
        foreach (var box in _layout.BoxesAt(e.ScreenX, e.ScreenY))
        {
            if (box.Component is Stack or ScrollView) continue; // Their children have their own boxes
            var result = MouseDispatch.Dispatch(box.Component, e with { X = e.ScreenX - box.Rect.X, Y = e.ScreenY - box.Rect.Y + box.LineOffset, Width = box.Rect.Width, Height = Math.Max(box.Rect.Height, box.Lines?.Count ?? 0) });
            if (result is not null) return result;
        }
        return null;
    }

    /// <summary>Does what the component asked for. Returns whether a new frame is needed.</summary>
    private bool Apply(MouseEvent e, MouseResult result)
    {
        var focusChanged = false;
        if (result.Focus)
        {
            var target = ResolveMouseFocus(result.FocusTarget ?? result.Target!.Component);
            focusChanged = FocusedComponent != target;
            SetFocus(target);
        }
        if (result.Capture) _capture = result.Target;
        return result.Render ?? (focusChanged || e.Type is not (MouseEventType.Move or MouseEventType.Release));
    }

    private int CountComponentClick(IComponent component, int x, int y)
    {
        var now = Dispatcher.Now;
        var count = _lastComponentClick is { } last && now - last.Time <= DoubleClickTime && last.Component == component && (last.X, last.Y) == (x, y) ? last.Count % 3 + 1 : 1;
        _lastComponentClick = (now, count, component, x, y);
        return count;
    }

    private void HandleMouseReport(MouseReport report)
    {
        var type = report.Released ? MouseEventType.Release : !report.IsMotion ? MouseEventType.Press : report.Button == MouseButton.None ? MouseEventType.Move : MouseEventType.Drag;
        if (type == MouseEventType.Press) Reveal(); // It may start a selection, which remembers rows.
        var e = CreateEvent(type, report);
        if ((_capture ?? _pressTarget) is { } target)
        {
            if (_pressPoint != (report.X, report.Y))
            {
                _pressMoved = true;
                _lastComponentClick = null;
            }
            var render = Send(e);
            if (report.Released)
            {
                if (!_pressMoved) render |= Send(e with { Type = MouseEventType.Click, ClickCount = CountComponentClick(target.Component, report.X, report.Y) });
                EndComponentGesture();
            }
            if (render) RequestRender();
            return;

            bool Send(MouseEvent e) => MouseDispatch.Dispatch(target.Component, e.RelativeTo(target)) is { } result && Apply(e, result);
        }

        var isPrimaryPress = type == MouseEventType.Press && report.Button == MouseButton.Left;
        if (_search?.Overlay?.Bounds is { } bounds)
        {
            var button = bounds.Contains(report.X, report.Y) ? _search.Box.ButtonAt(report.Y - bounds.Row, report.X - bounds.Column) : 0;
            if (_search.Box.SetHovered(button)) RequestRender();
            if (button != 0 && isPrimaryPress) { NavigateSearch(button); return; }
        }

        var (onOverlay, dispatched) = DispatchMouseToOverlay(e);
        if (!onOverlay)
        {
            if (isPrimaryPress && _indicator is { } indicator && report.Y == indicator.Row && report.X >= indicator.Column && report.X < indicator.Column + indicator.Width)
            {
                ScrollToBottom();
                return;
            }
            var usedByScrollbar = HandleScrollbar(report, isPrimaryPress);
            if (_scrollbarDrag is null) SetScrollbarHover(ScrollbarAt(report.X, report.Y, includeHidden: true)?.View);
            if (usedByScrollbar) return;
            dispatched = DispatchMouseToLayout(e);
        }
        else SetScrollbarHover(null);

        if (dispatched is not null)
        {
            var render = Apply(e, dispatched);
            if (type == MouseEventType.Press)
            {
                ClearSelection();
                _pressTarget = dispatched.Target;
                _pressPoint = (report.X, report.Y);
                _pressMoved = false;
            }
            if (render) RequestRender();
            return;
        }
        if (_options.OnRightClickPaste is { } paste && OperatingSystem.IsWindows() && !TerminalPastesOnRightClick && type == MouseEventType.Press && report.Code == 2) paste();
        else HandleSelection(report);
    }

    /// <summary>These terminals paste on a right click even when the program uses the mouse. Pasting here too would do it twice.</summary>
    private static bool TerminalPastesOnRightClick => Env.Get("TERM_PROGRAM")?.ToLowerInvariant() is "vscode" or "tabby";

    // ---- Scrollbar ----

    private (ScrollView View, ScrollbarGeometry Bar)? ScrollbarAt(int x, int y, bool includeHidden = false)
    {
        if (_layout is null || HasVisibleOverlay) return null;
        foreach (var view in _layout.ScrollViewsAt(x, y))
            if (ScrollbarGeometry.Of(_layout.Find(view)!, includeHidden) is { } bar && x == bar.Column && y >= bar.TrackTop && y < bar.TrackTop + bar.TrackHeight) return (view, bar);
        return null;
    }

    private void SetScrollbarHover(ScrollView? view)
    {
        if (view == _scrollbarHover) return;
        _scrollbarHover?.SetScrollbarActive(false);
        _scrollbarHover = view;
        view?.SetScrollbarActive(true);
    }

    private static void ScrollToPointer(ScrollView view, ScrollbarGeometry bar, int y, int grabOffset)
    {
        var range = bar.TrackHeight - bar.ThumbHeight;
        var offset = Math.Clamp(y - bar.TrackTop - grabOffset, 0, range);
        view.ScrollTo(range == 0 ? 0 : ScrollbarGeometry.Round((double)offset / range * bar.MaxScrollTop));
    }

    private bool HandleScrollbar(MouseReport report, bool isPrimaryPress)
    {
        if (_scrollbarDrag is { } drag)
        {
            if (report.Released) _scrollbarDrag = null;
            else if (_layout?.Find(drag.View) is { } box && ScrollbarGeometry.Of(box) is { } geometry) ScrollToPointer(drag.View, geometry, report.Y, drag.GrabOffset);
            return true;
        }
        if (!isPrimaryPress || ScrollbarAt(report.X, report.Y) is not { } target) return false;
        ClearSelection();
        _lastClick = null;
        SetScrollbarHover(target.View);
        var onThumb = report.Y >= target.Bar.ThumbTop && report.Y < target.Bar.ThumbTop + target.Bar.ThumbHeight;
        var grabOffset = onThumb ? report.Y - target.Bar.ThumbTop : target.Bar.ThumbHeight / 2;
        if (!onThumb) ScrollToPointer(target.View, target.Bar, report.Y, grabOffset);
        _scrollbarDrag = (target.View, grabOffset);
        return true;
    }

    // ---- Text selection ----

    /// <summary>A cell, or the edge in front of it.</summary>
    /// <param name="View">The scroll view whose content the row and column refer to. Without one they are on the screen.</param>
    private sealed record Point(int Row, int Column, ScrollView? View = null, bool IsEdge = false)
    {
        public bool IsBefore(Point other) => Row < other.Row || Row == other.Row && Column < other.Column;
    }

    private sealed record Span(Point Start, Point End);

    private enum SelectionUnit { Character, Word, Line }

    private Point? _anchor, _focus;
    private SelectionUnit _unit;
    private Span? _initial; // The word or line that the selection started with. It stays selected.
    private bool _selecting, _dragged;
    private string? _pressedUrl;
    private (TimeSpan Time, int Count, Span Word)? _lastClick;
    private (int X, int Y) _dragPoint;
    private int _autoScrollDirection;
    private IDisposable? _autoScroll;

    private void ClearSelection()
    {
        StopAutoScroll();
        _selecting = _dragged = false;
        _anchor = _focus = null;
        _unit = SelectionUnit.Character;
        _initial = null;
        _pressedUrl = null;
    }

    /// <summary>Drops the selection, for example before the transcript is replaced.</summary>
    public void ResetTextSelection()
    {
        ClearSelection();
        _lastClick = null;
        RequestViewRender();
    }

    public bool HasSelection => SelectedText is not null;

    /// <summary>Copies the selected text. Returns false when nothing is selected or it failed.</summary>
    public Task<bool> CopySelectionAsync() => SelectedText is { } text ? CopyAsync(text) : Task.FromResult(false);

    private async Task<bool> CopyAsync(string text)
    {
        string? error = null;
        if (_options.CopySelection is { } copy)
        {
            try { error = await copy(text); }
            catch (Exception exception) { error = $"Copy failed: {exception.Message}"; }
        }
        else Terminal.Write($"\x1b]52;c;{Convert.ToBase64String(Encoding.UTF8.GetBytes(text))}\a");
        Flash(error is null ? "Copied!" : error.Length > 0 ? error : "Copy failed", error is null ? null : ErrorFlashDuration);
        return error is null;
    }

    /// <summary>The rows of a scroll view that show.</summary>
    private (int Top, int Bottom)? VisibleRows(LayoutBox? box)
    {
        if (box is null) return null;
        int top = Math.Max(0, box.Clip.Y), bottom = Math.Min(Terminal.Rows, box.Clip.Bottom) - 1;
        return bottom < top ? null : (top, bottom);
    }

    private Point PointAt(int x, int y, ScrollView? view)
    {
        if (view is not null && _layout?.Find(view) is { } box && VisibleRows(box) is { } rows)
        {
            var row = view.ScrollTop + Math.Clamp(y, rows.Top, rows.Bottom) - box.Rect.Y;
            return new(Math.Clamp(row, 0, Math.Max(0, box.Content.Count - 1)), Math.Clamp(x - box.Rect.X, 0, Math.Max(0, box.Rect.Width - 1)), view);
        }
        return new(Math.Clamp(y, 0, Math.Max(0, Terminal.Rows - 1)), Math.Clamp(x, 0, Math.Max(0, Terminal.Columns - 1)));
    }

    private IReadOnlyList<string> SourceLines(Point point) => point.View is null ? _screen : _layout?.Find(point.View)?.Content ?? [];

    private string LineAt(Point point) => SourceLines(point) is var lines && point.Row < lines.Count ? lines[point.Row] : "";

    /// <summary>The word at a place. Paths and similar text count as one word.</summary>
    private Span? WordAt(Point point)
    {
        var words = new List<(int Start, int End, bool Selectable, bool Joins)>();
        var column = 0;
        foreach (var segment in WordNavigation.Segment(AnsiText.Strip(LineAt(point))))
        {
            var end = column + AnsiText.VisibleWidth(segment.Text);
            var joins = segment.Text is "/" or "-" or "+" or "\\" or "~" or "_" or ".";
            words.Add((column, end, segment.IsWordLike || joins, joins));
            column = end;
        }
        var clicked = words.FindIndex(word => point.Column >= word.Start && point.Column < word.End);
        if (clicked < 0) return null;
        int first = clicked, last = clicked;
        while (first > 0 && Joined(words[first - 1], words[first])) first--;
        while (last < words.Count - 1 && Joined(words[last], words[last + 1])) last++;
        return new(point with { Column = words[first].Start }, point with { Column = words[last].End, IsEdge = true });

        static bool Joined((int, int, bool Selectable, bool Joins) left, (int, int, bool Selectable, bool Joins) right) =>
            left.Selectable && right.Selectable && (left.Joins || right.Joins);
    }

    private Span LineSpan(Point point) => new(point with { Column = 0 }, point with { Column = AnsiText.VisibleWidth(LineAt(point)), IsEdge = true });

    private void ExtendSelection(Point point)
    {
        if (_unit == SelectionUnit.Character || _initial is null) { _focus = point; return; }
        if ((_unit == SelectionUnit.Word ? WordAt(point) : LineSpan(point)) is not { } span) return;
        (_anchor, _focus) = span.Start.IsBefore(_initial.Start) ? (_initial.End, span.Start) : (_initial.Start, span.End);
    }

    private int CountClick(Point point, Span? word)
    {
        if (word is null) { _lastClick = null; return 1; }
        var now = Dispatcher.Now;
        var count = _lastClick is { } last && now - last.Time <= DoubleClickTime && last.Word == word ? last.Count % 3 + 1 : 1;
        _lastClick = (now, count, word);
        return count;
    }

    private void HandleSelection(MouseReport report)
    {
        if (report.Button != MouseButton.Left && !(report.Released && report.Button == MouseButton.None)) return;
        if (report.Released) EndSelection(report);
        else if (report.IsMotion)
        {
            if (!_selecting || _anchor is null) return;
            _dragged = true;
            _lastClick = null;
            _pressedUrl = null;
            ExtendSelection(PointAt(report.X, report.Y, _anchor.View));
            UpdateAutoScroll(report.X, report.Y);
            RequestViewRender();
        }
        else StartSelection(report);
    }

    private void StartSelection(MouseReport report)
    {
        ClearSelection();
        _selecting = true;
        var point = PointAt(report.X, report.Y, HasVisibleOverlay ? null : _layout?.ScrollViewsAt(report.X, report.Y).FirstOrDefault());
        var word = WordAt(point);
        _unit = CountClick(point, word) switch { 2 => SelectionUnit.Word, 3 => SelectionUnit.Line, _ => SelectionUnit.Character };
        _initial = _unit switch { SelectionUnit.Word => word, SelectionUnit.Line => LineSpan(point), _ => null };
        (_anchor, _focus) = (_initial?.Start ?? point, _initial?.End ?? point);
        if (_initial is null && report.Y < _screen.Length) _pressedUrl = AnsiText.HyperlinkAt(_screen[report.Y], report.X);
        RequestViewRender();
    }

    private void EndSelection(MouseReport report)
    {
        if (!_selecting || _anchor is null) return;
        _selecting = false;
        StopAutoScroll();
        var point = PointAt(report.X, report.Y, _anchor.View);
        ExtendSelection(point);
        RequestViewRender();
        if (!_dragged && (_anchor.Row, _anchor.Column, _anchor.View) == (point.Row, point.Column, point.View))
        {
            if (_pressedUrl is { } url && _options.OpenUrl is { } open)
            {
                ClearSelection();
                open(url);
                return;
            }
            var click = CreateEvent(MouseEventType.Click, report) with { Button = MouseButton.Left, ClickCount = _lastClick?.Count ?? 1 };
            if (DispatchMouse(click).Result is { } result)
            {
                ClearSelection();
                if (Apply(click, result)) RequestRender();
                return;
            }
        }
        _pressedUrl = null;
        if (CopyOnSelect) _ = CopySelectionAsync();
    }

    /// <summary>Scrolls while the mouse is held at the edge of the view.</summary>
    private void UpdateAutoScroll(int x, int y)
    {
        _dragPoint = (x, y);
        _autoScrollDirection = _anchor?.View is { } view && VisibleRows(_layout?.Find(view)) is { } rows ? y <= rows.Top ? -1 : y >= rows.Bottom ? 1 : 0 : 0;
        if (_autoScrollDirection == 0) StopAutoScroll();
        else _autoScroll ??= Dispatcher.ScheduleRepeating(AutoScrollInterval, AutoScroll);
    }

    private void AutoScroll()
    {
        if (_anchor?.View is not { } view || view.ScrollBy(_autoScrollDirection) != 0) { StopAutoScroll(); return; }
        ExtendSelection(PointAt(_dragPoint.X, _dragPoint.Y, view));
        RequestViewRender();
    }

    private void StopAutoScroll()
    {
        _autoScroll?.Dispose();
        _autoScroll = null;
    }

    private Span? Selection => _anchor is null || _focus is null || (_anchor.Row, _anchor.Column) == (_focus.Row, _focus.Column) ? null
        : _anchor.IsBefore(_focus) ? new(_anchor, _focus) : new(_focus, _anchor);

    /// <summary>The selected cells of a line. Wide characters are selected as a whole.</summary>
    private static (int Start, int End) SelectedCells(string line, int row, Span selection)
    {
        var width = AnsiText.VisibleWidth(line);
        int start = 0, end = width;
        if (row == selection.Start.Row) start = AnsiText.GraphemeCellsAt(line, selection.Start.Column)?.Start ?? Math.Min(selection.Start.Column, width);
        if (row == selection.End.Row)
            end = selection.End.IsEdge ? Math.Min(selection.End.Column, width) : AnsiText.GraphemeCellsAt(line, selection.End.Column)?.End ?? Math.Min(selection.End.Column + 1, width);
        return (start, end);
    }

    /// <summary>The selected text, or null.</summary>
    public string? SelectedText
    {
        get
        {
            if (Selection is not { } selection) return null;
            var source = SourceLines(selection.Start);
            var lines = new List<string>();
            for (var row = selection.Start.Row; row <= selection.End.Row; row++)
            {
                var line = row < source.Count ? source[row] : "";
                var (start, end) = SelectedCells(line, row, selection);
                lines.Add(AnsiText.Strip(AnsiText.Slice(line, start, Math.Max(0, end - start), strict: true)).TrimEnd());
            }
            var text = string.Join('\n', lines);
            return text.Length == 0 ? null : text;
        }
    }

    private void DrawSelection(string[] screen, LayoutFrame layout, int width)
    {
        if (Selection is not { } selection) return;
        int minRow = 0, maxRow = screen.Length - 1, minColumn = 0, maxColumn = width;
        if (selection.Start.View is { } view)
        {
            if (layout.Find(view) is not { } box) return;
            minRow = Math.Max(0, box.Clip.Y);
            maxRow = Math.Min(screen.Length, box.Clip.Bottom) - 1;
            minColumn = Math.Max(0, box.Clip.X);
            maxColumn = Math.Min(width, box.Clip.Right);
            Point OnScreen(Point point) => point with { Row = box.Rect.Y + point.Row - view.ScrollTop, Column = box.Rect.X + point.Column };
            selection = new(OnScreen(selection.Start), OnScreen(selection.End));
        }
        for (var row = Math.Max(minRow, selection.Start.Row); row <= Math.Min(maxRow, selection.End.Row); row++)
        {
            if (TerminalImages.IsImageLine(screen[row])) continue;
            var (start, end) = SelectedCells(screen[row], row, selection);
            screen[row] = StyleCells(screen[row], Math.Max(minColumn, start), Math.Min(maxColumn, end), Highlight);
        }
    }

    /// <summary>Reverses the colors, again after each style change inside the text.</summary>
    private static string Highlight(string text)
    {
        var result = new StringBuilder("\x1b[7m");
        for (var i = 0; i < text.Length;)
        {
            var length = AnsiText.SequenceLength(text, i);
            result.Append(text, i, Math.Max(1, length));
            i += Math.Max(1, length);
            if (length > 0 && text[i - 1] == 'm') result.Append("\x1b[7m");
        }
        return result.Append("\x1b[27m").ToString();
    }
}
