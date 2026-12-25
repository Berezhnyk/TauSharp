using System.Text.RegularExpressions;
using Kind = TauSharp.Tui.MarkdownTokenKind;
using Patterns = TauSharp.Tui.MarkdownPatterns;

namespace TauSharp.Tui;

/// <summary>
/// Parses Markdown in two passes, first the blocks and then the text in them. Most time goes into the second pass, so while a message
/// grows, its finished blocks are taken from the previous parse.
/// </summary>
internal sealed partial class MarkdownLexer
{
    // Deeper nesting is not text that somebody wrote, and could overflow the stack.
    private const int MaxDepth = 60;

    private readonly Dictionary<string, string> _links = new(StringComparer.Ordinal);
    private int _depth;
    /// <summary>At the top level a line of text starts a paragraph, in a list item it is plain text.</summary>
    private bool _top = true;

    private MarkdownLexer() { }

    /// <summary>A parsed text, and its finished blocks by source. There are none when a definition anywhere can change them.</summary>
    internal sealed record Document(string Source, List<MarkdownToken> Tokens, Dictionary<string, MarkdownToken>? Blocks);

    public static Document Parse(string source, Document? previous = null)
    {
        source = source.ReplaceLineEndingsSimple();
        var lexer = new MarkdownLexer();
        var tokens = lexer.ParseBlocks(source, []);
        var blocks = lexer._links.Count == 0 ? new Dictionary<string, MarkdownToken>(StringComparer.Ordinal) : null;
        for (var i = 0; i < tokens.Count; i++)
        {
            // The last block can still change.
            var reusable = blocks is not null && i < tokens.Count - 1 && lexer.IsInlineStateClear;
            if (reusable && previous?.Blocks?.GetValueOrDefault(tokens[i].Raw) is { } known) tokens[i] = known;
            else lexer.ParseInlineOf(tokens[i]);
            if (reusable && lexer.IsInlineStateClear) blocks![tokens[i].Raw] = tokens[i];
        }
        TrimPartialFence(tokens);
        RemoveComments(tokens);
        return new Document(source, tokens, blocks);
    }

    private void ParseInlineOf(MarkdownToken token)
    {
        switch (token.Kind)
        {
            case Kind.Heading or Kind.Paragraph or Kind.Text:
                token.Children = ParseInline(token.Text);
                break;
            case Kind.Table:
                foreach (var row in token.Rows)
                    foreach (var cell in row) cell.Children = ParseInline(cell.Text);
                break;
            case Kind.List or Kind.ListItem or Kind.Quote:
                foreach (var child in token.Children) ParseInlineOf(child);
                break;
        }
    }

    /// <summary>
    /// Removes the first characters of a closing fence that is still arriving, so that the code block does not shrink when the last one
    /// comes.
    /// </summary>
    private static void TrimPartialFence(List<MarkdownToken> tokens)
    {
        if (tokens.Count == 0) return;
        var token = tokens[^1];
        if (token.Kind is Kind.List or Kind.ListItem or Kind.Quote)
        {
            TrimPartialFence(token.Children);
            return;
        }
        if (token.Kind != Kind.Code) return;
        var marker = token.Raw.AsSpan();
        marker = marker[..(marker.IndexOfAnyExcept(marker[0]) is >= 0 and var end ? end : marker.Length)];
        var lastLine = token.Raw.AsSpan(token.Raw.LastIndexOf('\n') + 1);
        if (marker.Length < 3 || marker[0] is not ('`' or '~') || lastLine.Length == 0 || lastLine.Length >= marker.Length) return;
        if (!marker.StartsWith(lastLine)) return;
        var text = token.Text[..Math.Max(0, token.Text.Length - lastLine.Length)];
        token.Text = text.EndsWith('\n') ? text[..^1] : text;
    }

    [GeneratedRegex(@"<!--[\s\S]*?(?:-->|\z)")]
    private static partial Regex Comment { get; }

    /// <summary>Removes comments. One without an end reaches to the end of the text, so that comments stay hidden while they arrive.</summary>
    public static string StripComments(string html) => html.Contains("<!--", StringComparison.Ordinal) ? Comment.Replace(html, "") : html;

