using System.Text;
using System.Text.RegularExpressions;
using Kind = TauSharp.Tui.MarkdownTokenKind;

namespace TauSharp.Tui;

/// <summary>
/// Markdown text. While it grows, only its last block is parsed and styled again, so that long messages can be streamed.
/// </summary>
public sealed partial class Markdown(
    string text,
    int paddingX,
    int paddingY,
    MarkdownTheme theme,
    MarkdownTextStyle? defaultStyle = null,
    MarkdownOptions? options = null) : IComponent
{
    // Parsed and styled blocks take many times the memory of the source. They are dropped once the text has not changed for this many
    // renders, because a long transcript has many messages, of which only the last one changes.
    private const int RendersUntilIdle = 60;

    private readonly MarkdownOptions _options = options ?? new();
    private string _text = text;
    private int _width = -1;
    private IReadOnlyList<string>? _lines;
    private int _idleRenders;
    private MarkdownLexer.Document? _document;
    private Dictionary<string, RenderedBlock> _blocks = [];
    private Style? _defaultStyle;

    /// <summary>Styles text, and starts the style again after a nested style ended it.</summary>
    private sealed record Style(Func<string, string> Apply, string Prefix)
    {
        public static Style Of(Func<string, string> apply) => new(apply, PrefixOf(apply));

        public static string PrefixOf(Func<string, string> apply)
        {
            var styled = apply("\0");
            var index = styled.IndexOf('\0');
            return index < 0 ? "" : styled[..index];
        }
    }

    private sealed class RenderedBlock
    {
        public int Width = -1;
        public Kind? Next;
        public List<string> Lines = [];
        /// <summary>Highlighted code outlives a change of the width.</summary>
        public readonly Dictionary<(string? Language, string Code), IReadOnlyList<string>> Code = [];
    }

    public string Value => _text;

    public void SetText(string text)
    {
        if (text == _text) return;
        _text = text;
        _lines = null;
    }

    public void Invalidate()
    {
        _lines = null;
        _blocks = [];
        _defaultStyle = null;
    }

    public IReadOnlyList<string> Render(int width)
    {
        if (_lines is not null && _width == width)
        {
            if (_idleRenders < RendersUntilIdle && ++_idleRenders == RendersUntilIdle)
            {
                _document = null;
                _blocks = [];
            }
            return _lines;
        }
        _width = width;
        _idleRenders = 0;

        var contentWidth = Math.Max(1, width - paddingX * 2);
        var source = _options.Transform?.Invoke(_text, contentWidth) ?? _text;
        if (string.IsNullOrWhiteSpace(source))
        {
            _document = null;
            _blocks = [];
            return _lines = [];
        }

        source = source.Replace("\t", "   ");
        if (_document?.Source != source.ReplaceLineEndingsSimple()) _document = MarkdownLexer.Parse(source, _document);

        var lines = new List<string>();
        var background = defaultStyle?.Background;
        var padding = background is null ? new string(' ', width) : AnsiText.ApplyBackground("", width, background);
        for (var i = 0; i < paddingY; i++) lines.Add(padding);

        // With link definitions, the same source can mean something else, so these texts are styled again as a whole.
        var canReuse = _document.Blocks is not null;
        var blocks = new Dictionary<string, RenderedBlock>(StringComparer.Ordinal);
        var tokens = _document.Tokens;
        for (var i = 0; i < tokens.Count; i++)
        {
            var next = KindAt(tokens, i + 1);
            RenderedBlock? block = null;
            if (canReuse && !blocks.TryGetValue(tokens[i].Raw, out block)) _blocks.TryGetValue(tokens[i].Raw, out block);
            block ??= new RenderedBlock();
            if (block.Width != width || block.Next != next)
            {
                block.Lines = RenderBlock(tokens[i], next, width, contentWidth, block);
                (block.Width, block.Next) = (width, next);
            }
            if (canReuse) blocks[tokens[i].Raw] = block;
            lines.AddRange(block.Lines);
        }
        _blocks = blocks;

        for (var i = 0; i < paddingY; i++) lines.Add(padding);
        return _lines = lines;
    }

    private static Kind? KindAt(List<MarkdownToken> tokens, int index) => index < tokens.Count ? tokens[index].Kind : null;

    private List<string> RenderBlock(MarkdownToken token, Kind? next, int width, int contentWidth, RenderedBlock block)
    {
        var margin = new string(' ', paddingX);
        var background = defaultStyle?.Background;
        var lines = new List<string>();
        foreach (var line in RenderToken(token, contentWidth, next, DefaultStyle, block))
        {
            if (TerminalImages.IsImageLine(line))
            {
                lines.AddRange(line.Split('\n'));
                continue;
            }
            foreach (var wrapped in AnsiText.Wrap(line, contentWidth))
            {
                var padded = margin + wrapped + margin;
                lines.Add(AnsiText.ApplyBackground(padded, width, background ?? (text => text)));
            }
        }
        return lines;
    }

    // ---- Styles ----

    private Style DefaultStyle => _defaultStyle ??= Style.Of(ApplyDefaultStyle);

    /// <summary>What continues a style around a block. The default style starts with each piece of text instead.</summary>
    private string OuterPrefix(Style style) => ReferenceEquals(style, _defaultStyle) ? "" : style.Prefix;

    private string ApplyDefaultStyle(string text)
    {
        if (defaultStyle is null) return text;
        if (defaultStyle.Color is { } color) text = color(text);
        if (defaultStyle.Bold) text = theme.Bold(text);
        if (defaultStyle.Italic) text = theme.Italic(text);
        if (defaultStyle.Strikethrough) text = theme.Strikethrough(text);
        if (defaultStyle.Underline) text = theme.Underline(text);
        return text;
    }

    // ---- Blocks ----

    private List<string> RenderToken(MarkdownToken token, int width, Kind? next, Style style, RenderedBlock block)
    {
        var lines = new List<string>();
        switch (token.Kind)
        {
            case Kind.Heading:
            {
                var heading = Style.Of(token.Depth == 1
                    ? text => theme.Heading(theme.Bold(theme.Underline(text)))
                    : text => theme.Heading(theme.Bold(text)));
                var content = RenderInline(token.Children, heading);
                lines.Add(token.Depth >= 3 ? heading.Apply(new string('#', token.Depth) + " ") + content : content);
                break;
            }
            case Kind.Paragraph:
                lines.Add(RenderInline(token.Children, style));
                if (next == Kind.List) return lines;
                break;
            case Kind.Text:
                lines.Add(RenderInline(token.Children, style));
                return lines;
            case Kind.LatexBlock:
            {
                var rendered = token.Pending || !_options.RenderLatex ? null : Latex.Render(token.Text, display: true);
                // Rows of a formula cannot be wrapped one by one. Show the source if it does not fit.
                if (rendered is null || rendered.Split('\n').Any(line => AnsiText.VisibleWidth(line) > width)) rendered = token.Raw.Trim();
                lines.AddRange(rendered.Split('\n').Select(style.Apply));
                break;
            }
            case Kind.Code:
                lines.Add(theme.CodeBlockBorder("```" + token.Language));
                lines.AddRange(HighlightCode(token, block).Select(line => theme.CodeBlockIndent + line));
                lines.Add(theme.CodeBlockBorder("```"));
                break;
            case Kind.List:
                return RenderList(token, 0, width, style, block);
            case Kind.Table:
                lines = RenderTable(token, width, style);
                break;
            case Kind.Quote:
                // Without space for a border and at least one character, show only the content.
                if (width < 3)
                {
                    RenderChildren(token, width, style, block, lines);
                    return lines;
                }
                RenderQuote(token, width, block, lines);
                break;
            case Kind.Rule:
                lines.Add(theme.Hr(new string('─', Math.Min(width, 80))));
                break;
            case Kind.Html:
                lines.Add(style.Apply(MarkdownLexer.StripComments(token.Raw).Trim()));
                return lines;
            case Kind.Space:
                lines.Add("");
                return lines;
            default:
                return lines;
        }
        // A blank line stands between blocks, unless the source has one.
        if (next is not (null or Kind.Space)) lines.Add("");
        return lines;
    }

    private void RenderChildren(MarkdownToken token, int width, Style style, RenderedBlock block, List<string> lines)
    {
        for (var i = 0; i < token.Children.Count; i++) lines.AddRange(RenderToken(token.Children[i], width, KindAt(token.Children, i + 1), style, block));
    }

    private void RenderQuote(MarkdownToken token, int width, RenderedBlock block, List<string> lines)
    {
        var quote = Style.Of(text => theme.Quote(theme.Italic(text)));
        var content = new List<string>();
        RenderChildren(token, width - 2, new Style(text => text, quote.Prefix), block, content);
        while (content is [.., ""]) content.RemoveAt(content.Count - 1);
        foreach (var line in content)
        {
            var styled = quote.Apply(quote.Prefix.Length > 0 ? line.Replace("\x1b[0m", "\x1b[0m" + quote.Prefix) : line);
            foreach (var wrapped in AnsiText.Wrap(styled, width - 2)) lines.Add(theme.QuoteBorder("│ ") + wrapped);
        }
    }

    private IReadOnlyList<string> HighlightCode(MarkdownToken token, RenderedBlock block)
    {
        if (theme.HighlightCode is not { } highlight) return [.. token.Text.Split('\n').Select(theme.CodeBlock)];
        var key = (token.Language, token.Text);
        if (!block.Code.TryGetValue(key, out var lines)) block.Code[key] = lines = highlight(token.Text, token.Language is "" ? null : token.Language);
        return lines;
    }

    [GeneratedRegex(@"^ {0,3}(?:([0-9]{1,9}[.)])[ \t]+|([-+*])(?:[ \t]+|(?=\n|\z)))")]
    private static partial Regex ListMarker { get; }

    private List<string> RenderList(MarkdownToken list, int depth, int width, Style style, RenderedBlock block)
    {
        var lines = new List<string>();
        var indent = new string(' ', 4 * depth);
        for (var i = 0; i < list.Children.Count; i++)
        {
            var item = list.Children[i];
            var marker = list.Start is { } start ? $"{start + i}. " : "- ";
            if (_options.PreserveListMarkers && ListMarker.Match(item.Raw) is { Success: true } match && match.Groups[1].Success == list.Start.HasValue)
                marker = $"{match.Groups[1].Value}{match.Groups[2].Value} ";
            if (item.Checked is { } isChecked) marker += isChecked ? "[x] " : "[ ] ";

            var firstPrefix = indent + theme.ListBullet(marker) + OuterPrefix(style);
            var otherPrefix = indent + new string(' ', AnsiText.VisibleWidth(marker));
            var itemWidth = Math.Max(1, width - otherPrefix.Length);
            var prefix = firstPrefix;
            foreach (var child in item.Children)
            {
                if (child.Kind == Kind.List)
                {
                    lines.AddRange(RenderList(child, depth + 1, width, style, block));
                    prefix = otherPrefix;
                    continue;
                }
                foreach (var line in RenderToken(child, itemWidth, null, style, block))
                {
                    foreach (var wrapped in AnsiText.Wrap(line, itemWidth))
                    {
                        lines.Add(prefix + wrapped);
                        prefix = otherPrefix;
                    }
                }
            }
            if (ReferenceEquals(prefix, firstPrefix)) lines.Add(firstPrefix);
            if (list.Loose && i < list.Children.Count - 1) lines.Add("");
        }
        return lines;
    }

    // ---- Inline ----

    private string RenderInline(List<MarkdownToken> tokens, Style style)
    {
        var result = new StringBuilder();
        // "a <!-- c --> b" becomes "a b", with one space.
        var dropSpace = false;
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var skipSpace = dropSpace;
            dropSpace = false;
            switch (token.Kind)
            {
                case Kind.Text:
                    AddText(skipSpace ? token.Text.TrimStart(' ', '\t') : token.Text);
                    break;
                case Kind.Escape:
                    AddText(_options.PreserveBackslashEscapes ? token.Raw : token.Text);
                    break;
                case Kind.Latex:
                    AddText(token.Pending || !_options.RenderLatex ? token.Raw : Latex.Render(token.Text) ?? token.Raw);
                    break;
                case Kind.Strong:
                    result.Append(theme.Bold(RenderInline(token.Children, style))).Append(style.Prefix);
                    break;
                case Kind.Emphasis:
                    result.Append(theme.Italic(RenderInline(token.Children, style))).Append(style.Prefix);
                    break;
                case Kind.Strikethrough:
                    result.Append(theme.Strikethrough(RenderInline(token.Children, style))).Append(style.Prefix);
                    break;
                case Kind.CodeSpan:
                    result.Append(theme.Code(token.Text)).Append(style.Prefix);
                    break;
                case Kind.Link:
                    result.Append(RenderLink(token, style)).Append(style.Prefix);
                    break;
                case Kind.Break:
                    result.Append('\n');
                    break;
                case Kind.InlineHtml when token.Raw.StartsWith("<!--", StringComparison.Ordinal):
                    dropSpace = i == 0 || tokens[i - 1].Raw is [.., ' ' or '\t'];
                    break;
                case Kind.InlineHtml:
                    AddText(token.Raw);
                    break;
                default:
                    AddText(token.Text);
                    break;
            }
        }

        // A style that starts at the end of the text has no effect.
        var length = result.Length;
        if (style.Prefix.Length > 0)
        {
            while (length >= style.Prefix.Length && result.ToString(length - style.Prefix.Length, style.Prefix.Length) == style.Prefix) length -= style.Prefix.Length;
        }
        return result.ToString(0, length);

        void AddText(string text)
        {
            if (!text.Contains('\n')) result.Append(style.Apply(text));
            else result.AppendJoin('\n', text.Split('\n').Select(style.Apply));
        }
    }

    private string RenderLink(MarkdownToken token, Style style)
    {
        var text = RenderInline(token.Children, style);
        var url = theme.ResolveLink(token.Href);
        var clickable = url is not null && TerminalCapabilities.Current.Hyperlinks;
        // Show the target unless the link can be clicked, or its text is the target.
        var showTarget = (!clickable || theme.ShowLinkUrls) && token.Text != token.Href && "mailto:" + token.Text != token.Href;
        var target = showTarget ? theme.LinkUrl($" ({token.Href})") : "";
        // The style of a link would promise that a click leads somewhere.
        if (url is null) return text + target;
        var styled = theme.Link(theme.Underline(text));
        return (clickable ? TerminalCapabilities.Hyperlink(styled, url) : styled) + target;
    }
}
