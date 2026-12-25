using System.Text;
using Kind = TauSharp.Tui.MarkdownTokenKind;
using Patterns = TauSharp.Tui.MarkdownPatterns;

namespace TauSharp.Tui;

internal sealed partial class MarkdownLexer
{
    // Tags can stay open from one block to the next.
    private bool _inLink;
    private bool _inRawTag;
    /// <summary>A link was found, which means that the brackets around it cannot be a link too.</summary>
    private bool _foundLink;

    private bool IsInlineStateClear => !_inLink && !_inRawTag;

    private List<MarkdownToken> ParseInline(string source)
    {
        var tokens = new List<MarkdownToken>();
        if (source.Length == 0) return tokens;
        if (++_depth > MaxDepth)
        {
            _depth--;
            tokens.Add(new MarkdownToken(Kind.Text, source, source));
            return tokens;
        }

        EmphasisMask? mask = null;
        var previous = -1; // The character before the current position, if it was plain text.
        for (var position = 0; position < source.Length;)
        {
            var token = ParseSpecial(source, position, previous, ref mask);
            if (token is null)
            {
                var text = Patterns.PlainText.Match(source, position, NextFormula(source, position) - position).Value;
                position += text.Length;
                if (text[^1] != '_') previous = text[^1];
                AddText(tokens, text);
                continue;
            }
            position += token.Raw.Length;
            previous = -1;
            if (token.Kind == Kind.Text) AddText(tokens, token.Raw);
            else tokens.Add(token);
        }
        _depth--;
        return tokens;
    }

    private static void AddText(List<MarkdownToken> tokens, string text)
    {
        if (tokens is [.., { Kind: Kind.Text } last])
        {
            last.Raw += text;
            last.Text += text;
        }
        else
        {
            tokens.Add(new MarkdownToken(Kind.Text, text, text));
        }
    }

    /// <summary>Parses anything but plain text at the position.</summary>
    private MarkdownToken? ParseSpecial(string source, int position, int previous, ref EmphasisMask? mask)
    {
        switch (source[position])
        {
            case '$':
                return ParseFormula(source, position);
            case '\\':
                if (ParseFormula(source, position) is { } formula) return formula;
                if (position + 1 < source.Length && char.IsAscii(source[position + 1]) && (char.IsPunctuation(source[position + 1]) || char.IsSymbol(source[position + 1])))
                    return new MarkdownToken(Kind.Escape, source.Substring(position, 2), source.Substring(position + 1, 1));
                return ParseBreak(source, position);
            case ' ':
                return ParseBreak(source, position);
            case '<':
                return ParseTag(source, position) ?? ParseAngleLink(source, position);
            case '!' or '[':
                return ParseLink(source, position) ?? ParseReferenceLink(source, position);
            case '*' or '_':
                return ParseEmphasis(source, position, previous, ref mask) ?? (source[position] == '_' ? ParseUrl(source, position) : null);
            case '`':
                return ParseCodeSpan(source, position);
            case '~':
                return At(Patterns.Strikethrough, source, position) is { Success: true } match
                    ? new MarkdownToken(Kind.Strikethrough, match.Value, match.Groups[1].Value) { Children = ParseInline(match.Groups[1].Value) }
                    : null;
            default:
                return ParseUrl(source, position);
        }
    }

    private static MarkdownToken? ParseBreak(string source, int position) =>
        At(Patterns.LineBreak, source, position) is { Success: true } match ? new MarkdownToken(Kind.Break, match.Value) : null;

    private static MarkdownToken? ParseCodeSpan(string source, int position)
    {
        if (At(Patterns.CodeSpan, source, position) is not { Success: true } match) return null;
        var text = match.Groups[2].Value.Replace('\n', ' ');
        if (text.Length > 1 && text[0] == ' ' && text[^1] == ' ' && text.AsSpan().ContainsAnyExcept(' ')) text = text[1..^1];
        return new MarkdownToken(Kind.CodeSpan, match.Value, text);
    }

    private MarkdownToken? ParseTag(string source, int position)
    {
        if (At(Patterns.Tag, source, position) is not { Success: true } match) return null;
        var tag = match.Value;
        if (tag.StartsWith("<a ", StringComparison.OrdinalIgnoreCase)) _inLink = true;
        else if (tag.StartsWith("</a>", StringComparison.OrdinalIgnoreCase)) _inLink = false;
        if (Patterns.RawTag.Match(tag) is { Success: true } raw) _inRawTag = raw.Groups[1].Length == 0;
        return new MarkdownToken(Kind.InlineHtml, tag, tag);
    }