    /// <summary>Removes blocks that only hold comments, together with the blank lines on one side of them.</summary>
    private static void RemoveComments(List<MarkdownToken> tokens)
    {
        for (var i = tokens.Count - 1; i >= 0; i--)
        {
            var token = tokens[i];
            if (token.Kind is Kind.List or Kind.ListItem or Kind.Quote)
            {
                RemoveComments(token.Children);
            }
            else if (token.Kind == Kind.Html && string.IsNullOrWhiteSpace(StripComments(token.Raw)))
            {
                tokens.RemoveAt(i);
                var spaceBefore = i > 0 && tokens[i - 1].Kind == Kind.Space;
                if (i < tokens.Count && tokens[i].Kind == Kind.Space && (i == 0 || spaceBefore)) tokens.RemoveAt(i);
                else if (i == tokens.Count && spaceBefore) tokens.RemoveAt(--i);
            }
        }
    }

    // ---- Blocks ----

    /// <param name="continues">Whether the text continues the last block of <paramref name="tokens"/>, as further lines of a quote do.</param>
    private List<MarkdownToken> ParseBlocks(string source, List<MarkdownToken> tokens, bool continues = false)
    {
        if (++_depth > MaxDepth)
        {
            _depth--;
            if (source.Length > 0) tokens.Add(new MarkdownToken(Kind.Paragraph, source, source));
            return tokens;
        }

        var position = 0;
        while (position < source.Length)
        {
            var last = tokens.Count > 0 ? tokens[^1] : null;
            var lastIsText = last?.Kind is Kind.Paragraph or Kind.Text;

            if (ParseLatexBlock(source, position) is { } token)
            {
                Add(token);
            }
            else if (At(Patterns.BlankLines, source, position) is { Length: > 0 } blank)
            {
                position += blank.Length;
                if (blank.Length == 1 && last is not null) last.Raw += "\n";
                else tokens.Add(new MarkdownToken(Kind.Space, blank.Value));
            }
            else if (At(Patterns.IndentedCode, source, position) is { Success: true } indented)
            {
                var raw = TrimBlankLines(indented.Value);
                position += raw.Length;
                var text = Patterns.CodeIndent.Replace(raw, "");
                if (lastIsText) Append(last!, raw, text);
                else tokens.Add(new MarkdownToken(Kind.Code, raw, text));
            }
            else if ((token = ParseFence(source, position) ?? ParseHeading(source, position) ?? ParseRule(source, position)
                ?? ParseQuote(source, position) ?? ParseList(source, position)) is not null)
            {
                Add(token);
            }
            else if (At(Patterns.Html, source, position) is { Success: true } html)
            {
                Add(new MarkdownToken(Kind.Html, TrimBlankLines(html.Value)));
            }
            else if (At(Patterns.Definition, source, position) is { Success: true } definition)
            {
                position += definition.Length;
                var raw = definition.Value.TrimEnd('\n');
                position -= definition.Length - raw.Length;
                if (lastIsText) Append(last!, raw, raw);
                else if (_links.TryAdd(LinkKey(definition.Groups[1].Value), Unescape(StripAngles(definition.Groups[2].Value))))
                    tokens.Add(new MarkdownToken(Kind.Definition, raw));
            }
            else if ((token = ParseTable(source, position) ?? ParseUnderlinedHeading(source, position)) is not null)
            {
                Add(token);
            }
            else
            {
                var end = NextLatexBlock(source, position);
                if (_top && Patterns.Paragraph.Match(source, position, end - position) is { Success: true } paragraph)
                {
                    var raw = paragraph.Value;
                    position += raw.Length;
                    var text = raw.EndsWith('\n') ? raw[..^1] : raw;
                    if (continues && last?.Kind == Kind.Paragraph) Append(last, raw, text);
                    else tokens.Add(new MarkdownToken(Kind.Paragraph, raw, text));
                    continues = end != source.Length;
                }
                else
                {
                    var lineEnd = source.IndexOf('\n', position);
                    var raw = source[position..(lineEnd < 0 ? source.Length : lineEnd)];
                    position += raw.Length;
                    if (last?.Kind == Kind.Text) Append(last, raw, raw);
                    else tokens.Add(new MarkdownToken(Kind.Text, raw, raw));
                }
            }
        }
        _depth--;
        _top = true;
        return tokens;

        void Add(MarkdownToken token)
        {
            position += token.Raw.Length;
            tokens.Add(token);
        }

        static void Append(MarkdownToken last, string raw, string text)
        {
            last.Raw += (last.Raw.EndsWith('\n') ? "" : "\n") + raw;
            last.Text += "\n" + text;
        }
    }

