namespace TauSharp.Tui.Diagrams;

/// <summary>A box on the canvas and the point in its middle where edges start.</summary>
internal readonly record struct Box(int X, int Y, int Width, int Height, int Rank = 0)
{
    public int Right => X + Width - 1;
    public int Bottom => Y + Height - 1;
    public int CenterX => X + Width / 2;
    public int CenterY => Y + Height / 2;
}

/// <summary>What is in a box: wrapped lines, compartments or a finished diagram.</summary>
internal sealed record BoxContent(IReadOnlyList<string>? Lines = null, IReadOnlyList<string>[]? Sections = null, Canvas? Inner = null);

internal static class BoxDrawing
{
    /// <summary>Cells between a border and its text.</summary>
    private const int Padding = 1;
    /// <summary>What a border and its padding add to the width of the text.</summary>
    public const int Frame = 2 * Padding + 2;

    /// <param name="upsideDown">The canvas will be turned over, so several rows are drawn in reverse.</param>
    public static void Draw(Canvas canvas, Box box, IReadOnlyList<string> lines, Shape shape, bool upsideDown = false)
    {
        DrawOutline(canvas, box, shape);
        var inner = Math.Max(1, box.Width - Frame);
        for (var i = 0; i < lines.Count; i++)
        {
            var text = Labels.Fit(lines[upsideDown ? lines.Count - 1 - i : i], inner);
            canvas.Text(text, CenteredStart(box, inner, text), box.Y + 1 + i, MermaidRole.Text);
        }
    }

    private static int CenteredStart(Box box, int inner, string text) => box.X + 1 + Padding + Math.Max(0, inner - Labels.Width(text)) / 2;

    private static void DrawOutline(Canvas canvas, Box box, Shape shape)
    {
        var corners = shape switch { Shape.Diamond => "╔╗╚╝", Shape.Round => "╭╮╰╯", _ => "┌┐└┘" };
        canvas.Set(box.X, box.Y, corners[..1], MermaidRole.Border);
        canvas.Set(box.Right, box.Y, corners[1..2], MermaidRole.Border);
        canvas.Set(box.X, box.Bottom, corners[2..3], MermaidRole.Border);
        canvas.Set(box.Right, box.Bottom, corners[3..], MermaidRole.Border);
        for (var x = box.X + 1; x < box.Right; x++)
        {
            Side(x, box.Y, "═", Sides.Horizontal);
            Side(x, box.Bottom, "═", Sides.Horizontal);
        }
        for (var y = box.Y + 1; y < box.Bottom; y++)
        {
            Side(box.X, y, "║", Sides.Vertical);
            Side(box.Right, y, "║", Sides.Vertical);
        }
        canvas.Occupy(box.X, box.Y, box.Width, box.Height);

        void Side(int x, int y, string doubleLine, Sides sides)
        {
            // Edges join a single line by their sides, and a double one by special characters.
            if (shape == Shape.Diamond) canvas.Set(x, y, doubleLine, MermaidRole.Border);
            else canvas.AddSides(x, y, sides, MermaidRole.Border);
        }
    }

    /// <summary>Draws a class or an entity: a centered title, and a rule between compartments.</summary>
    public static void DrawSections(Canvas canvas, Box box, IReadOnlyList<string>[] sections, bool upsideDown)
    {
        DrawOutline(canvas, box, Shape.Rectangle);
        var inner = Math.Max(1, box.Width - Frame);
        var rows = new List<(string? Text, bool IsTitle)>();
        for (var i = 0; i < sections.Length; i++)
        {
            if (sections[i].Count == 0) continue;
            if (rows.Count > 0) rows.Add((null, false));
            foreach (var line in sections[i]) rows.Add((Labels.Fit(line, inner), i == 0));
        }
        if (upsideDown) rows.Reverse();
        for (var i = 0; i < rows.Count; i++)
        {
            var y = box.Y + 1 + i;
            if (rows[i].Text is { } text)
            {
                canvas.TextOverLines(text, rows[i].IsTitle ? CenteredStart(box, inner, text) : box.X + 1 + Padding, y, MermaidRole.Text);
                continue;
            }
            canvas.Set(box.X, y, "├", MermaidRole.Border);
            for (var x = box.X + 1; x < box.Right; x++) canvas.Set(x, y, "─", MermaidRole.Border);
            canvas.Set(box.Right, y, "┤", MermaidRole.Border);
        }
    }

    /// <summary>Draws a frame with a title around a finished diagram.</summary>
    public static void DrawFrame(Canvas canvas, Box box, string title, Canvas inner, bool upsideDown)
    {
        DrawOutline(canvas, box, Shape.Rectangle);
        if (title != "") canvas.TextOverLines($" {Labels.Fit(title, Math.Max(0, box.Width - 4))} ", box.X + 1, upsideDown ? box.Bottom : box.Y, MermaidRole.Text);
        canvas.Insert(inner, box.X + 1 + (box.Width - 2 - inner.Width) / 2, box.Y + 1 + (box.Height - 2 - inner.Height) / 2);
    }
}
