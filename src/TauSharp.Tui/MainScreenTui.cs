using System.Text;

namespace TauSharp.Tui;

/// <summary>
/// Draws into the normal screen, below the shell's output, so that the terminal's scrollback holds the whole conversation. Writes only the
/// rows that changed.
/// </summary>
public sealed class MainScreenTui(ITerminal terminal, IUiDispatcher dispatcher, bool showHardwareCursor = false) : TuiBase(terminal, dispatcher, showHardwareCursor)
{
    private const string BeginSync = "\x1b[?2026h", EndSync = "\x1b[?2026l", ClearLine = "\x1b[2K";
    private const string KittyPrefix = "\x1b_G";
    // Stands for a row with unknown content. No line equals it, so the next frame draws the row.
    private const string UnknownLine = "\x1b_pi:redraw\a";
    private static readonly IReadOnlySet<int> NoRows = new HashSet<int>();

    /// <summary>The lines of a frame, ready for the terminal except for the reset at the end of each text line.</summary>
    /// <param name="Raw">The components' output that the lines were made from.</param>
    /// <param name="PureRows">Rows above this one depend on nothing but their raw line. The next frame can take them over.</param>
    /// <param name="KittyRows">Rows that can hold a Kitty image.</param>
    private sealed record Frame(IReadOnlyList<string> Raw, string[] Lines, int PureRows, IReadOnlySet<int> KittyRows)
    {
        public static readonly Frame Empty = new([], [], 0, NoRows);
    }

    private readonly StringBuilder _output = new();
    private Frame _previous = Frame.Empty;
    private HashSet<int> _previousImages = [];
    private int _previousWidth, _previousHeight;
    private int _cursorRow; // Where the terminal's cursor really is, counted from the first line of the content
    private int _maxLines; // The rows that were ever used. Shrinking content leaves them empty.
    private int _viewportTop;

    /// <summary>What is on the screen, to continue there after another interface used the terminal.</summary>
    public sealed class RenderState
    {
        internal string[] Lines { get; init; } = [];
        internal (int Width, int Height, int CursorRow, int MaxLines, int ViewportTop) Values { get; init; }
    }

    public RenderState CaptureRenderState() =>
        new() { Lines = _previous.Lines, Values = (_previousWidth, _previousHeight, _cursorRow, _maxLines, _viewportTop) };

    public void RestoreRenderState(RenderState state)
    {
        // Images may be gone from the terminal.
        _previous = Frame.Empty with { Lines = [.. state.Lines.Select(line => TerminalImages.IsImageLine(line) ? UnknownLine : line)] };
        _previousImages = [];
        (_previousWidth, _previousHeight, _cursorRow, _maxLines, _viewportTop) = state.Values;
    }

    protected override void ResetRenderState()
    {
        _previous = Frame.Empty; // Keeps the image ids, which the full redraw deletes
        _previousWidth = _previousHeight = -1;
        _cursorRow = _maxLines = _viewportTop = 0;
    }

    public override bool ShowHardwareCursor
    {
        get => base.ShowHardwareCursor;
        set
        {
            if (value != base.ShowHardwareCursor) _previous = _previous with { PureRows = 0 }; // Drawn cursors look different now
            base.ShowHardwareCursor = value;
        }
    }

    protected override void BeforeTerminalStop(bool preserveScreen)
    {
        if (preserveScreen || _previous.Lines.Length == 0) return;
        // Leave the cursor below the content for the shell.
        _output.Append(' ');
        MoveRows(_previous.Lines.Length - _cursorRow);
        _output.Append("\r\n");
        Flush();
    }

    private void MoveRows(int rows)
    {
        if (rows > 0) _output.Append("\x1b[").Append(rows).Append('B');
        else if (rows < 0) _output.Append("\x1b[").Append(-rows).Append('A');
    }

    private void Flush()
    {
        if (_output.Length == 0) return;
        Terminal.Write(_output.ToString());
        _output.Clear();
        if (_output.Capacity > 1 << 20) _output.Capacity = 1 << 12;
    }

    /// <summary>
    /// Renders the components. Rows above the bottom screen depend only on their component's line, as overlays and the cursor are on the
    /// bottom screen. So such a row is taken from the last frame when the component returned the same string object. Then a frame of a long
    /// transcript does real work only for changed lines and the bottom screen.
    /// </summary>
    private (Frame Frame, (int Row, int Column)? Cursor) PrepareFrame(int width, int height)
    {
        var raw = Render(width);
        var pureRows = Math.Max(0, raw.Count - height);
        var reuseEnd = _previousWidth == width ? Math.Min(_previous.PureRows, pureRows) : 0;
        var lines = new string[raw.Count];
        var kittyRows = new HashSet<int>();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = raw[i];
            if (i < reuseEnd && ReferenceEquals(line, _previous.Raw[i]))
            {
                lines[i] = _previous.Lines[i];
                if (_previous.KittyRows.Contains(i)) kittyRows.Add(i);
                continue;
            }
            line = ResolveFakeCursors(LineComposer.StripZoneMarkers(line));
            lines[i] = i < pureRows ? Prepare(line, i) : line;
        }

