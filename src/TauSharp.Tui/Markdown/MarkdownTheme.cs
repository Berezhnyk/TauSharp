namespace TauSharp.Tui;

/// <summary>Styles for the parts of a Markdown text.</summary>
public sealed record MarkdownTheme
{
    public Func<string, string> Heading { get; init; } = text => text;
    public Func<string, string> Link { get; init; } = text => text;
    public Func<string, string> LinkUrl { get; init; } = text => text;
    public Func<string, string> Code { get; init; } = text => text;
    public Func<string, string> CodeBlock { get; init; } = text => text;
    public Func<string, string> CodeBlockBorder { get; init; } = text => text;
    public Func<string, string> Quote { get; init; } = text => text;
    public Func<string, string> QuoteBorder { get; init; } = text => text;
    public Func<string, string> Hr { get; init; } = text => text;
    public Func<string, string> ListBullet { get; init; } = text => text;
    public Func<string, string> Bold { get; init; } = text => $"\x1b[1m{text}\x1b[22m";
    public Func<string, string> Italic { get; init; } = text => $"\x1b[3m{text}\x1b[23m";
    public Func<string, string> Strikethrough { get; init; } = text => $"\x1b[9m{text}\x1b[29m";
    public Func<string, string> Underline { get; init; } = text => $"\x1b[4m{text}\x1b[24m";

    /// <summary>
    /// Styles the lines of a code block, given the code and its language. <see cref="CodeHighlighter"/> can do this. The result is
    /// kept until the component is invalidated.
    /// </summary>
    public Func<string, string?, IReadOnlyList<string>>? HighlightCode { get; init; }

    /// <summary>What stands before each line of a code block.</summary>
    public string CodeBlockIndent { get; init; } = "  ";

    /// <summary>
    /// The URL that a terminal can open for a link, or null for a link that leads nowhere, which is shown as text. By default, http, https,
    /// mailto and file URLs can be opened.
    /// </summary>
    public Func<string, string?> ResolveLink { get; init; } = OpenableUrl;

    /// <summary>Shows the target after a link even when the terminal can open links.</summary>
    public bool ShowLinkUrls { get; init; }

    private static string? OpenableUrl(string href)
    {
        foreach (var scheme in (ReadOnlySpan<string>)["http:", "https:", "mailto:", "file:"])
            if (href.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) return href;
        return null;
    }
}

/// <summary>The style of text that has no Markdown format of its own.</summary>
public sealed record MarkdownTextStyle
{
    public Func<string, string>? Color { get; init; }
    /// <summary>Applied to whole lines, with their padding.</summary>
    public Func<string, string>? Background { get; init; }
    public bool Bold { get; init; }
    public bool Italic { get; init; }
    public bool Strikethrough { get; init; }
    public bool Underline { get; init; }
}

public sealed record MarkdownOptions
{
    /// <summary>Shows the list markers of the source instead of counting items.</summary>
    public bool PreserveListMarkers { get; init; }
    /// <summary>Shows the backslashes of escaped characters.</summary>
    public bool PreserveBackslashEscapes { get; init; }
    /// <summary>Changes the source before it is parsed, given the width that the text will have.</summary>
    public Func<string, int, string>? Transform { get; init; }
    /// <summary>Shows LaTeX formulas as Unicode text.</summary>
    public bool RenderLatex { get; init; } = true;
}
