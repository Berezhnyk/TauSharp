namespace TauSharp.Tui.Diagrams;

/// <summary><c>mindmap</c>, drawn as a tree. Its indentation has a meaning, so it is read line by line.</summary>
internal static class MindmapDiagram
{
    private static readonly (string Open, string Close)[] Shapes = [("((", "))"), ("))", "(("), ("(-", "-)"), ("{{", "}}"), ("[", "]"), ("(", ")")];

    private sealed record Topic(string Text, int Indent)
    {
        public List<Topic> Children { get; } = [];
    }

    public static Drawing? Draw(string source)
    {
        var root = new Topic("", -1);
        var warnings = new List<string>();
        var path = new Stack<Topic>([root]);
        var count = 0;
        var isHeader = true;
        foreach (var line in Statements.BodyLines(source))
        {
            var content = line.Split("%%")[0];
            var text = content.Trim();
            if (isHeader)
            {
                if (line.Trim() == "") continue;
                if (!line.Trim().Equals("mindmap", StringComparison.OrdinalIgnoreCase)) return null;
                isHeader = false;
                continue;
            }
            // Icons and classes of the topic before are not drawn.
            if (text == "" || text.StartsWith("::icon", StringComparison.Ordinal) || text.StartsWith(":::", StringComparison.Ordinal)) continue;
            var label = ReadLabel(text);
            if (label == "")
            {
                warnings.Add(Statements.Unreadable(text));
                continue;
            }
            if (count++ == Graph.MaxNodes)
            {
                warnings.Add($"diagram truncated: node cap ({Graph.MaxNodes}) reached");
                break;
            }
            var topic = new Topic(Labels.Fit(label, Labels.WrapWidth), content.Length - content.TrimStart().Length);
            while (path.Peek().Indent >= topic.Indent) path.Pop();
            path.Peek().Children.Add(topic);
            path.Push(topic);
        }
        if (root.Children.Count == 0) return null;

        var rows = new List<(string Guide, string Text)>();
        foreach (var topic in root.Children) AddRows(topic, "", "");
        var canvas = new Canvas(rows.Max(row => row.Guide.Length + Labels.Width(row.Text)), rows.Count);
        foreach (var (y, (guide, text)) in rows.Index())
        {
            canvas.Text(guide, 0, y, MermaidRole.Edge);
            canvas.Text(text, guide.Length, y, MermaidRole.Text);
        }
        return new(canvas, warnings);

        void AddRows(Topic topic, string guide, string childGuide)
        {
            rows.Add((guide, topic.Text));
            foreach (var child in topic.Children)
            {
                var isLast = child == topic.Children[^1];
                AddRows(child, childGuide + (isLast ? "└── " : "├── "), childGuide + (isLast ? "    " : "│   "));
            }
        }
    }

    /// <summary>Reads <c>id((text))</c> or plain text. All shapes look the same.</summary>
    private static string ReadLabel(string text)
    {
        foreach (var (open, close) in Shapes)
        {
            var start = text.IndexOf(open, StringComparison.Ordinal) + open.Length;
            if (start >= open.Length && text.EndsWith(close, StringComparison.Ordinal) && text.Length >= start + close.Length)
                return Labels.Clean(text[start..^close.Length]);
        }
        return Labels.Clean(text);
    }
}
