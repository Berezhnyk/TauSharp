namespace TauSharp.Tui;

/// <summary>
/// The output of a container's children, kept from frame to frame. An unchanged part keeps its identity, so frames of a long transcript
/// compare references instead of lines, and nested containers are joined once instead of on every level.
/// </summary>
internal sealed class ChildLines
{
    /// <summary>One child's output: its lines, or the child lines of a nested plain container.</summary>
    private readonly record struct Entry(IReadOnlyList<string>? Lines, ChildLines? Nested)
    {
        public int Height => Lines?.Count ?? Nested!.Height;
    }

    private readonly IComponent[] _children;
    private readonly Entry[] _entries;
    private string[]? _joined;

    private ChildLines(int width, IComponent[] children, Entry[] entries)
    {
        (Width, _children, _entries) = (width, children, entries);
        foreach (var entry in entries) Height += entry.Height;
    }

    public int Width { get; }
    public int Height { get; }

    /// <summary>Renders each child once. Returns <paramref name="previous"/> itself when nothing changed.</summary>
    public static ChildLines Render(IReadOnlyList<IComponent> children, int width, ChildLines? previous)
    {
        var reusable = previous is not null && previous.Width == width && previous._children.Length == children.Count ? previous : null;
        Entry[]? entries = reusable is null ? new Entry[children.Count] : null;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            var entry = child is Container { JoinsChildrenOnly: true } container ? new Entry(null, container.RenderChildLines(width)) : new Entry(child.Render(width), null);
            if (entries is null)
            {
                ref var old = ref reusable!._entries[i];
                if (reusable._children[i] == child)
                {
                    if (ReferenceEquals(old.Lines, entry.Lines) && old.Nested == entry.Nested) continue;
                    if (old.Lines is not null && entry.Lines is not null && SameLines(old.Lines, entry.Lines))
                    {
                        old = entry; // The next frame compares by identity
                        continue;
                    }
                }
                entries = new Entry[children.Count];
                Array.Copy(reusable._entries, entries, i);
            }
            entries[i] = entry;
        }
        return entries is null ? reusable! : new(width, [.. children], entries);
    }

    private static bool SameLines(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    /// <summary>All lines. Copies them on the first call, and returns the same array after that.</summary>
    public IReadOnlyList<string> Join()
    {
        if (_joined is not null) return _joined;
        var lines = new string[Height];
        CopyTo(lines, 0);
        return _joined = lines;
    }

    private int CopyTo(string[] target, int at)
    {
        foreach (var entry in _entries)
        {
            if (entry.Nested is not null) { at = entry.Nested.CopyTo(target, at); continue; }
            var lines = entry.Lines!;
            for (var i = 0; i < lines.Count; i++) target[at++] = lines[i];
        }
        return at;
    }

    /// <summary>Sends a mouse event to the child at its row.</summary>
    public MouseResult? DispatchMouse(MouseEvent e)
    {
        var top = 0;
        for (var i = 0; i < _entries.Length; i++)
        {
            var height = _entries[i].Height;
            if (e.Y >= top && e.Y < top + height) return MouseDispatch.Dispatch(_children[i], e with { Y = e.Y - top, Height = height });
            top += height;
        }
        return null;
    }

    /// <summary>
    /// A place in the output that survives rewrapping: the child, found by its path, and the amount of text above the place in it.
    /// </summary>
    /// <param name="BlankRowsAbove">For a place on a blank row, the blank rows right above it. Otherwise -1.</param>
    public sealed record Anchor(int[] Path, IComponent Component, int TextBefore, int BlankRowsAbove);

    public Anchor? AnchorAt(int row)
    {
        var path = new List<int>();
        var current = this;
        while (true)
        {
            var index = 0;
            while (index < current._entries.Length && row >= current._entries[index].Height) row -= current._entries[index++].Height;
            if (index == current._entries.Length) return null;
            path.Add(index);
            var entry = current._entries[index];
            if (entry.Nested is not null) { current = entry.Nested; continue; }
            var lines = entry.Lines!;
            var before = 0;
            for (var i = 0; i < row; i++) before += CountText(lines[i]);
            var blank = -1;
            if (CountText(lines[row]) == 0)
                for (blank = 0; blank < row && CountText(lines[row - blank - 1]) == 0;) blank++;
            return new([.. path], current._children[index], before, blank);
        }
    }

    /// <summary>The row that shows a place now, or null when another component is there.</summary>
    public int? RowOf(Anchor anchor)
    {
        var current = this;
        var top = 0;
        IReadOnlyList<string>? lines = null;
        for (var depth = 0; depth < anchor.Path.Length; depth++)
        {
            var index = anchor.Path[depth];
            if (index >= current._entries.Length) return null;
            for (var i = 0; i < index; i++) top += current._entries[i].Height;
            var entry = current._entries[index];
            if (depth == anchor.Path.Length - 1)
            {
                if (entry.Lines is null || current._children[index] != anchor.Component) return null;
                lines = entry.Lines;
            }
            else if (entry.Nested is null) return null;
            else current = entry.Nested;
        }
        if (lines is null) return null;
        int row = 0, count = 0;
        if (anchor.BlankRowsAbove < 0)
        {
            // The row with the first character after the text above
            while (row < lines.Count && count + CountText(lines[row]) <= anchor.TextBefore) count += CountText(lines[row++]);
        }
        else
        {
            while (row < lines.Count && count < anchor.TextBefore) count += CountText(lines[row++]);
            for (var blank = 0; blank < anchor.BlankRowsAbove && row + 1 < lines.Count && CountText(lines[row + 1]) == 0; blank++) row++;
        }
        return top + Math.Min(row, Math.Max(0, lines.Count - 1));
    }

    /// <summary>Characters whose number does not depend on the width: no spaces, borders or escape sequences.</summary>
    private static int CountText(string line)
    {
        var count = 0;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\x1b') i += Math.Max(0, AnsiText.SequenceLength(line, i) - 1);
            else if (c > ' ' && c != '\u00a0' && c is < '\u2500' or > '\u259f') count++;
        }
        return count;
    }
}