    private static Match At(Regex regex, string source, int position) => regex.Match(source, position, source.Length - position);

    private static MarkdownToken? ParseFence(string source, int position)
    {
        if (At(Patterns.Fence, source, position) is not { Success: true } match) return null;
        var text = match.Groups[3].Value;
        // Code in an indented fence is indented by as much.
        if (Patterns.IndentedFence.Match(match.Value) is { Success: true } indented)
        {
            var width = indented.Groups[1].Length;
            text = string.Join('\n', text.Split('\n').Select(line => line.Length >= width && string.IsNullOrWhiteSpace(line[..width]) ? line[width..] : line));
        }
        return new MarkdownToken(Kind.Code, match.Value, text) { Language = Unescape(match.Groups[2].Value.Trim()) };
    }

    private static MarkdownToken? ParseHeading(string source, int position)
    {
        if (At(Patterns.Heading, source, position) is not { Success: true } match) return null;
        var text = match.Groups[2].Value.Trim();
        if (text.EndsWith('#'))
        {
            var trimmed = text.TrimEnd('#');
            if (trimmed.Length == 0 || trimmed.EndsWith(' ')) text = trimmed.Trim();
        }
        return new MarkdownToken(Kind.Heading, match.Value.TrimEnd('\n'), text) { Depth = match.Groups[1].Length };
    }

    private static MarkdownToken? ParseUnderlinedHeading(string source, int position) =>
        At(Patterns.UnderlinedHeading, source, position) is { Success: true } match
            ? new MarkdownToken(Kind.Heading, match.Value.TrimEnd('\n'), match.Groups[1].Value.Trim()) { Depth = match.Groups[2].Value[0] == '=' ? 1 : 2 }
            : null;

    private static MarkdownToken? ParseRule(string source, int position) =>
        At(Patterns.Rule, source, position) is { Success: true } match ? new MarkdownToken(Kind.Rule, match.Value.TrimEnd('\n')) : null;

    private MarkdownToken? ParseQuote(string source, int position)
    {
        if (At(Patterns.Quote, source, position) is not { Success: true } match) return null;
        var lines = match.Value.TrimEnd('\n').Split('\n');
        var raw = "";
        var text = "";
        var tokens = new List<MarkdownToken>();
        while (lines.Length > 0)
        {
            // Lines with a marker, and lines without one before them.
            var inQuote = false;
            var count = 0;
            for (; count < lines.Length; count++)
            {
                if (IsQuoteLine(lines[count])) inQuote = true;
                else if (inQuote) break;
            }
            var part = string.Join('\n', lines[..count]);
            lines = lines[count..];
            var content = Patterns.QuoteMarker.Replace(Patterns.QuotedUnderline.Replace(part, "\n    $1"), "");
            raw = raw.Length > 0 ? $"{raw}\n{part}" : part;
            text = text.Length > 0 ? $"{text}\n{content}" : content;

            var top = _top;
            _top = true;
            ParseBlocks(content, tokens, continues: true);
            _top = top;
            if (lines.Length == 0) break;

            // The remaining lines have no marker. They can still continue the last block.
            var last = tokens.Count > 0 ? tokens[^1] : null;
            var rest = string.Join('\n', lines);
            if (last?.Kind == Kind.Code) break;
            if (last?.Kind == Kind.Quote)
            {
                var quote = ParseQuote(last.Raw + "\n" + Patterns.QuoteMarker.Replace(rest, ""), 0)!;
                tokens[^1] = quote;
                raw = $"{raw}\n{rest}";
                text = text[..^last.Text.Length] + quote.Text;
                break;
            }
            if (last?.Kind == Kind.List)
            {
                var continued = last.Raw + "\n" + rest;
                var list = ParseList(continued, 0)!;
                tokens[^1] = list;
                raw = raw[..^last.Raw.Length] + list.Raw;
                text = text[..^last.Raw.Length] + list.Raw;
                lines = continued[list.Raw.Length..].Split('\n');
            }
        }
        return new MarkdownToken(Kind.Quote, raw, text) { Children = tokens };

        static bool IsQuoteLine(string line)
        {
            var spaces = line.AsSpan().IndexOfAnyExcept(' ');
            return spaces is >= 0 and <= 3 && line[spaces] == '>';
        }
    }

