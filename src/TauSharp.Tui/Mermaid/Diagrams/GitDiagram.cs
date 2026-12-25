using System.Text.RegularExpressions;

namespace TauSharp.Tui.Diagrams;

/// <summary><c>gitGraph</c>, drawn like <c>git log --graph</c>: the newest commit first, and a column for each branch.</summary>
internal sealed partial class GitDiagram
{
    private const string Bullet = "●";

    private sealed record Commit(int Lane, string Id, string? Tag, int? MergedLane = null);

    /// <param name="Fork">The commit where the branch starts.</param>
    private sealed record Branch(string Name, int? Fork)
    {
        public int? Head { get; set; }
    }

    /// <summary>A row with a commit, or one where the lane of a branch opens below its merge or closes above its fork.</summary>
    private readonly record struct Row(int Commit, int Lane, bool IsOpening = false);
    private const int NoCommit = -1;

    [GeneratedRegex("(id|tag)\\s*:\\s*\"([^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex Attribute { get; }

    private readonly List<Branch> _branches = [new("main", null)];
    private readonly List<Commit> _commits = [];
    private readonly List<string> _warnings = [];
    private int _lane;
    private int _unnamed;

    public static Drawing? Draw(string source)
    {
        var diagram = new GitDiagram();
        foreach (var statement in Statements.Of(source).Skip(1))
        {
            if (diagram._commits.Count >= Graph.MaxEdges)
            {
                diagram._warnings.Add($"diagram truncated: commit cap ({Graph.MaxEdges}) reached");
                break;
            }
            if (!diagram.Read(statement)) diagram._warnings.Add(Statements.Unreadable(statement));
        }
        return diagram._commits.Count == 0 ? null : new(diagram.Draw(), diagram._warnings);
    }

    private bool Read(string statement)
    {
        var keyword = Statements.FirstWord(statement);
        var rest = statement[keyword.Length..].Trim();
        switch (keyword.ToLowerInvariant())
        {
            case "commit":
                var (id, tag) = ReadAttributes(rest);
                AddCommit(id ?? $"c{_unnamed++}", tag);
                return true;
            case "cherry-pick":
                (id, tag) = ReadAttributes(rest);
                AddCommit(id is null ? $"c{_unnamed++}" : $"⟲ {id}", tag);
                return true;
            case "branch":
                var (name, _) = ReadName(rest);
                // It starts at the last commit of the current branch, not at the newest one.
                if (name is null || FindLane(name) >= 0 || (_branches[_lane].Head ?? _branches[_lane].Fork) is not { } fork) return false;
                _lane = _branches.Count;
                _branches.Add(new(name, fork));
                return true;
            case "checkout" or "switch":
                if (FindLane(ReadName(rest).Name) is not (>= 0 and var lane)) return false;
                _lane = lane;
                return true;
            case "merge":
                (name, var attributes) = ReadName(rest);
                lane = FindLane(name);
                if (lane < 0 || lane == _lane) return false;
                (id, tag) = ReadAttributes(attributes);
                AddCommit(id ?? "", tag, lane);
                return true;
            default:
                return false;
        }
    }

    private int FindLane(string? name) => _branches.FindIndex(branch => branch.Name == name);

    private void AddCommit(string id, string? tag, int? mergedLane = null)
    {
        _branches[_lane].Head = _commits.Count;
        _commits.Add(new(_lane, id, tag, mergedLane));
    }

    /// <summary>Reads a name. Quotes allow spaces.</summary>
    private static (string? Name, string Tail) ReadName(string text)
    {
        if (text.StartsWith('"') && text.IndexOf('"', 1) is > 0 and var close) return (text[1..close], text[(close + 1)..]);
        var name = Statements.FirstWord(text);
        return (Statements.NullIfEmpty(name), text[name.Length..]);
    }

    private static (string? Id, string? Tag) ReadAttributes(string text)
    {
        string? id = null, tag = null;
        foreach (Match match in Attribute.Matches(text))
        {
            var value = Labels.Fit(Labels.Clean(match.Groups[2].Value), Labels.MaxEdgeLabel);
            if (match.Groups[1].Value.Equals("id", StringComparison.OrdinalIgnoreCase)) id = value;
            else tag = value;
        }
        return (id, tag);
    }

    private List<Row> Rows()
    {
        var rows = new List<Row>();
        for (var i = _commits.Count - 1; i >= 0; i--)
        {
            rows.Add(new(i, _commits[i].Lane));
            if (_commits[i].MergedLane is { } merged) rows.Add(new(NoCommit, merged, IsOpening: true));
            // Outer lanes close first, while the inner ones are still there.
            for (var lane = _branches.Count - 1; lane > 0; lane--)
                if (_branches[lane].Fork == i - 1 && _commits.Exists(commit => commit.Lane == lane || commit.MergedLane == lane)) rows.Add(new(NoCommit, lane));
        }
        return rows;
    }

    private List<(string Text, MermaidRole Role)> LabelsOf(int index)
    {
        var commit = _commits[index];
        var labels = new List<(string, MermaidRole)>();
        if (commit.Id != "") labels.Add((commit.Id, MermaidRole.Text));
        if (_branches[commit.Lane].Head == index) labels.Add(($"({_branches[commit.Lane].Name})", MermaidRole.EdgeLabel));
        if (commit.Tag is not null) labels.Add(($"[{commit.Tag}]", MermaidRole.EdgeLabel));
        if (commit.MergedLane is { } merged) labels.Add(($"⇐ {_branches[merged].Name}", MermaidRole.EdgeLabel));
        return labels;
    }

    private Canvas Draw()
    {
        var rows = Rows();
        var graphWidth = _branches.Count * 2;
        var labelsWidth = Enumerable.Range(0, _commits.Count).Max(i => LabelsOf(i).Sum(label => Labels.Width(label.Text) + 1) - 1);
        var canvas = new Canvas(graphWidth + Math.Max(1, labelsWidth), rows.Count);
        // The lanes that have a line at the current row.
        var open = new SortedSet<int>();
        var newest = 0;
        foreach (var (y, row) in rows.Index())
        {
            if (row.Commit != NoCommit)
            {
                newest = row.Commit;
                open.Add(row.Lane);
                foreach (var lane in open) if (lane != row.Lane) canvas.AddSides(lane * 2, y, Sides.Vertical);
                canvas.Set(row.Lane * 2, y, Bullet, MermaidRole.Edge);
                var x = graphWidth;
                foreach (var (text, role) in LabelsOf(row.Commit))
                {
                    canvas.Text(text, x, y, role);
                    x += Labels.Width(text) + 1;
                }
                continue;
            }

            // A lane opens below the merge in the row above, and closes above the commit in the row below.
            var parent = _commits[row.IsOpening ? newest : newest - 1].Lane;
            foreach (var lane in open) if (lane != parent && lane != row.Lane) canvas.AddSides(lane * 2, y, Sides.Vertical);
            canvas.AddSides(parent * 2, y, row.IsOpening || open.Contains(parent) ? Sides.Vertical : Sides.Down);
            canvas.HorizontalLine(y, parent * 2, row.Lane * 2);
            canvas.AddSides(row.Lane * 2, y, !row.IsOpening ? Sides.Up : open.Contains(row.Lane) ? Sides.Vertical : Sides.Down);
            open.Add(parent);
            if (row.IsOpening) open.Add(row.Lane);
            else open.Remove(row.Lane);
        }
        canvas.ResolveLines();
        return canvas;
    }
}
