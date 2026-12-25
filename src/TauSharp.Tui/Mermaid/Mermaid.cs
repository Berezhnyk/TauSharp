using TauSharp.Tui.Diagrams;

namespace TauSharp.Tui;

/// <summary>Draws Mermaid diagrams as text.</summary>
public static class Mermaid
{
    // Every diagram type is one class; the header keywords are matched exactly, ignoring case.
    private static readonly Dictionary<string, Func<string, Drawing?>> Diagrams = new(StringComparer.OrdinalIgnoreCase)
    {
        ["graph"] = FlowchartDiagram.Draw,
        ["flowchart"] = FlowchartDiagram.Draw,
        ["sequenceDiagram"] = SequenceDiagram.Draw,
        ["stateDiagram"] = StateDiagram.Draw,
        ["stateDiagram-v2"] = StateDiagram.Draw,
        ["classDiagram"] = ClassDiagram.Draw,
        ["classDiagram-v2"] = ClassDiagram.Draw,
        ["erDiagram"] = EntityDiagram.Draw,
        ["pie"] = PieDiagram.Draw,
        ["mindmap"] = MindmapDiagram.Draw,
        ["timeline"] = TimelineDiagram.Draw,
        ["gitGraph"] = GitDiagram.Draw,
        ["gitGraph:"] = GitDiagram.Draw,
    };

    /// <summary>
    /// Draws a diagram at the size it needs. Returns null when there is nothing to show: blank text, another type of
    /// diagram, no statement that can be read, or a diagram that is far too large.
    /// </summary>
    public static MermaidArt? Render(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        source = Labels.StripControls(source);
        if (Statements.FirstWord(Statements.HeaderOf(source)) is not { Length: > 0 } header) return null;
        if (!Diagrams.TryGetValue(header, out var draw) || draw(source) is not { } drawing) return null;

        var (lines, width) = drawing.Canvas.ToLines();
        if (Statements.FrontmatterTitle(source) is { } title)
        {
            var titleWidth = Labels.Width(title);
            width = Math.Max(width, titleWidth);
            var indent = (width - titleWidth) / 2;
            var row = new List<MermaidSpan>(2);
            if (indent > 0) row.Add(new(new string(' ', indent), MermaidRole.None));
            row.Add(new(title, MermaidRole.Title));
            lines.InsertRange(0, [row, []]);
        }
        return new()
        {
            Lines = lines,
            Width = width,
            ClassDefinitions = drawing.ClassDefinitions ?? new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            Warnings = drawing.Warnings,
        };
    }
}
