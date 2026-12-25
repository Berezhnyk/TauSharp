using System.Text;
using System.Text.RegularExpressions;

namespace TauSharp.CodingAgent;

public sealed record TextEdit(string OldText, string NewText);

/// <summary>Exact text replacement with a fallback that ignores trailing spaces and typographic characters.</summary>
public static partial class EditEngine
{
    readonly record struct Replacement(int Index, int Length, string Text);

    public static string ToLf(string s) => s.Replace("\r\n", "\n").Replace('\r', '\n');

    /// <summary>Applies all edits against the same original. Untouched text keeps its bytes, line endings included.</summary>
    public static (string Before, string After, string Written) Apply(string original, IReadOnlyList<TextEdit> edits, string path)
    {
        var text = ToLf(original);
        var list = edits.Select(e => new TextEdit(ToLf(e.OldText), ToLf(e.NewText))).ToList();
        string Which(int i) => list.Count == 1 ? "the exact text" : $"edits[{i}]";
        for (var i = 0; i < list.Count; i++) if (list[i].OldText.Length == 0) throw new ArgumentException($"{(list.Count == 1 ? "oldText" : $"edits[{i}].oldText")} must not be empty in {path}.");
        var fuzzy = list.Any(e => !text.Contains(e.OldText, StringComparison.Ordinal));
        var space = fuzzy ? Normalize(text) : text;
        var found = new List<(int Edit, Replacement R)>();
        for (var i = 0; i < list.Count; i++)
        {
            var old = list[i].OldText;
            var at = space.IndexOf(old, StringComparison.Ordinal);
            if (at < 0) { old = Normalize(old); at = old.Length == 0 ? -1 : space.IndexOf(old, StringComparison.Ordinal); }
            if (at < 0) throw new ArgumentException($"Could not find {Which(i)} in {path}. The old text must match exactly including all whitespace and newlines.");
            var count = Count(Normalize(space), Normalize(old));
            if (count > 1) throw new ArgumentException($"Found {count} occurrences of {(list.Count == 1 ? "the text" : $"edits[{i}]")} in {path}. The text must be unique. Please provide more context to make it unique.");
            found.Add((i, new(at, old.Length, list[i].NewText)));
        }
        found.Sort((a, b) => a.R.Index.CompareTo(b.R.Index));
        for (var i = 1; i < found.Count; i++)
            if (found[i - 1].R.Index + found[i - 1].R.Length > found[i].R.Index)
                throw new ArgumentException($"edits[{found[i - 1].Edit}] and edits[{found[i].Edit}] overlap in {path}. Merge them into one edit or target disjoint regions.");
        var reps = found.Select(f => f.R).ToList();
        if (fuzzy) reps = Widen(text, space, reps);
        var after = Splice(text, reps, 0);
        if (after == text) throw new ArgumentException($"No changes made to {path}. The replacement produced identical content.");
        return (text, after, WriteBack(original, reps));
    }

    static int Count(string s, string part) { if (part.Length == 0) return 1; int n = 0, i = 0; while ((i = s.IndexOf(part, i, StringComparison.Ordinal)) >= 0) { n++; i += part.Length; } return n; }

    static string Splice(string s, List<Replacement> reps, int offset)
    {
        var sb = new StringBuilder(); var pos = 0;
        foreach (var r in reps) { sb.Append(s, pos, r.Index - offset - pos).Append(r.Text); pos = r.Index - offset + r.Length; }
        return sb.Append(s, pos, s.Length - pos).ToString();
    }

    static string Normalize(string s) => Dashes().Replace(string.Join('\n', s.Normalize(NormalizationForm.FormKC).Split('\n').Select(l => l.TrimEnd())), "-")
        .Replace('\u2018', '\'').Replace('\u2019', '\'').Replace('\u201A', '\'').Replace('\u201B', '\'')
        .Replace('\u201C', '"').Replace('\u201D', '"').Replace('\u201E', '"').Replace('\u201F', '"')
        .Replace('\u00A0', ' ').Replace('\u202F', ' ').Replace('\u205F', ' ').Replace('\u3000', ' ');
    [GeneratedRegex("[\u2010-\u2015\u2212]")] private static partial Regex Dashes();

    static List<(int Start, int End)> Spans(string s)
    {
        var r = new List<(int, int)>(); var p = 0;
        while (p < s.Length) { var n = s.IndexOf('\n', p); var e = n < 0 ? s.Length : n + 1; r.Add((p, e)); p = e; }
        return r;
    }

    // Matches were found in the normalized text, so rewrite only the lines they touch and keep the others as they were.
    static List<Replacement> Widen(string original, string normalized, List<Replacement> reps)
    {
        var o = Spans(original); var n = Spans(normalized);
        if (o.Count != n.Count) throw new ArgumentException("The old text only matches after normalization, which changes the line count. Copy the text exactly from the file.");
        var groups = new List<(int First, int Last, List<Replacement> R)>();
        foreach (var r in reps)
        {
            var first = n.FindIndex(l => r.Index >= l.Start && r.Index < l.End);
            var last = first; while (last < n.Count - 1 && n[last].End < r.Index + r.Length) last++;
            if (groups.Count > 0 && first <= groups[^1].Last) { groups[^1].R.Add(r); groups[^1] = groups[^1] with { Last = Math.Max(last, groups[^1].Last) }; }
            else groups.Add((first, last, [r]));
        }
        return groups.Select(g => new Replacement(o[g.First].Start, o[g.Last].End - o[g.First].Start, Splice(normalized[n[g.First].Start..n[g.Last].End], g.R, n[g.First].Start))).ToList();
    }

    static string WriteBack(string original, List<Replacement> reps)
    {
        if (!original.Contains('\r')) return Splice(original, reps, 0);
        // Positions refer to LF text; every CRLF before a position shifts it by one.
        var sb = new StringBuilder(); int crlf = 0, next = original.IndexOf("\r\n", StringComparison.Ordinal), pos = 0;
        int Map(int i) { while (next >= 0 && next - crlf < i) { crlf++; next = original.IndexOf("\r\n", next + 2, StringComparison.Ordinal); } return i + crlf; }
        foreach (var r in reps)
        {
            var s = Map(r.Index);
            sb.Append(original, pos, s - pos);
            var lf = original.IndexOf('\n', Math.Min(s, original.Length)); if (lf < 0) lf = original.LastIndexOf('\n');
            var ending = lf < 0 ? "\r" : lf > 0 && original[lf - 1] == '\r' ? "\r\n" : "\n";
            sb.Append(ending == "\n" ? r.Text : r.Text.Replace("\n", ending));
            pos = Map(r.Index + r.Length);
        }
        return sb.Append(original, pos, original.Length - pos).ToString();
    }
}
