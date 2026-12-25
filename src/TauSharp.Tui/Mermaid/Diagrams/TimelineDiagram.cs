namespace TauSharp.Tui.Diagrams;

/// <summary><c>timeline</c>, drawn as a list with a row for each event.</summary>
internal static class TimelineDiagram
{
    private readonly record struct Row(string Period, string Event, bool IsSection = false);

    public static Drawing? Draw(string source)
    {
        string? title = null;
        var rows = new List<Row>();
        var warnings = new List<string>();
        var hasPeriod = false;
        foreach (var statement in Statements.Of(source).Skip(1))
        {
            if (rows.Count >= Graph.MaxEdges)
            {
                warnings.Add($"diagram truncated: event cap ({Graph.MaxEdges}) reached");
                break;
            }
            var keyword = Statements.FirstWord(statement);
            if (keyword.Equals("title", StringComparison.OrdinalIgnoreCase))
            {
                title = Statements.NullIfEmpty(statement[keyword.Length..].Trim());
                continue;
            }
            if (keyword.Equals("section", StringComparison.OrdinalIgnoreCase))
            {
                rows.Add(new("", Clean(statement[keyword.Length..]), true));
                hasPeriod = false;
                continue;
            }
            string[] parts = [.. statement.Split(':').Select(Clean)];
            var (period, events) = (parts[0], parts[1..]);
            // Only events: they belong to the period before.
            var continues = period == "" && events.Length > 0 && hasPeriod;
            if (!continues && (period == "" || events.Contains("")))
            {
                warnings.Add(Statements.Unreadable(statement));
                continue;
            }
            rows.Add(new(period, events.FirstOrDefault("")));
            foreach (var text in events.Skip(1)) rows.Add(new("", text));
            hasPeriod = true;
        }
        if (rows.Count == 0) return null;

        var periodWidth = rows.Max(row => Labels.Width(row.Period));
        var width = Math.Max(title is null ? 0 : Labels.Width(title) + 6, rows.Max(row => Labels.Width(row.Event) + (row.IsSection ? 0 : periodWidth + 3)));
        var y = 0;
        var canvas = new Canvas(width, rows.Count + (title is null ? 0 : 1));
        if (title is not null)
        {
            var x = (width - Labels.Width(title) - 6) / 2;
            canvas.Text("──", x, y, MermaidRole.Edge);
            canvas.Text($" {title} ", x + 2, y, MermaidRole.Title);
            canvas.Text("──", x + 4 + Labels.Width(title), y++, MermaidRole.Edge);
        }
        foreach (var row in rows)
        {
            canvas.Text(row.Period, 0, y, MermaidRole.Text);
            if (row.Event != "" && !row.IsSection) canvas.Text("─", periodWidth + 1, y, MermaidRole.Edge);
            canvas.Text(row.Event, row.IsSection ? 0 : periodWidth + 3, y++, row.IsSection ? MermaidRole.Title : MermaidRole.EdgeLabel);
        }
        return new(canvas, warnings);
    }

    private static string Clean(string text) => Labels.Fit(Labels.DecodeEntities(text.Trim()), Labels.MaxEdgeLabel);
}