    // ---- Links ----

    private MarkdownToken? ParseLink(string source, int position)
    {
        if (At(Patterns.Link, source, position) is not { Success: true } match) return null;
        var raw = match.Value;
        var href = match.Groups[2].Value;
        if (href.StartsWith('<'))
        {
            if (!href.EndsWith('>') || IsEscaped(href, href.Length - 1)) return null;
        }
        else
        {
            var end = UnmatchedParenthesis(href);
            if (end == -2) return null;
            if (end >= 0)
            {
                href = href[..end];
                raw = raw[..((raw[0] == '!' ? 5 : 4) + match.Groups[1].Length + end)].Trim();
            }
        }
        return CreateLink(raw, match.Groups[1].Value, Unescape(StripAngles(href.Trim())));
    }

    /// <summary>The index of the first closing parenthesis without an opening one, -1 without any, or -2 when one stays open.</summary>
    private static int UnmatchedParenthesis(string text)
    {
        if (!text.Contains(')')) return -1;
        var level = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\') i++;
            else if (text[i] == '(') level++;
            else if (text[i] == ')' && --level < 0) return i;
        }
        return level > 0 ? -2 : -1;
    }

    private MarkdownToken? ParseReferenceLink(string source, int position)
    {
        var match = At(Patterns.ReferenceLink, source, position);
        if (!match.Success) match = At(Patterns.ShortReferenceLink, source, position);
        if (!match.Success) return null;
        var label = match.Groups[2].Length > 0 ? match.Groups[2].Value : match.Groups[1].Value;
        return _links.TryGetValue(LinkKey(label), out var href)
            ? CreateLink(match.Value, match.Groups[1].Value, href)
            : new MarkdownToken(Kind.Text, source.Substring(position, 1));
    }

    private MarkdownToken? CreateLink(string raw, string label, string href)
    {
        var text = label.Replace("\\[", "[").Replace("\\]", "]");
        var (foundLink, inRawTag) = (_foundLink, _inRawTag);
        _inLink = true;
        _foundLink = false;
        var children = ParseInline(text);
        var hasInnerLink = _foundLink;
        _foundLink = foundLink;
        _inLink = false;
        if (raw[0] == '!') return new MarkdownToken(Kind.Image, raw, text) { Href = href };
        if (hasInnerLink)
        {
            _inRawTag = inRawTag;
            return null;
        }
        _foundLink = true;
        return new MarkdownToken(Kind.Link, raw, text) { Href = href, Children = children };
    }

    private static MarkdownToken? ParseAngleLink(string source, int position) =>
        At(Patterns.AngleLink, source, position) is { Success: true } match ? CreateUrl(match.Value, match.Groups[1].Value, match.Groups[2].Success ? "mailto:" : "") : null;

    private MarkdownToken? ParseUrl(string source, int position)
    {
        if (_inLink || MatchUrl(source, position, source.Length) is not { } token) return null;
        // A URL without brackets around it ends at CJK punctuation, which stands without spaces.
        for (var i = 0; i < token.Raw.Length; i++)
        {
            if (token.Raw[i] > 127 && !AnsiText.IsWhitespace(token.Raw[i]) && TokenText.IsSeparator(token.Raw[i])) return MatchUrl(source, position, position + i);
        }
        return token;
    }

    private static MarkdownToken? MatchUrl(string source, int position, int end)
    {
        if (Patterns.Url.Match(source, position, end - position) is not { Success: true } match) return null;
        if (match.Groups[2].Success) return CreateUrl(match.Value, match.Value, "mailto:");
        var url = match.Value;
        while (true)
        {
            var shorter = Patterns.UrlWithoutEnd.Match(url).Value;
            if (shorter == url) break;
            url = shorter;
        }
        return url.Length == 0 ? null : CreateUrl(url, url, match.Groups[1].Value == "www." ? "http://" : "");
    }

    private static MarkdownToken CreateUrl(string raw, string text, string prefix) =>
        new(Kind.Link, raw, text) { Href = prefix + text, Children = [new MarkdownToken(Kind.Text, text, text)] };

    // ---- Emphasis ----

    /// <summary>
    /// The text in which emphasis looks for its closing delimiter, as character classes (see <see cref="Patterns.StarDelimiter"/>).
    /// Links, code and tags are masked, because delimiters in them do not count.
    /// </summary>
    private sealed record EmphasisMask(string Classes, int[]? Positions)
    {
        /// <summary>The index in <see cref="Classes"/> of a position in the text.</summary>
        public int IndexOf(int position) => Positions is null ? position : Array.BinarySearch(Positions, position) is >= 0 and var index ? index : throw new InvalidOperationException();
        public int PositionOf(int index) => Positions is null ? index : Positions[index];
    }

    private static char ClassOf(Rune rune)
    {
        if (rune.IsAscii)
        {
            var c = (char)rune.Value;
            return c is '*' or '_' or '~' ? c : char.IsAsciiLetterOrDigit(c) ? 'a' : AnsiText.IsWhitespace(c) ? ' ' : char.IsControl(c) ? 'a' : '.';
        }
        var isSpace = rune.IsBmp && AnsiText.IsWhitespace((char)rune.Value);
        if (UnicodeRanges.IsCjk(rune.Value)) return isSpace ? 'z' : 'c';
        return isSpace ? ' ' : Rune.IsPunctuation(rune) || Rune.IsSymbol(rune) ? '.' : 'a';
    }

    private EmphasisMask CreateMask(string source)
    {
        var masked = source;
        if (_links.Count > 0 && masked.Contains('[')) masked = MaskReferences(masked);
        if (masked.Contains('\\')) masked = Patterns.EscapedPunctuation.Replace(masked, "++");
        if (masked.AsSpan().ContainsAny('[', '`', '<')) masked = Patterns.Opaque.Replace(masked, match => $"[{new string('a', match.Length - 2)}]");

        var hasSurrogates = masked.AsSpan().ContainsAnyInRange('\ud800', '\udfff');
        var positions = hasSurrogates ? new List<int>(masked.Length) : null;
        var classes = new StringBuilder(masked.Length);
        var position = 0;
        foreach (var rune in masked.EnumerateRunes())
        {
            positions?.Add(position);
            classes.Append(ClassOf(rune));
            position += rune.Utf16SequenceLength;
        }
        positions?.Add(position);
        return new EmphasisMask(classes.ToString(), positions?.ToArray());
    }

    private string MaskReferences(string text) => Patterns.AnyReference.Replace(text, match =>
    {
        var value = match.Value;
        var bracket = value.LastIndexOf('[');
        if (!_links.ContainsKey(value[(bracket + 1)..^1])) return value;
        if (bracket > 1 && value[0] != '!')
        {
            var label = value[1..(bracket - 1)];
            if (HasLink(label)) return $"[{MaskReferences(label)}][{new string('a', value.Length - bracket - 2)}]";
        }
        return $"[{new string('a', value.Length - 2)}]";
    });

    private bool HasLink(string text)
    {
        if (!text.Contains('[')) return false;
        foreach (System.Text.RegularExpressions.Match match in Patterns.Opaque.Matches(text))
            if (Patterns.Link.IsMatch(match.Value) && (match.Index == 0 || text[match.Index - 1] != '!')) return true;
        foreach (System.Text.RegularExpressions.Match match in Patterns.AnyReference.Matches(text))
        {
            var value = match.Value;
            var bracket = value.LastIndexOf('[');
            if (value[0] != '!' && _links.ContainsKey(value[(bracket + 1)..^1]) || bracket > 1 && HasLink(value[1..(bracket - 1)])) return true;
        }
        return false;
    }

    private MarkdownToken? ParseEmphasis(string source, int position, int previous, ref EmphasisMask? mask)
    {
        var delimiter = source[position];
        var open = 1;
        while (position + open < source.Length && source[position + open] == delimiter) open++;
        if (position + open >= source.Length || !Rune.TryGetRuneAt(source, position + open, out var next)) return null;
        var nextClass = ClassOf(next);
        if (nextClass is ' ' or 'z') return null;
        var nextIsWord = nextClass is 'a' or '~' || nextClass == 'c' && !Rune.IsPunctuation(next) && !Rune.IsSymbol(next);
        // An underscore inside a word is part of the word.
        if (delimiter == '_' && nextIsWord && previous >= 0 && (char.IsLetter((char)previous) || char.IsNumber((char)previous))) return null;

        mask ??= CreateMask(source);
        var start = mask.IndexOf(position);
        if (nextClass is '.' or '*' or '_' && previous >= 0)
        {
            var before = start - 1;
            if (source[position - 1] is >= '\ufe00' and <= '\ufe0e' && before > 0) before--; // A variation selector belongs to the character before it.
            if (!CanPrecede(mask.Classes[before]) && !(Rune.TryCreate((char)previous, out var rune) && CanPrecede(ClassOf(rune)))) return null;
        }

        var total = open;
        var middle = 0;
        var from = start + open;
        var pattern = delimiter == '*' ? Patterns.StarDelimiter : Patterns.UnderscoreDelimiter;
        for (var match = pattern.Match(mask.Classes, from, mask.Classes.Length - from); match.Success; match = match.NextMatch())
        {
            var group = 1;
            while (group < match.Groups.Count && !match.Groups[group].Success) group++;
            if (group == match.Groups.Count) continue;
            var length = match.Groups[group].Length;
            var after = match.Index + match.Length;
            // Next to CJK characters a delimiter can open and close.
            var nextToCjk = group <= 4 && (match.Value[0] is 'c' or 'z' || after < mask.Classes.Length && mask.Classes[after] is 'c' or 'z');
            var canDoBoth = group >= 5;
            if (group is 3 or 4 && !nextToCjk)
            {
                total += length;
                continue;
            }
            if (canDoBoth || nextToCjk)
            {
                if (open % 3 != 0 && (open + length) % 3 == 0)
                {
                    middle += length;
                    continue;
                }
                if (canDoBoth && previous == delimiter) break;
            }
            total -= length;
            if (total > 0) continue;
            length = Math.Min(length, length + total + middle);
            var raw = source[position..(mask.PositionOf(match.Index + 1) + length)];
            var isStrong = Math.Min(open, length) % 2 == 0;
            var text = isStrong ? raw[2..^2] : raw[1..^1];
            return new MarkdownToken(isStrong ? Kind.Strong : Kind.Emphasis, raw, text) { Children = ParseInline(text) };
        }
        return null;

        static bool CanPrecede(char characterClass) => characterClass is ' ' or 'z' or 'c' or '.' or '~';
    }

    // ---- Formulas ----

    private static int NextFormula(string source, int position)
    {
        while (++position < source.Length)
        {
            var found = source.AsSpan(position).IndexOfAny('$', '\\');
            if (found < 0) break;
            position += found;
            if (source[position] == '$' || position + 1 < source.Length && source[position + 1] is '(' or '[') return position;
        }
        return source.Length;
    }

    private static MarkdownToken? ParseFormula(string source, int position)
    {
        string opening, closing;
        if (StartsWith(source, position, "$$")) opening = closing = "$$";
        else if (StartsWith(source, position, "\\(")) (opening, closing) = ("\\(", "\\)");
        else if (StartsWith(source, position, "\\[")) (opening, closing) = ("\\[", "\\]");
        else if (source[position] == '$' && !(position + 1 < source.Length && AnsiText.IsWhitespace(source[position + 1]))) opening = closing = "$";
        else return null;

        var start = position + opening.Length;
        var end = source.IndexOf(closing, start, StringComparison.Ordinal);
        while (end >= 0 && IsEscapedFrom(source, end, position)) end = source.IndexOf(closing, end + closing.Length, StringComparison.Ordinal);
        if (end < 0)
        {
            // This can be a formula that is still arriving. One in dollars cannot span lines, and a dollar before a digit is usually money.
            var pending = source[start..];
            return opening[0] == '\\' || !(pending.Length > 0 && char.IsAsciiDigit(pending[0])) && !pending.Contains('\n') && Patterns.MathSign.IsMatch(pending)
                ? new MarkdownToken(Kind.Latex, source[position..], pending) { Pending = true }
                : null;
        }

        var text = source[start..end];
        var after = end + closing.Length;
        if (opening == "$" && text.Length > 0 && (AnsiText.IsWhitespace(text[^1]) || text.Contains('`') || after < source.Length && char.IsAsciiDigit(source[after]) || IsVariable(text, source, after)))
            return null;
        return text.Length == 0 || text.Contains('\n') ? null : new MarkdownToken(Kind.Latex, source[position..after], text);

        // Two environment variables, as in $HOME/$USER.
        static bool IsVariable(string text, string source, int after)
        {
            if (after >= source.Length || !(char.IsAsciiLetter(source[after]) || source[after] == '_')) return false;
            if (!(char.IsAsciiLetterUpper(text[0]) || text[0] == '_')) return false;
            var end = 1;
            while (end < text.Length && (char.IsAsciiLetterUpper(text[end]) || char.IsAsciiDigit(text[end]) || text[end] == '_')) end++;
            return end == text.Length || end == text.Length - 1 && !char.IsAsciiLetterOrDigit(text[end]);
        }

        static bool IsEscapedFrom(string text, int index, int start)
        {
            var backslashes = 0;
            while (index - backslashes > start && text[index - backslashes - 1] == '\\') backslashes++;
            return backslashes % 2 == 1;
        }
    }
}
