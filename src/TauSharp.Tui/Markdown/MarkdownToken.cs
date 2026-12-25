namespace TauSharp.Tui;

internal enum MarkdownTokenKind
{
    // Blocks
    Space, Heading, Paragraph, Code, Rule, Quote, List, ListItem, Table, Html, Definition, LatexBlock,
    // Inline, except for text, which is also a block in lists
    Text, Escape, Strong, Emphasis, Strikethrough, CodeSpan, Break, Link, Image, InlineHtml, Latex,
}

/// <summary>A piece of parsed Markdown. The kind decides which properties have a meaning.</summary>
internal sealed class MarkdownToken(MarkdownTokenKind kind, string raw, string text = "")
{
    public MarkdownTokenKind Kind { get; set; } = kind;
    /// <summary>The source, with its markers.</summary>
    public string Raw { get; set; } = raw;
    public string Text { get; set; } = text;
    public List<MarkdownToken> Children { get; set; } = [];

    /// <summary>The level of a heading.</summary>
    public int Depth { get; init; }
    public string? Language { get; init; }
    public string Href { get; init; } = "";
    /// <summary>The closing delimiter of a formula is still missing.</summary>
    public bool Pending { get; init; }

    /// <summary>The number of the first item of an ordered list.</summary>
    public int? Start { get; init; }
    /// <summary>The items of a list stand apart.</summary>
    public bool Loose { get; set; }
    /// <summary>The state of a list item's checkbox, if it has one.</summary>
    public bool? Checked { get; set; }

    /// <summary>The rows of a table, header first.</summary>
    public IReadOnlyList<MarkdownToken[]> Rows { get; init; } = [];
}