    private MarkdownToken? ParseList(string source, int position)
    {
        if (At(Patterns.ListStart, source, position) is not { Success: true } first) return null;
        var bullet = first.Groups[1].Value.Trim();
        var ordered = bullet.Length > 1;
        var list = new MarkdownToken(Kind.List, "") { Start = ordered ? int.Parse(bullet.AsSpan(0, bullet.Length - 1)) : null };
        var start = position;
        var endsWithBlank = false;

        while (position < source.Length)
        {
            var markerLength = BulletLength(source, position, bullet[^1], ordered);
            if (markerLength == 0 || At(Patterns.Rule, source, position).Success) break;

            var itemStart = position;
            var line = NextLine(position);
            position = Math.Min(source.Length, position + line.Length + 1);
            var content = ExpandTabs(line[markerLength..], markerLength);
            var blank = string.IsNullOrWhiteSpace(content);
            string text;
            int indent;
            if (blank)
            {
                indent = markerLength + 1;
                text = "";
            }
            else
            {
                indent = content.AsSpan().IndexOfAnyExcept(' ');
                if (indent > 4) indent = 1; // The item starts with indented code.
                text = content[indent..];
                indent += markerLength;
            }

            if (blank && position < source.Length && NextLine(position).AsSpan().IndexOfAnyExcept(' ', '\t') < 0)
            {
                // An item without text ends at the blank line after it.
                position = Math.Min(source.Length, position + NextLine(position).Length + 1);
            }
            else
            {
                while (position < source.Length)
                {
                    var next = NextLine(position);
                    var expanded = next.Replace("\t", "    ");
                    if (StartsBlock(next, indent, withBullets: true)) break;
                    var nextIndent = expanded.AsSpan().IndexOfAnyExcept(' ');
                    if (nextIndent >= indent || string.IsNullOrWhiteSpace(next))
                    {
                        text += "\n" + (expanded.Length > indent ? expanded[indent..] : "");
                    }
                    else
                    {
                        // Text can continue the paragraph before it without the indentation.
                        if (blank || content.Replace("\t", "    ").AsSpan().IndexOfAnyExcept(' ') >= 4 || StartsBlock(content, indent, withBullets: false)) break;
                        text += "\n" + next;
                    }
                    blank = string.IsNullOrWhiteSpace(next);
                    position = Math.Min(source.Length, position + next.Length + 1);
                    content = expanded.Length > indent ? expanded[indent..] : "";
                }
            }

            var raw = source[itemStart..position];
            if (!list.Loose)
            {
                if (endsWithBlank) list.Loose = true;
                else if (Patterns.DoubleBlankEnd.IsMatch(raw)) endsWithBlank = true;
            }
            list.Children.Add(new MarkdownToken(Kind.ListItem, raw, text));
        }

        if (list.Children.Count == 0) return null;
        list.Children[^1].Raw = list.Children[^1].Raw.TrimEnd();
        list.Children[^1].Text = list.Children[^1].Text.TrimEnd();
        list.Raw = source[start..position].TrimEnd();

        foreach (var item in list.Children)
        {
            _top = false;
            item.Children = ParseBlocks(item.Text, []);
            list.Loose = list.Loose || item.Children.Any(child => child.Kind == Kind.Space && Patterns.TwoLineBreaks.IsMatch(child.Raw));
            if (item.Children is [{ Kind: Kind.Text or Kind.Paragraph } text, ..] && Patterns.TaskMarker.Match(item.Text) is { Success: true } task)
            {
                item.Checked = task.Groups[1].Value != " ";
                text.Raw = Patterns.TaskMarker.Replace(text.Raw, "");
                text.Text = Patterns.TaskMarker.Replace(text.Text, "");
            }
        }
        if (list.Loose)
        {
            foreach (var child in list.Children.SelectMany(item => item.Children))
                if (child.Kind == Kind.Text) child.Kind = Kind.Paragraph;
        }
        return list;

        string NextLine(int from)
        {
            var end = source.IndexOf('\n', from);
            return source[from..(end < 0 ? source.Length : end)];
        }

        // Whether a line in an item that starts at the indentation begins another block.
        static bool StartsBlock(string line, int indent, bool withBullets)
        {
            var spaces = line.AsSpan().IndexOfAnyExcept(' ');
            if (spaces < 0 || spaces > Math.Min(3, indent - 1)) return false;
            var rest = line[spaces..];
            return rest.StartsWith("```", StringComparison.Ordinal) || rest.StartsWith("~~~", StringComparison.Ordinal) || rest[0] == '#'
                || Patterns.RuleAtLineStart.IsMatch(rest)
                || withBullets && (rest[0] == '>' || Patterns.HtmlAtLineStart.IsMatch(rest) || Patterns.BulletAtLineStart.IsMatch(rest));
        }
    }

