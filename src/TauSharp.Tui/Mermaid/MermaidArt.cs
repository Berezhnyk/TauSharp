namespace TauSharp.Tui;

/// <summary>What a run of cells in a diagram is. Themes map roles to colors.</summary>
public enum MermaidRole : byte
{
    /// <summary>Blank filler.</summary>
    None,
    /// <summary>Box outlines, frames and rules between compartments.</summary>
    Border,
    /// <summary>Labels of nodes, participants and compartments.</summary>
    Text,
    /// <summary>Connector lines and arrowheads.</summary>
    Edge,
    /// <summary>Text on a connector.</summary>
    EdgeLabel,
    /// <summary>The title of the diagram or of a section.</summary>
    Title,
}

/// <summary>Adjacent cells that share a role, classes and link.</summary>
/// <param name="Classes">Class names that the author gave the node; <see cref="MermaidArt.ClassDefinitions"/> has their styles.</param>
/// <param name="Href">Where the node links to.</param>
public sealed record MermaidSpan(string Text, MermaidRole Role, IReadOnlyList<string>? Classes = null, string? Href = null);

/// <summary>A diagram drawn with box-drawing characters.</summary>
public sealed class MermaidArt
{
    public required IReadOnlyList<IReadOnlyList<MermaidSpan>> Lines { get; init; }

    /// <summary>Cells that the widest line takes.</summary>
    public required int Width { get; init; }

    /// <summary>The <c>classDef</c> statements: class name to CSS properties.</summary>
    public required IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> ClassDefinitions { get; init; }

    /// <summary>
    /// Source that could not be read and is missing from the drawing. The drawing is still the best one for the source,
    /// and a diagram that is still being written has warnings almost all the time.
    /// </summary>
    public required IReadOnlyList<string> Warnings { get; init; }

    /// <summary>The lines without roles and without trailing spaces.</summary>
    public IEnumerable<string> PlainLines => Lines.Select(line => string.Concat(line.Select(span => span.Text)).TrimEnd(' '));
}