        if (HasOverlayEntries)
        {
            var composited = CompositeOverlays(lines, width, height);
            // An overlay also hides images that start above the bottom screen. Those rows must not be reused.
            for (var i = Math.Max(0, pureRows - TerminalImages.MaxKittyRows); i < pureRows; i++)
            {
                if (ReferenceEquals(composited[i], lines[i])) continue;
                pureRows = i;
                break;
            }
            lines = composited;
        }

        var cursor = ExtractCursor(lines, height);
        for (var i = pureRows; i < lines.Length; i++) lines[i] = Prepare(lines[i], i);
        return (new(raw, lines, pureRows, kittyRows), cursor);

        string Prepare(string line, int row)
        {
            if (!TerminalImages.IsImageLine(line)) return LineComposer.Prepare(line, width);
            if (line.Contains(KittyPrefix, StringComparison.Ordinal)) kittyRows.Add(row);
            return line;
        }
    }

    private void Commit(Frame frame, int width, int height)
    {
        _previous = frame;
        _previousImages.Clear();
        foreach (var row in frame.KittyRows)
            if (ImageId(frame.Lines[row]) is { } id) _previousImages.Add(id);
        (_previousWidth, _previousHeight) = (width, height);
    }

    private static int? ImageId(string line) => TerminalImages.KittyControls(line) is { } controls ? TerminalImages.Control(controls, 'i') : null;

    /// <summary>The rows an image line covers: itself and the empty lines below it that were left for it.</summary>
    private static int ReservedRows(string[] lines, int index, int last)
    {
        var rows = TerminalImages.KittyControls(lines[index]) is { } controls ? TerminalImages.Control(controls, 'r') ?? 1 : 1;
        var reserved = 1;
        while (reserved < rows && index + reserved <= last && !TerminalImages.IsImageLine(lines[index + reserved]) && AnsiText.VisibleWidth(lines[index + reserved]) == 0) reserved++;
        return reserved;
    }

    /// <summary>Widens the changed rows, so that images that changed in part are drawn as a whole.</summary>
    private static void ExpandForImages(Frame frame, int first, int last, ref int from, ref int to)
    {
        foreach (var row in frame.KittyRows)
        {
            if (ImageId(frame.Lines[row]) is null) continue;
            var end = row + ReservedRows(frame.Lines, row, frame.Lines.Length - 1) - 1;
            if (row < first && (row > last || end < first)) continue;
            from = Math.Min(from, row);
            to = Math.Max(to, end);
        }
    }

    private void WriteLine(string line)
    {
        _output.Append(line);
        if (!TerminalImages.IsImageLine(line)) _output.Append(LineComposer.Reset);
    }

    private void DrawAll(Frame frame, (int, int)? cursor, int width, int height, bool clear)
    {
        FullRedraws++;
        _output.Clear().Append(BeginSync);
        if (clear)
        {
            foreach (var id in _previousImages) _output.Append(TerminalImages.DeleteKitty(id));
            _output.Append("\x1b[2J\x1b[H\x1b[3J"); // The screen, then the scrollback
        }
        var lines = frame.Lines;
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) _output.Append("\r\n");
            var reserved = frame.KittyRows.Contains(i) ? ReservedRows(lines, i, lines.Length - 1) : 1;
            if (reserved > 1 && reserved <= height)
            {
                // Scroll first, because an image that does not fit is cut.
                for (var row = 1; row < reserved; row++) _output.Append("\r\n");
                MoveRows(1 - reserved);
                _output.Append(lines[i]);
                MoveRows(reserved - 1);
                i += reserved - 1;
            }
            else WriteLine(lines[i]);
            if (_output.Length > 1 << 20) Flush();
        }
        _output.Append(EndSync);
        Flush();
        _cursorRow = Math.Max(0, lines.Length - 1);
        _maxLines = clear ? lines.Length : Math.Max(_maxLines, lines.Length);
        _viewportTop = Math.Max(0, lines.Length - height);
        PlaceCursor(cursor, lines.Length);
        Commit(frame, width, height);
    }

    protected override void RenderFrame()
    {
        int width = Math.Max(1, Terminal.Columns), height = Math.Max(1, Terminal.Rows);
        var widthChanged = _previousWidth != 0 && _previousWidth != width;
        var heightChanged = _previousHeight != 0 && _previousHeight != height;
        var viewportTop = heightChanged ? Math.Max(0, (_previousHeight > 0 ? _viewportTop + _previousHeight : height) - height) : _viewportTop;

        var (frame, cursor) = PrepareFrame(width, height);
        ContentChanged = false;
        var lines = frame.Lines;
        var old = _previous.Lines;

        // Termux changes the height each time its keyboard shows or hides. Drawing everything would replay the whole transcript.
        if (old.Length == 0 && !widthChanged && !heightChanged) { DrawAll(frame, cursor, width, height, clear: false); return; }
        if (widthChanged || heightChanged && !Env.Has("TERMUX_VERSION") || ClearOnShrink && lines.Length < _maxLines && !HasOverlayEntries)
        {
            DrawAll(frame, cursor, width, height, clear: true);
            return;
        }

        var shared = Math.Min(lines.Length, old.Length);
        var first = 0;
        while (first < shared && lines[first] == old[first]) first++;
        if (first == shared && lines.Length == old.Length)
        {
            PlaceCursor(cursor, lines.Length);
            Commit(frame, width, height);
            _viewportTop = viewportTop;
            return;
        }
        var last = Math.Max(lines.Length, old.Length) - 1;
        if (lines.Length == old.Length)
            while (lines[last] == old[last]) last--;
        int from = first, to = last;
        ExpandForImages(_previous, first, last, ref from, ref to);
        ExpandForImages(frame, first, last, ref from, ref to);
        (first, last) = (from, to);

        // Only the visible part can be changed. When lines were only removed, the cursor goes to the last remaining line.
        var onlyRemoved = first >= lines.Length;
        if ((onlyRemoved ? Math.Max(0, lines.Length - 1) : first) < viewportTop || onlyRemoved && old.Length - lines.Length > height)
        {
            DrawAll(frame, cursor, width, height, clear: true);
            return;
        }

        _output.Clear().Append(BeginSync);
        foreach (var row in _previous.KittyRows)
            if (row >= first && row <= last && ImageId(old[row]) is { } id) _output.Append(TerminalImages.DeleteKitty(id));

        if (onlyRemoved) RemoveLines(lines.Length, old.Length, viewportTop);
        else if (!DrawRange(frame, first, last, old.Length, viewportTop, height))
        {
            DrawAll(frame, cursor, width, height, clear: true);
            return;
        }
        _output.Append(EndSync);
        Flush();
        PlaceCursor(cursor, lines.Length);
        Commit(frame, width, height);
    }

    private void RemoveLines(int count, int oldCount, int viewportTop)
    {
        var target = Math.Max(0, count - 1);
        MoveRows(target - _cursorRow);
        _output.Append('\r');
        var extra = oldCount - count;
        var offset = count == 0 ? 0 : 1;
        MoveRows(offset);
        for (var i = 0; i < extra; i++)
        {
            _output.Append('\r').Append(ClearLine);
            if (i < extra - 1) MoveRows(1);
        }
        MoveRows(-(extra - 1 + offset));
        _cursorRow = target;
        _viewportTop = viewportTop;
    }

    /// <summary>Writes the changed rows. Returns false when an image is higher than the screen.</summary>
    private bool DrawRange(Frame frame, int first, int last, int oldCount, int viewportTop, int height)
    {
        var lines = frame.Lines;
        var append = lines.Length > oldCount && first == oldCount && first > 0;
        var target = append ? first - 1 : first;
        var cursorScreenRow = _cursorRow - viewportTop;
        var scroll = target - (viewportTop + height - 1);
        if (scroll > 0)
        {
            MoveRows(height - 1 - Math.Clamp(cursorScreenRow, 0, height - 1));
            for (var i = 0; i < scroll; i++) _output.Append("\r\n");
            viewportTop += scroll;
        }
        else MoveRows(target - viewportTop - cursorScreenRow);
        _output.Append(append ? "\r\n" : "\r");

        var end = Math.Min(last, lines.Length - 1);
        for (var i = first; i <= end; i++)
        {
            if (i > first) _output.Append("\r\n");
            var reserved = frame.KittyRows.Contains(i) ? ReservedRows(lines, i, end) : 1;
            if (reserved > height) return false;
            _output.Append(ClearLine);
            if (reserved > 1)
            {
                for (var row = 1; row < reserved; row++) _output.Append("\r\n").Append(ClearLine);
                MoveRows(1 - reserved);
                _output.Append(lines[i]);
                MoveRows(reserved - 1);
                i += reserved - 1;
            }
            else WriteLine(lines[i]);
        }

        if (oldCount > lines.Length)
        {
            MoveRows(lines.Length - 1 - end);
            end = lines.Length - 1;
            for (var i = lines.Length; i < oldCount; i++) _output.Append("\r\n").Append(ClearLine);
            MoveRows(lines.Length - oldCount);
        }
        _cursorRow = end;
        _maxLines = Math.Max(_maxLines, lines.Length);
        _viewportTop = Math.Max(viewportTop, end - height + 1);
        return true;
    }

    /// <summary>Moves the terminal's cursor to the marker, also while it is hidden: input methods open their windows there.</summary>
    private void PlaceCursor((int Row, int Column)? cursor, int lineCount)
    {
        if (cursor is not { } position || lineCount == 0)
        {
            Terminal.HideCursor();
            return;
        }
        var row = Math.Clamp(position.Row, 0, lineCount - 1);
        MoveRows(row - _cursorRow);
        _output.Append("\x1b[").Append(position.Column + 1).Append('G').Append(ShowHardwareCursor ? "\x1b[?25h" : "\x1b[?25l");
        _cursorRow = row;
        Flush();
    }
}
