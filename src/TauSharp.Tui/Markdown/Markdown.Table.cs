using Kind = TauSharp.Tui.MarkdownTokenKind;

namespace TauSharp.Tui;

public sealed partial class Markdown
{
    /// <summary>A column is at least as wide as its longest word, up to this width.</summary>
    private const int MaxWordWidth = 30;

    /// <summary>Ends all text styles, but not the background.</summary>
    private const string EndTextStyles = "\x1b[22;23;24;25;27;28;29;39m";

    private List<string> RenderTable(MarkdownToken token, int width, Style style)
    {
        var columns = token.Rows[0].Length;
        var available = width - (3 * columns + 1); // The rest is for borders and the spaces next to them.
        if (available < columns) return AnsiText.Wrap(token.Raw, width);

        var rows = token.Rows.Select(row => Array.ConvertAll(row, cell => RenderInline(cell.Children, style))).ToArray();
        var widths = FitColumns(rows, columns, available);

        var separator = Border("├─", "─┼─", "─┤");
        var lines = new List<string> { Border("┌─", "─┬─", "─┐") };
        for (var i = 0; i < rows.Length; i++)
        {
            if (i > 1) lines.Add(separator);
            var cells = rows[i].Select((text, column) => WrapCell(text, widths[column], OuterPrefix(style))).ToArray();
            var height = cells.Max(cell => cell.Count);
            for (var line = 0; line < height; line++)
            {
                var parts = cells.Select((cell, column) =>
                {
                    var text = line < cell.Count ? cell[line] : "";
                    text += new string(' ', Math.Max(0, widths[column] - AnsiText.VisibleWidth(text)));
                    return i == 0 ? theme.Bold(text) : text;
                });
                lines.Add($"│ {string.Join(" │ ", parts)} │");
            }
            if (i == 0) lines.Add(separator);
        }
        lines.Add(Border("└─", "─┴─", "─┘"));
        return lines;

        string Border(string left, string middle, string right) => left + string.Join(middle, widths.Select(w => new string('─', w))) + right;
    }

    private static List<string> WrapCell(string text, int width, string stylePrefix)
    {
        var lines = AnsiText.Wrap(text, Math.Max(1, width));
        // Styles of the text must not reach the padding and the border after it.
        for (var i = 0; i < lines.Count; i++) lines[i] += (i < lines.Count - 1 ? EndTextStyles : "") + stylePrefix;
        return lines;
    }

    private static int[] FitColumns(string[][] rows, int columns, int available)
    {
        var natural = new int[columns];
        var minimum = new int[columns];
        for (var i = 0; i < columns; i++)
        {
            natural[i] = rows.Max(row => AnsiText.VisibleWidth(row[i]));
            minimum[i] = Math.Max(1, rows.Max(row => LongestWord(row[i])));
        }

        if (minimum.Sum() > available) minimum = Share(Enumerable.Repeat(1, columns).ToArray(), minimum, available, giveRestInTurns: false);
        return natural.Sum() <= available
            ? [.. natural.Zip(minimum, Math.Max)]
            : Share(minimum, natural, available, giveRestInTurns: true);
    }

    /// <summary>Widens columns from their minimum toward the wanted width, each in proportion to what it lacks.</summary>
    private static int[] Share(int[] minimum, int[] wanted, int available, bool giveRestInTurns)
    {
        var rest = Math.Max(0, available - minimum.Sum());
        var missing = minimum.Zip(wanted, (min, want) => Math.Max(0, want - min)).ToArray();
        var total = missing.Sum();
        var widths = minimum.Zip(missing, (min, lack) => min + (total > 0 ? (int)((double)lack / total * rest) : 0)).ToArray();

        rest = available - widths.Sum();
        if (!giveRestInTurns)
        {
            for (var i = 0; i < widths.Length && rest > 0; i++, rest--) widths[i]++;
            return widths;
        }
        for (var grew = true; grew && rest > 0;)
        {
            grew = false;
            for (var i = 0; i < widths.Length && rest > 0; i++)
            {
                if (widths[i] >= wanted[i]) continue;
                widths[i]++;
                rest--;
                grew = true;
            }
        }
        return widths;
    }

    private static int LongestWord(string text)
    {
        var longest = 0;
        for (var start = 0; start < text.Length;)
        {
            var end = start;
            while (end < text.Length && !AnsiText.IsWhitespace(text[end])) end++;
            if (end > start) longest = Math.Max(longest, AnsiText.VisibleWidth(text[start..end]));
            start = end + 1;
        }
        return Math.Min(longest, MaxWordWidth);
    }
}