    /// <summary>The length of a list marker of the same kind with its indentation, or 0.</summary>
    private static int BulletLength(string source, int position, char marker, bool ordered)
    {
        var i = position;
        while (i < source.Length && source[i] == ' ' && i < position + 3) i++;
        if (ordered)
        {
            var digits = i;
            while (i < source.Length && char.IsAsciiDigit(source[i]) && i < digits + 9) i++;
            if (i == digits) return 0;
        }
        if (i >= source.Length || source[i] != marker) return 0;
        i++;
        return i == source.Length || source[i] is ' ' or '\t' or '\n' ? i - position : 0;
    }

    private static string ExpandTabs(string text, int column)
    {
        if (!text.Contains('\t')) return text;
        var result = new System.Text.StringBuilder();
        foreach (var c in text)
        {
            var width = c == '\t' ? 4 - column % 4 : 1;
            result.Append(c == '\t' ? ' ' : c, width);
            column += width;
        }
        return result.ToString();
    }

    private static MarkdownToken? ParseTable(string source, int position)
    {
        if (At(Patterns.Table, source, position) is not { Success: true } match) return null;
        var delimiter = match.Groups[2].Value;
        if (!delimiter.AsSpan().ContainsAny(':', '|')) return null;
        var header = SplitCells(match.Groups[1].Value);
        if (delimiter.StartsWith('|')) delimiter = delimiter[1..];
        delimiter = delimiter.TrimEnd(' ');
        if (delimiter.EndsWith('|')) delimiter = delimiter[..^1];
        if (header.Count != delimiter.Split('|').Length) return null;

        List<MarkdownToken[]> rows = [ToCells(header)];
        if (!string.IsNullOrWhiteSpace(match.Groups[3].Value))
        {
            var lines = match.Groups[3].Value.Split('\n');
            var count = string.IsNullOrWhiteSpace(lines[^1]) && lines.Length > 1 ? lines.Length - 1 : lines.Length;
            foreach (var line in lines.AsSpan(0, count))
            {
                var cells = SplitCells(line);
                if (cells.Count > header.Count) cells.RemoveRange(header.Count, cells.Count - header.Count);
                while (cells.Count < header.Count) cells.Add("");
                rows.Add(ToCells(cells));
            }
        }
        return new MarkdownToken(Kind.Table, match.Value.TrimEnd('\n')) { Rows = rows };

        static MarkdownToken[] ToCells(List<string> cells) => [.. cells.Select(cell => new MarkdownToken(Kind.Text, cell, cell))];
    }

