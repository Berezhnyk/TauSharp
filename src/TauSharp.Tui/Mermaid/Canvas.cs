namespace TauSharp.Tui.Diagrams;

/// <summary>A drawn diagram, before its cells become lines.</summary>
internal sealed record Drawing(Canvas Canvas, IReadOnlyList<string> Warnings, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? ClassDefinitions = null);

/// <summary>Where a line leaves a cell.</summary>
[Flags]
internal enum Sides : byte { None = 0, Up = 1, Down = 2, Left = 4, Right = 8, Vertical = Up | Down, Horizontal = Left | Right }

/// <summary>The kinds of lines that met in a cell.</summary>
[Flags]
internal enum Strokes : byte { None = 0, Dotted = 1, Thick = 2, Solid = 4 }

/// <summary>What the author attached to a node; its cells carry it.</summary>
internal sealed record CellOwner(string[]? Classes, string? Href);

/// <summary>
/// A grid of cells. Lines collect the sides they leave a cell on instead of characters, so crossings come out right in any
/// drawing order; <see cref="ResolveLines"/> turns them into characters at the end.
/// </summary>
internal sealed class Canvas(int width, int height)
{
    /// <summary>Larger diagrams are not drawn.</summary>
    public const int MaxCells = 1 << 21;

    /// <summary>The second cell of a wide character.</summary>
    private const string Continuation = "\0";

    private struct Cell
    {
        /// <summary>One grapheme cluster, or null when the cell is blank.</summary>
        public string? Text;
        public CellOwner? Owner;
        public MermaidRole Role;
        public Sides Sides;
        public Strokes Strokes;
        /// <summary>A box claimed the cell, so lines stay out.</summary>
        public bool IsOccupied;
    }

    private readonly Cell[] _cells = new Cell[width * height];

    public int Width => width;
    public int Height => height;

    /// <summary>The kind of the lines that are drawn next.</summary>
    public Strokes Stroke { get; set; } = Strokes.Solid;

    /// <summary>Given to the cells that are drawn next.</summary>
    public CellOwner? Owner { get; set; }

    private bool Contains(int x, int y) => (uint)x < (uint)width && (uint)y < (uint)height;
    private ref Cell At(int x, int y) => ref _cells[y * width + x];

    public void Set(int x, int y, string text, MermaidRole role)
    {
        if (!Contains(x, y)) return;
        ref var cell = ref At(x, y);
        cell.Text = text is " " or "\t" ? null : text;
        cell.Role = role;
        cell.Owner = Owner ?? cell.Owner;
    }

    /// <summary>Adds sides to a cell, unless a box claimed it. Borders stay borders.</summary>
    public void AddSides(int x, int y, Sides sides, MermaidRole role = MermaidRole.Edge)
    {
        if (!Contains(x, y)) return;
        ref var cell = ref At(x, y);
        if (cell.IsOccupied) return;
        cell.Sides |= sides;
        cell.Strokes |= Stroke;
        if (cell.Role != MermaidRole.Border) cell.Role = role;
        cell.Owner = Owner ?? cell.Owner;
    }

    /// <summary>Adds sides also to a claimed cell, so that a line can start at a border.</summary>
    public void Join(int x, int y, Sides sides)
    {
        if (!Contains(x, y)) return;
        ref var cell = ref At(x, y);
        cell.Sides |= sides;
        if (cell.Role != MermaidRole.Border) cell.Role = MermaidRole.Edge;
    }

    public void VerticalLine(int x, int y0, int y1)
    {
        var (first, last) = (Math.Min(y0, y1), Math.Max(y0, y1));
        for (var y = first; y <= last; y++) AddSides(x, y, (y > first ? Sides.Up : 0) | (y < last ? Sides.Down : 0));
    }

    public void HorizontalLine(int y, int x0, int x1)
    {
        var (first, last) = (Math.Min(x0, x1), Math.Max(x0, x1));
        for (var x = first; x <= last; x++) AddSides(x, y, (x > first ? Sides.Left : 0) | (x < last ? Sides.Right : 0));
    }

    /// <summary>Claims an area for a box.</summary>
    public void Occupy(int x, int y, int areaWidth, int areaHeight)
    {
        for (var cy = Math.Max(0, y); cy < Math.Min(height, y + areaHeight); cy++)
        {
            for (var cx = Math.Max(0, x); cx < Math.Min(width, x + areaWidth); cx++)
            {
                ref var cell = ref At(cx, cy);
                cell.IsOccupied = true;
                cell.Owner = Owner ?? cell.Owner;
            }
        }
    }

    /// <summary>Copies a finished canvas into this one.</summary>
    public void Insert(Canvas inner, int x, int y)
    {
        for (var row = 0; row < inner.Height; row++)
        {
            for (var column = 0; column < inner.Width; column++)
            {
                if (!Contains(x + column, y + row)) continue;
                ref var cell = ref At(x + column, y + row);
                var sides = cell.Sides;
                cell = inner.At(column, row);
                cell.Sides = sides;
                cell.IsOccupied = true;
            }
        }
    }

