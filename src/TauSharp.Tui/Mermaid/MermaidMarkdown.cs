using System.Text;
using TauSharp.Tui.Diagrams;

namespace TauSharp.Tui;

/// <summary>When Mermaid diagrams in messages are drawn.</summary>
public enum MermaidMode
{
    /// <summary>Never: they stay code blocks.</summary>
    Off,
    /// <summary>When the message is complete.</summary>
    Final,
    /// <summary>Also while the message is still being written.</summary>
    Streaming,
}

/// <summary>Colors for the parts of a diagram. Each function gets text and returns it styled.</summary>
public sealed record MermaidTheme
{
    public Func<string, string>? Border { get; init; }
    public Func<string, string>? Text { get; init; }
    public Func<string, string>? Edge { get; init; }
    public Func<string, string>? EdgeLabel { get; init; }
    public Func<string, string>? Title { get; init; }
    /// <summary>The reason why a diagram is not drawn.</summary>
    public Func<string, string>? Warning { get; init; }

    public Func<string, string>? this[MermaidRole role] => role switch
    {
        MermaidRole.Border => Border,
        MermaidRole.Text => Text,
        MermaidRole.Edge => Edge,
        MermaidRole.EdgeLabel => EdgeLabel,
        MermaidRole.Title => Title,
        _ => null,
    };
}

public sealed record MermaidOptions
{
    /// <summary>The message is not complete. Unfinished diagrams are drawn as far as possible, without warnings.</summary>
    public bool IsStreaming { get; init; }

    /// <summary>Without a theme, diagrams have no colors, also not the ones their author chose.</summary>
    public MermaidTheme? Theme { get; init; }
}

/// <summary>Draws the Mermaid diagrams in Markdown.</summary>
public static class MermaidMarkdown
{
    private const string LineBreak = "  \n";

    /// <summary>
    /// Replaces top-level Mermaid code blocks by drawings. What can't be drawn stays a code block; if the message is
    /// complete, a line below says why. Fits <see cref="MarkdownOptions.Transform"/>.
    /// </summary>
    public static string Transform(string markdown, int width, MermaidOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        options ??= new();
        // This runs for each frame of a streaming message, and most messages have no diagram.
        if (!markdown.Contains("mermaid", StringComparison.OrdinalIgnoreCase)) return markdown;
        var result = new StringBuilder(markdown.Length);
        foreach (var token in MarkdownLexer.Parse(markdown).Tokens) result.Append(IsMermaid(token) ? Draw(token, width, options) ?? token.Raw : token.Raw);
        return result.ToString();
    }

    /// <summary>The lines of a diagram with colors. Labels are links if the terminal supports them.</summary>
    public static IEnumerable<string> Style(MermaidArt art, MermaidTheme theme)
    {
        ArgumentNullException.ThrowIfNull(art);
        ArgumentNullException.ThrowIfNull(theme);
        var hasLinks = TerminalCapabilities.Current.Hyperlinks;
        return art.Lines.Select(line => string.Concat(line.Select(span =>
        {
            var color = theme[span.Role];
            var text = ClassStyle.Resolve(span.Classes, art.ClassDefinitions) is { } style ? style.Apply(span.Text, span.Role, color) : color?.Invoke(span.Text) ?? span.Text;
            return hasLinks && span is { Href: { } href, Role: MermaidRole.Text } ? $"\x1b]8;;{href}\x1b\\{text}\x1b]8;;\x1b\\" : text;
        })));
    }

    private static bool IsMermaid(MarkdownToken token) =>
        token.Kind == MarkdownTokenKind.Code && token.Language is { } language && Statements.FirstWord(language.Trim()).Equals("mermaid", StringComparison.OrdinalIgnoreCase);

    private static string? Draw(MarkdownToken token, int width, MermaidOptions options)
    {
        if (Mermaid.Render(token.Text) is not { } art) return null;
        string? problem = null;
        // While streaming, warnings only mean that the source is unfinished.
        if (!options.IsStreaming && art.Warnings is { Count: > 0 } warnings) problem = warnings[0] + (warnings.Count > 1 ? $" (+{warnings.Count - 1} more)" : "");
        else if (art.Width > width) problem = $"needs {art.Width} columns, {width} available";

        if (problem is null) return string.Join(LineBreak, (options.Theme is { } theme ? Style(art, theme) : art.PlainLines).Select(CodeSpan)) + "\n";
        if (options.IsStreaming) return null;
        problem = $"Mermaid diagram not rendered: {problem}";
        return $"{token.Raw}\n{CodeSpan(options.Theme?.Warning?.Invoke(problem) ?? problem)}{LineBreak}";
    }

    /// <summary>Makes a line inline code, so that Markdown keeps its spaces and characters.</summary>
    private static string CodeSpan(string line)
    {
        // An empty span would take no row.
        if (line == "") line = "\u00a0";
        var longest = 0;
        for (int i = 0, length = 0; i < line.Length; i++) longest = Math.Max(longest, length = line[i] == '`' ? length + 1 : 0);
        var fence = new string('`', longest + 1);
        // A space keeps a backtick at the edge apart from the fence.
        var padding = line[0] == '`' || line[^1] == '`' ? " " : "";
        return fence + padding + line + padding + fence;
    }
}
