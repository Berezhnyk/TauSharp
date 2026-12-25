using System.Globalization;
using System.Text;
using TauSharp.Tui;

namespace TauSharp.Extensions.BuiltIn;

/// <summary>Width-aware helpers for lines that contain terminal color codes.</summary>
static class TextLines
{
    public const string Reset = "\e[0m";

    /// <summary>Splits text into escape sequences, which take no cells, and user-perceived characters with their width.</summary>
    static IEnumerable<(string Text, int Width)> Parts(string line)
    {
        for (var i = 0; i < line.Length;)
        {
            if (line[i] == '\e')
            {
                var end = i + 1;
                if (end < line.Length && line[end] == '[') { end++; while (end < line.Length && line[end] is < '@' or > '~') end++; end++; }
                else if (end < line.Length && line[end] == ']') { while (end < line.Length && line[end] != '\a' && !(line[end] == '\\' && line[end - 1] == '\e')) end++; end++; }
                else end++;
                end = Math.Min(end, line.Length);
                yield return (line[i..end], 0);
                i = end;
                continue;
            }
            var length = StringInfo.GetNextTextElementLength(line.AsSpan(i));
            var element = line.Substring(i, length);
            yield return char.IsControl(element[0]) ? ("", 0) : (element, CellsOf(element));
            i += length;
        }
    }

    static int CellsOf(string element)
    {
        Rune.DecodeFromUtf16(element, out var r, out _);
        if (Rune.GetUnicodeCategory(r) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format) return 0;
        return element.Contains('\uFE0F') || r.Value is >= 0x1100 and <= 0x115F or >= 0x2E80 and <= 0x303E or >= 0x3041 and <= 0xA4CF or >= 0xAC00 and <= 0xD7A3 or >= 0xF900 and <= 0xFAFF
            or >= 0xFE30 and <= 0xFE6F or >= 0xFF00 and <= 0xFF60 or >= 0xFFE0 and <= 0xFFE6 or >= 0x1F300 and <= 0x1F64F or >= 0x1F680 and <= 0x1F6FF or >= 0x1F900 and <= 0x1F9FF or >= 0x20000 and <= 0x3FFFD ? 2 : 1;
    }

    public static int Width(string line) => Parts(line).Sum(p => p.Width);

    /// <summary>Cuts a line to <paramref name="width"/> cells.</summary>
    public static string Truncate(string line, int width)
    {
        if (Width(line) <= width) return line;
        var sb = new StringBuilder();
        var used = 0;
        foreach (var (text, w) in Parts(line)) { if (used + w > width) break; sb.Append(text); used += w; }
        return sb.Append(Reset).ToString();
    }

    /// <summary>Breaks a line into rows of at most <paramref name="width"/> cells, at spaces where possible, repeating the active colors.</summary>
    public static List<string> Wrap(string line, int width)
    {
        width = Math.Max(1, width);
        if (Width(line) <= width) return [line];
        var rows = new List<string>();
        var row = new List<(string Text, int Width)>();
        var styles = "";
        int used = 0, space = -1;
        void Emit(int count)
        {
            var text = string.Concat(row.Take(count).Select(p => p.Text));
            rows.Add(styles + text + (styles.Length > 0 || text.Contains('\e') ? Reset : ""));
            foreach (var (code, w) in row.Take(count)) if (w == 0 && code.StartsWith("\e[") && code.EndsWith('m')) styles = code is "\e[m" or Reset ? "" : styles + code;
            row.RemoveRange(0, count);
            used = row.Sum(p => p.Width);
            space = -1;
        }
        foreach (var part in Parts(line))
        {
            if (used + part.Width > width) Emit(space > 0 ? space : row.Count);
            row.Add(part);
            used += part.Width;
            if (part.Text == " ") space = row.Count;
        }
        if (row.Count > 0) Emit(row.Count);
        return rows;
    }
}

/// <summary>Text that wraps to the available width.</summary>
/// <param name="maxRows">Shows only the first rows and then <paramref name="more"/> with the number of hidden ones.</param>
sealed class TextBlock(string text, int indent = 0, int? maxRows = null, Func<int, string>? more = null) : IComponent
{
    public IReadOnlyList<string> Render(int width)
    {
        var rows = text.Split('\n').SelectMany(l => TextLines.Wrap(l, width - indent)).Select(l => new string(' ', Math.Min(indent, width)) + l).ToList();
        if (maxRows is not { } max || rows.Count <= max) return rows;
        var hidden = rows.Count - max;
        rows.RemoveRange(max, hidden);
        if (more is not null) rows.Add(TextLines.Truncate(more(hidden), width));
        return rows;
    }
}

sealed class Stack(params IReadOnlyList<IComponent> children) : IComponent
{
    public IReadOnlyList<string> Render(int width) => children.SelectMany(c => c.Render(width)).ToList();
    public void Invalidate() { foreach (var c in children) c.Invalidate(); }
}