    public void Text(string text, int x, int y, MermaidRole role)
    {
        foreach (var (cluster, clusterWidth) in Labels.Measure(text))
        {
            for (var i = 0; i < clusterWidth; i++) Set(x + i, y, i == 0 ? cluster : Continuation, role);
            x += clusterWidth;
        }
    }

    /// <summary>Writes text and removes the lines under it.</summary>
    public void TextOverLines(string text, int x, int y, MermaidRole role)
    {
        for (var i = Labels.Width(text) - 1; i >= 0; i--) if (Contains(x + i, y)) At(x + i, y).Sides = Sides.None;
        Text(text, x, y, role);
    }

    /// <summary>Writes text up to the first cell that is not free.</summary>
    public void TextUntilBlocked(string text, int x, int y, MermaidRole role)
    {
        if (y >= height) return;
        foreach (var (cluster, clusterWidth) in Labels.Measure(text))
        {
            if (clusterWidth == 0) continue;
            if (x + clusterWidth > width || !IsFree(x, y, clusterWidth, Sides.Vertical | Sides.Horizontal)) break;
            for (var i = 0; i < clusterWidth; i++) Set(x + i, y, i == 0 ? cluster : Continuation, role);
            x += clusterWidth;
        }
    }

    /// <summary>Whether cells of a row have no text, no box and no line that leaves on one of the sides.</summary>
    public bool IsFree(int x, int y, int length, Sides sides)
    {
        for (var i = x; i < x + length; i++)
        {
            if (!Contains(i, y)) return false;
            ref var cell = ref At(i, y);
            if (cell.IsOccupied || cell.Text is not null || (cell.Sides & sides) != 0) return false;
        }
        return true;
    }

    /// <summary>Makes a part of a vertical line double.</summary>
    public void DoubleLine(int x, int y0, int y1)
    {
        for (var y = y0; y <= y1; y++) if (Contains(x, y) && At(x, y).Sides != Sides.None) At(x, y).Text = "║";
    }

    /// <summary>Turns collected sides into characters.</summary>
    public void ResolveLines()
    {
        foreach (ref var cell in _cells.AsSpan())
        {
            if (cell.Sides == Sides.None) continue;
            cell.Text = cell.Text switch
            {
                null => Glyphs.Line(cell.Sides, cell.Strokes),
                "═" or "║" => Glyphs.JoinDouble(cell.Text, cell.Sides),
                _ => cell.Text,
            };
        }
    }

    private static bool IsAuthored(MermaidRole role) => role is MermaidRole.Text or MermaidRole.EdgeLabel or MermaidRole.Title;

    /// <summary>Turns the diagram upside down. Text stays readable, because each row is kept.</summary>
    public void FlipVertically()
    {
        for (var y = 0; y < height / 2; y++)
        {
            var upper = _cells.AsSpan(y * width, width);
            var lower = _cells.AsSpan((height - 1 - y) * width, width);
            for (var x = 0; x < width; x++) (upper[x], lower[x]) = (lower[x], upper[x]);
        }
        foreach (ref var cell in _cells.AsSpan()) if (cell.Text is not null && !IsAuthored(cell.Role)) cell.Text = Glyphs.FlipVertically(cell.Text);
    }

    /// <summary>Mirrors the diagram, and turns each text back to its reading order.</summary>
    public void FlipHorizontally()
    {
        for (var y = 0; y < height; y++)
        {
            var row = _cells.AsSpan(y * width, width);
            row.Reverse();
            for (var x = 0; x < width;)
            {
                var role = row[x].Role;
                var start = x++;
                if (role is not (MermaidRole.Text or MermaidRole.EdgeLabel))
                {
                    if (row[start].Text is { } text && !IsAuthored(role)) row[start].Text = Glyphs.FlipHorizontally(text);
                    continue;
                }
                while (x < width && row[x].Role == role) x++;
                for (int i = start, j = x - 1; i < j; i++, j--) (row[i].Text, row[j].Text) = (row[j].Text, row[i].Text);
            }
        }
    }

    /// <summary>Joins cells of the same kind to spans. Blank rows at the start and the end are left out.</summary>
    public (List<IReadOnlyList<MermaidSpan>> Lines, int Width) ToLines()
    {
        var lines = new List<IReadOnlyList<MermaidSpan>>(height);
        var widest = 0;
        var text = new System.Text.StringBuilder();
        for (var y = 0; y < height; y++)
        {
            var row = _cells.AsSpan(y * width, width);
            var end = width;
            while (end > 0 && row[end - 1].Text is null) end--;
            widest = Math.Max(widest, end);
            if (end == 0 && lines.Count == 0) continue;

            var spans = new List<MermaidSpan>();
            for (var x = 0; x < end;)
            {
                ref var first = ref row[x];
                for (; x < end && (row[x].Text == Continuation || row[x].Role == first.Role && Equals(row[x].Owner, first.Owner)); x++)
                    if (row[x].Text != Continuation) text.Append(row[x].Text ?? " ");
                if (text.Length > 0) spans.Add(new(text.ToString(), first.Role, first.Owner?.Classes, first.Owner?.Href));
                text.Clear();
            }
            lines.Add(spans);
        }
        while (lines is [.., []]) lines.RemoveAt(lines.Count - 1);
        return (lines, widest);
    }
}