    private static List<string> SplitCells(string row)
    {
        var cells = new List<string>();
        var start = 0;
        for (var i = 0; i <= row.Length; i++)
        {
            if (i < row.Length && (row[i] != '|' || IsEscaped(row, i))) continue;
            cells.Add(row[start..i]);
            start = i + 1;
        }
        if (string.IsNullOrWhiteSpace(cells[0])) cells.RemoveAt(0);
        if (cells.Count > 0 && string.IsNullOrWhiteSpace(cells[^1])) cells.RemoveAt(cells.Count - 1);
        for (var i = 0; i < cells.Count; i++) cells[i] = cells[i].Trim().Replace("\\|", "|");
        return cells;
    }

    private static bool IsEscaped(string text, int index)
    {
        var backslashes = 0;
        while (index - backslashes > 0 && text[index - backslashes - 1] == '\\') backslashes++;
        return backslashes % 2 == 1;
    }

    /// <summary>Removes blank lines at the end, if there are several.</summary>
    private static string TrimBlankLines(string text)
    {
        var end = text.Length;
        var blank = 0;
        while (end > 0)
        {
            var lineStart = text.LastIndexOf('\n', end - 1) + 1;
            if (text.AsSpan(lineStart, end - lineStart).IndexOfAnyExcept(' ', '\t') >= 0) break;
            blank++;
            end = lineStart - 1;
            if (lineStart == 0) break;
        }
        if (text.EndsWith('\n') && end == text.Length) blank++;
        return blank < 2 ? text : text[..Math.Max(0, end)];
    }

    private static string LinkKey(string label) => Whitespace.Replace(label, " ").ToLowerInvariant();
    private static string StripAngles(string href) => href.Length > 1 && href[0] == '<' && href[^1] == '>' ? href[1..^1] : href;
    private static string Unescape(string text) => text.Contains('\\') ? Patterns.EscapedPunctuation.Replace(text, "$1") : text;

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace { get; }

    // ---- Block formulas ----

    private static MarkdownToken? ParseLatexBlock(string source, int position)
    {
        var start = position;
        while (start < source.Length && source[start] == ' ' && start < position + 3) start++;
        if (!StartsWith(source, start, "$$") && !StartsWith(source, start, "\\[")) return null;

        // A formula never spans a table. Without this check, an opening delimiter without an end would hide the table after it.
        var isDollar = source[start] == '$';
        if (At(isDollar ? Patterns.DollarBlock : Patterns.BracketBlock, source, position) is { Success: true } closed && closed.Groups[1].Length > 0 && !ContainsTable(closed.Groups[1].Value))
            return new MarkdownToken(Kind.LatexBlock, closed.Value, closed.Groups[1].Value.Trim());

        var open = At(Patterns.OpenLatexBlock, source, position);
        var text = open.Groups[2].Value;
        return text.Length > 0 && (!isDollar || Patterns.MathSign.IsMatch(text)) && !ContainsTable(text)
            ? new MarkdownToken(Kind.LatexBlock, open.Value, text) { Pending = true }
            : null;
    }

    private static bool ContainsTable(string source)
    {
        var lines = source.Split('\n');
        for (var i = 0; i < lines.Length - 1; i++)
        {
            if ((lines[i].Contains('|') || lines[i + 1].Contains('|')) && Patterns.TableDelimiterRow.IsMatch(lines[i + 1])) return true;
        }
        return false;
    }

    /// <summary>Where a formula can end the paragraph that starts at the position, or the end of the text.</summary>
    private static int NextLatexBlock(string source, int position)
    {
        position++;
        if (position >= source.Length) return source.Length;
        var end = At(Patterns.BlankLine, source, position) is { Success: true } blank ? blank.Index : source.Length;
        var match = Patterns.LatexBlockStart.Match(source, position, end - position);
        return match.Success ? match.Index + (match.Value[0] == '\n' ? 1 : 0) : source.Length;
    }

    private static bool StartsWith(string text, int position, string value) => string.CompareOrdinal(text, position, value, 0, value.Length) == 0;
}
