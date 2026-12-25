namespace TauSharp.Tui;

/// <summary>Wraps a line of an editor. Unlike <see cref="AnsiText.Wrap"/> it keeps all spaces, so each character has its place.</summary>
internal static class WordWrap
{
    /// <summary>A row of a wrapped line: characters <paramref name="Start"/> to <paramref name="End"/>.</summary>
    public readonly record struct Row(int Start, int End);

    /// <param name="segments">The parts of the line that stay together where possible. By default its characters.</param>
    public static List<Row> Wrap(string line, int width, IEnumerable<string>? segments = null)
    {
        if (width <= 0 || AnsiText.VisibleWidth(line) <= width) return [new(0, line.Length)];
        var rows = new List<Row>();
        var parts = (segments ?? Graphemes.Enumerate(line)).ToArray();
        int index = 0, rowStart = 0, rowWidth = 0;
        int breakIndex = -1, breakWidth = 0; // The last place where a row may end
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var partWidth = AnsiText.VisibleWidth(part);
            if (rowWidth + partWidth > width)
            {
                if (breakIndex >= 0 && rowWidth - breakWidth + partWidth <= width)
                {
                    rows.Add(new(rowStart, breakIndex));
                    rowStart = breakIndex;
                    rowWidth -= breakWidth;
                }
                else if (rowStart < index)
                {
                    rows.Add(new(rowStart, index));
                    rowStart = index;
                    rowWidth = 0;
                }
                breakIndex = -1;
            }
            if (partWidth > width)
            {
                // Wider than the editor, such as a paste marker. It still counts as one part for the cursor.
                if (part.Length > Graphemes.NextLength(part))
                {
                    var inner = Wrap(part, width);
                    for (var j = 0; j < inner.Count - 1; j++) rows.Add(new(index + inner[j].Start, index + inner[j].End));
                    rowStart = index + inner[^1].Start;
                    rowWidth = AnsiText.VisibleWidth(part[inner[^1].Start..]);
                }
                else rowWidth = partWidth;
                breakIndex = -1;
                index += part.Length;
                continue;
            }
            index += part.Length;
            rowWidth += partWidth;
            if (i + 1 < parts.Length && !IsSpace(parts[i + 1]) && (IsSpace(part) || IsCjk(part) || IsCjk(parts[i + 1]))) (breakIndex, breakWidth) = (index, rowWidth);
        }
        rows.Add(new(rowStart, line.Length));
        return rows;
    }

    private static bool IsSpace(string part) => part.Length == 1 && AnsiText.IsWhitespace(part[0]);
    private static bool IsCjk(string part) => part.Length < 10 && AnsiText.IsCjkBreak(part);
}
