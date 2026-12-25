using System.Text;
using System.Text.RegularExpressions;

namespace TauSharp.Tui;

/// <summary>Measures, cuts and wraps text that contains terminal escape sequences.</summary>
public static partial class AnsiText
{
    private const int WidthCacheSize = 4096;

    // Two generations: when the current one is full it becomes the old one, so lines in use survive without an eviction list.
    [ThreadStatic] private static Dictionary<string, int>? s_widths;
    [ThreadStatic] private static Dictionary<string, int>? s_oldWidths;

    /// <summary>Length of the CSI, OSC or APC sequence at <paramref name="position"/>, or 0 when there is none.</summary>
    public static int SequenceLength(ReadOnlySpan<char> text, int position)
    {
        if (position + 1 >= text.Length || text[position] != '\x1b') return 0;
        var body = text[(position + 2)..];
        switch (text[position + 1])
        {
            case '[':
                var end = body.IndexOfAny("mGKHJ");
                return end < 0 ? 0 : end + 3;
            case ']' or '_':
                for (var i = 0; i < body.Length; i++)
                {
                    if (body[i] == '\a') return i + 3;
                    if (body[i] == '\x1b' && i + 1 < body.Length && body[i + 1] == '\\') return i + 4;
                }
                return 0;
            default:
                return 0;
        }
    }

    /// <summary>Start of the next escape sequence at or after <paramref name="start"/>, or the text's length.</summary>
    private static int NextSequence(string text, int start)
    {
        while (start < text.Length)
        {
            var escape = text.IndexOf('\x1b', start);
            if (escape < 0) break;
            if (SequenceLength(text, escape) > 0) return escape;
            start = escape + 1;
        }
        return text.Length;
    }

    /// <summary>Width of <paramref name="text"/> in terminal cells, without its escape sequences.</summary>
    public static int VisibleWidth(string text)
    {
        var simple = SimpleWidth(text);
        if (simple >= 0) return simple;

        var widths = s_widths ??= new(WidthCacheSize);
        if (widths.TryGetValue(text, out var width)) return width;
        if (s_oldWidths is null || !s_oldWidths.TryGetValue(text, out width))
        {
            width = 0;
            for (var i = 0; i < text.Length;)
            {
                var sequence = SequenceLength(text, i);
                if (sequence > 0) { i += sequence; continue; }
                var end = NextSequence(text, i);
                width += PlainWidth(text.AsSpan(i, end - i));
                i = end;
            }
        }
        if (widths.Count >= WidthCacheSize)
        {
            s_oldWidths = widths;
            widths = s_widths = new(WidthCacheSize);
        }
        widths[text] = width;
        return width;
    }

    private static int PlainWidth(ReadOnlySpan<char> text)
    {
        var width = 0;
        while (!text.IsEmpty)
        {
            var length = Graphemes.NextLength(text);
            width += Graphemes.Width(text[..length]);
            text = text[length..];
        }
        return width;
    }

    /// <summary>Width of ASCII, box drawing, tabs and escape sequences, or -1 when the text holds anything else.</summary>
    private static int SimpleWidth(string text)
    {
        var width = 0;
        for (var i = 0; i < text.Length;)
        {
            var c = text[i];
            if (c is >= ' ' and <= '~' or >= '\u2500' and <= '\u259f') { width++; i++; }
            else if (c == '\t') { width += Graphemes.TabWidth; i++; }
            else if (c == '\x1b' && SequenceLength(text, i) is > 0 and var length) i += length;
            else return -1;
        }
        return width;
    }

    internal static bool IsPrintableAscii(ReadOnlySpan<char> text) => text.IndexOfAnyExceptInRange(' ', '~') < 0;

    /// <summary>Removes escape sequences and keeps the visible text.</summary>
    public static string Strip(string text)
    {
        if (!text.Contains('\x1b')) return text;
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length;)
        {
            var length = SequenceLength(text, i);
            if (length > 0) i += length;
            else result.Append(text[i++]);
        }
        return result.ToString();
    }

    private static string SequencesOf(string text)
    {
        var result = "";
        for (var i = NextSequence(text, 0); i < text.Length; i = NextSequence(text, i))
        {
            var length = SequenceLength(text, i);
            result += text.Substring(i, length);
            i += length;
        }
        return result;
    }

    [GeneratedRegex(@"[\u0000-\u001f\u007f-\u009f]+")]
    private static partial Regex ControlCharacters { get; }

    /// <summary>Replaces each run of control characters (ESC, BEL, newlines and so on) with one space.</summary>
    public static string ReplaceControlCharacters(string text) => ControlCharacters.Replace(text, " ");

    /// <summary>
    /// Prepares text for the terminal: tabs become three spaces, and precomposed Thai and Lao AM vowels, which some terminals
    /// redraw badly, are decomposed. Neither changes the width.
    /// </summary>
    public static string NormalizeOutput(string text)
    {
        if (text.AsSpan().IndexOfAny('\u0e33', '\u0eb3') >= 0)
            text = text.Replace("\u0e33", "\u0e4d\u0e32").Replace("\u0eb3", "\u0ecd\u0eb2");
        if (!text.Contains('\t')) return text;
        var result = new StringBuilder(text.Length + 16);
        for (var i = 0; i < text.Length;)
        {
            var length = SequenceLength(text, i);
            if (length > 0) { result.Append(text, i, length); i += length; }
            else if (text[i] == '\t') { result.Append(' ', Graphemes.TabWidth); i++; }
            else result.Append(text[i++]);
        }
        return result.ToString();
    }

    /// <summary>Cells taken by the grapheme at a visible column, as a start and an exclusive end.</summary>
    public static (int Start, int End)? GraphemeCellsAt(string line, int column)
    {
        var current = 0;
        for (var i = 0; i < line.Length;)
        {
            var sequence = SequenceLength(line, i);
            if (sequence > 0) { i += sequence; continue; }
            var end = NextSequence(line, i);
            while (i < end)
            {
                var length = Graphemes.NextLength(line.AsSpan(i, end - i));
                var width = Graphemes.Width(line.AsSpan(i, length));
                if (width > 0 && column >= current && column < current + width) return (current, current + width);
                current += width;
                i += length;
            }
        }
        return null;
    }

    [GeneratedRegex(@"^\x1b\]8;[^;]*;([^\x07\x1b]*)(?:\x07|\x1b\\)$")]
    private static partial Regex HyperlinkSequence { get; }

    /// <summary>The OSC 8 hyperlink that covers a visible column.</summary>
    public static string? HyperlinkAt(string line, int column)
    {
        string? url = null;
        var current = 0;
        for (var i = 0; i < line.Length;)
        {
            var sequence = SequenceLength(line, i);
            if (sequence > 0)
            {
                var match = HyperlinkSequence.Match(line.Substring(i, sequence));
                if (match.Success) url = match.Groups[1].Length > 0 ? match.Groups[1].Value : null;
                i += sequence;
                continue;
            }
            var end = NextSequence(line, i);
            while (i < end)
            {
                var length = Graphemes.NextLength(line.AsSpan(i, end - i));
                var width = Graphemes.Width(line.AsSpan(i, length));
                if (column >= current && column < current + width) return url;
                current += width;
                i += length;
            }
        }
        return null;
    }

    /// <summary>The background color still active at the end of a text, as an SGR sequence.</summary>
    public static string ActiveBackground(string text)
    {
        var tracker = new AnsiStyleTracker();
        tracker.ProcessText(text);
        return tracker.BackgroundCode;
    }

    /// <summary>Pads a line to <paramref name="width"/> and applies a background to all of it.</summary>
    public static string ApplyBackground(string line, int width, Func<string, string> background) =>
        background(line + new string(' ', Math.Max(0, width - VisibleWidth(line))));

    /// <summary>Whether lines may break before and after this grapheme although it is not a space.</summary>
    internal static bool IsCjkBreak(ReadOnlySpan<char> grapheme)
    {
        foreach (var rune in grapheme.EnumerateRunes())
            if (rune.Value > 0x7f && UnicodeRanges.IsCjkBreak(rune.Value)) return true;
        return false;
    }

    /// <summary>
    /// Wraps text at words, and inside words that are too long. Styles continue on the next line. Lines are not padded.
    /// </summary>
    public static List<string> Wrap(string text, int width)
    {
        if (text.Length == 0) return [""];
        if (!text.AsSpan().ContainsAny('\n', '\r')) return WrapLine(text, width);
        var result = new List<string>();
        var tracker = new AnsiStyleTracker();
        foreach (var line in text.ReplaceLineEndingsSimple().Split('\n'))
        {
            result.AddRange(WrapLine(result.Count > 0 ? tracker.ActiveCodes() + line : line, width));
            tracker.ProcessText(line);
        }
        return result;
    }

    internal static string ReplaceLineEndingsSimple(this string text) =>
        text.Contains('\r') ? text.Replace("\r\n", "\n").Replace('\r', '\n') : text;

    private static List<string> WrapLine(string line, int width)
    {
        if (line.Length == 0) return [""];
        if (VisibleWidth(line) <= width) return [line];

        var wrapped = new List<string>();
        var tracker = new AnsiStyleTracker();
        var current = "";
        var currentWidth = 0;
        foreach (var token in Tokenize(line))
        {
            var tokenWidth = VisibleWidth(token);
            var isSpace = IsWhitespaceToken(token);
            if (tokenWidth > width && !isSpace)
            {
                if (current.Length > 0) wrapped.Add(current.TrimEnd() + tracker.LineEndReset());
                BreakWord(token, width, tracker, wrapped);
                current = wrapped[^1];
                wrapped.RemoveAt(wrapped.Count - 1);
                currentWidth = VisibleWidth(current);
                continue;
            }

            var total = currentWidth + tokenWidth;
            if (total > width && currentWidth > 0)
            {
                var finished = current.TrimEnd();
                if (isSpace)
                {
                    // The dropped space may carry codes that close a style. Keep them so that the style ends on this line.
                    finished += SequencesOf(token);
                    tracker.ProcessText(token);
                }
                wrapped.Add(finished + tracker.LineEndReset());
                current = tracker.ActiveCodes();
                currentWidth = 0;
                if (isSpace) continue;
                current += token;
                currentWidth = tokenWidth;
            }
            else if (isSpace && total > width && token.Contains('\x1b'))
            {
                current += SequencesOf(token);
            }
            else
            {
                current += token;
                currentWidth = total;
            }
            tracker.ProcessText(token);
        }
        if (current.Length > 0) wrapped.Add(current);
        for (var i = 0; i < wrapped.Count; i++) wrapped[i] = wrapped[i].TrimEnd();
        return wrapped.Count > 0 ? wrapped : [""];
    }

    private static bool IsWhitespaceToken(string token)
    {
        for (var i = 0; i < token.Length;)
        {
            var length = SequenceLength(token, i);
            if (length > 0) i += length;
            else if (IsWhitespace(token[i])) i++;
            else return false;
        }
        return true;
    }

    /// <summary>JavaScript's definition of white space, which is also what Markdown and terminal text need: U+0085 is not included.</summary>
    internal static bool IsWhitespace(char c) => c == '\ufeff' || c != '\u0085' && char.IsWhiteSpace(c);

    /// <summary>Splits a line into words, single CJK graphemes and runs of spaces. Escape sequences stay with the text after them.</summary>
    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var pending = "";
        var currentIsSpace = false;
        void Flush()
        {
            if (current.Length == 0) return;
            tokens.Add(current.ToString());
            current.Clear();
        }
        for (var i = 0; i < text.Length;)
        {
            var sequence = SequenceLength(text, i);
            if (sequence > 0)
            {
                pending += text.Substring(i, sequence);
                i += sequence;
                continue;
            }
            var end = NextSequence(text, i);
            while (i < end)
            {
                var length = Graphemes.NextLength(text.AsSpan(i, end - i));
                var segment = text.AsSpan(i, length);
                i += length;
                var isSpace = segment is " ";
                if (!isSpace && IsCjkBreak(segment))
                {
                    Flush();
                    tokens.Add(pending + segment.ToString());
                    pending = "";
                    continue;
                }
                if (isSpace != currentIsSpace) Flush();
                currentIsSpace = isSpace;
                if (pending.Length > 0) { current.Append(pending); pending = ""; }
                current.Append(segment);
            }
        }
        if (pending.Length > 0)
        {
            if (current.Length > 0 || tokens.Count == 0) current.Append(pending);
            else tokens[^1] += pending;
        }
        Flush();
        return tokens;
    }

    /// <summary>Adds the pieces of a word that is wider than the line. The last piece stays open: the caller continues it.</summary>
    private static void BreakWord(string word, int width, AnsiStyleTracker tracker, List<string> lines)
    {
        var current = new StringBuilder(tracker.ActiveCodes());
        var currentWidth = 0;
        for (var i = 0; i < word.Length;)
        {
            var sequence = SequenceLength(word, i);
            if (sequence > 0)
            {
                current.Append(word, i, sequence);
                tracker.Process(word.AsSpan(i, sequence));
                i += sequence;
                continue;
            }
            var end = NextSequence(word, i);
            while (i < end)
            {
                var length = Graphemes.NextLength(word.AsSpan(i, end - i));
                var cells = Graphemes.Width(word.AsSpan(i, length));
                if (currentWidth + cells > width)
                {
                    lines.Add(current.Append(tracker.LineEndReset()).ToString());
                    current.Clear().Append(tracker.ActiveCodes());
                    currentWidth = 0;
                }
                current.Append(word, i, length);
                currentWidth += cells;
                i += length;
            }
        }
        lines.Add(current.ToString());
    }

    /// <summary>Cuts text to <paramref name="maxWidth"/> cells with an ellipsis, and optionally pads it to exactly that width.</summary>
    public static string Truncate(string text, int maxWidth, string ellipsis = "...", bool pad = false)
    {
        if (maxWidth <= 0) return "";
        if (text.Length == 0) return pad ? new string(' ', maxWidth) : "";
        var ellipsisWidth = VisibleWidth(ellipsis);
        if (ellipsisWidth >= maxWidth)
        {
            var textWidth = VisibleWidth(text);
            if (textWidth <= maxWidth) return pad ? text + new string(' ', maxWidth - textWidth) : text;
            var (clipped, clippedWidth, _) = Prefix(ellipsis, maxWidth, maxWidth);
            if (clippedWidth == 0) return pad ? new string(' ', maxWidth) : "";
            return Finish("", 0, clipped, clippedWidth);
        }
        var (kept, keptWidth, total) = Prefix(text, maxWidth - ellipsisWidth, maxWidth);
        if (total <= maxWidth) return pad ? text + new string(' ', maxWidth - total) : text;
        return Finish(kept, keptWidth, ellipsis, ellipsisWidth);

        string Finish(string prefix, int prefixWidth, string suffix, int suffixWidth)
        {
            var close = "";
            if (prefix.Contains("\x1b]8;"))
            {
                var tracker = new AnsiStyleTracker();
                tracker.ProcessText(prefix);
                close = tracker.HyperlinkClose;
            }
            var result = $"{prefix}{close}\x1b[0m{(suffix.Length > 0 ? suffix + "\x1b[0m" : "")}";
            return pad ? result + new string(' ', Math.Max(0, maxWidth - prefixWidth - suffixWidth)) : result;
        }
    }

    /// <summary>The longest prefix of at most <paramref name="target"/> cells. Measures on until <paramref name="limit"/> is exceeded.</summary>
    private static (string Text, int Width, int Measured) Prefix(string text, int target, int limit)
    {
        if (IsPrintableAscii(text)) return (text.Length <= target ? text : text[..target], Math.Min(text.Length, target), text.Length);
        var result = new StringBuilder();
        var pending = "";
        int kept = 0, measured = 0;
        var open = true;
        for (var i = 0; i < text.Length;)
        {
            var sequence = SequenceLength(text, i);
            if (sequence > 0)
            {
                if (open) pending += text.Substring(i, sequence);
                i += sequence;
                continue;
            }
            var end = NextSequence(text, i);
            while (i < end)
            {
                var length = Graphemes.NextLength(text.AsSpan(i, end - i));
                var width = Graphemes.Width(text.AsSpan(i, length));
                if (open && kept + width <= target)
                {
                    result.Append(pending).Append(text, i, length);
                    pending = "";
                    kept += width;
                }
                else open = false;
                measured += width;
                if (measured > limit) return (result.ToString(), kept, measured);
                i += length;
            }
        }
        return (result.ToString(), kept, measured);
    }

    /// <summary>Cuts a range of visible columns out of a line and keeps the styles that apply to it.</summary>
    /// <param name="strict">Leaves out a wide character that would reach past the end of the range.</param>
    public static string Slice(string line, int start, int length, bool strict = false) => SliceWithWidth(line, start, length, strict).Text;

    /// <summary>Like <see cref="Slice"/>, with the width of the result.</summary>
    public static (string Text, int Width) SliceWithWidth(string line, int start, int length, bool strict = false)
    {
        if (length <= 0) return ("", 0);
        var end = start + length;
        var result = new StringBuilder();
        var pending = "";
        int width = 0, column = 0;
        for (var i = 0; i < line.Length;)
        {
            var sequence = SequenceLength(line, i);
            if (sequence > 0)
            {
                // APC sequences are cursor markers: they belong to one position and do not carry over into the range.
                if (column >= start && column < end)
                {
                    result.Append(pending).Append(line, i, sequence);
                    pending = "";
                }
                else if (column < start && line[i + 1] != '_') pending += line.Substring(i, sequence);
                i += sequence;
                continue;
            }
            var textEnd = NextSequence(line, i);
            var text = line.AsSpan(i, textEnd - i);
            if (IsPrintableAscii(text))
            {
                var from = Math.Max(0, start - column);
                var to = Math.Min(text.Length, end - column);
                if (to > from)
                {
                    result.Append(pending).Append(text[from..to]);
                    pending = "";
                    width += to - from;
                }
                column += text.Length;
            }
            else
            {
                while (!text.IsEmpty && column < end)
                {
                    var segment = text[..Graphemes.NextLength(text)];
                    var cells = Graphemes.Width(segment);
                    if (column >= start && (!strict || column + cells <= end))
                    {
                        result.Append(pending).Append(segment);
                        pending = "";
                        width += cells;
                    }
                    column += cells;
                    text = text[segment.Length..];
                }
            }
            i = textEnd;
            if (column >= end) break;
        }
        return (result.ToString(), width);
    }

    /// <summary>
    /// Cuts the parts of a line before and after an overlay in one pass. The part after it starts with the styles that were
    /// active there.
    /// </summary>
    internal static (string Before, int BeforeWidth, string After, int AfterWidth) ExtractSegments(
        string line, int beforeEnd, int afterStart, int afterLength, bool strictAfter = false)
    {
        StringBuilder before = new(), after = new();
        int beforeWidth = 0, afterWidth = 0, column = 0;
        var pending = "";
        var afterStarted = false;
        var afterEnd = afterStart + afterLength;
        var stop = afterLength <= 0 ? beforeEnd : afterEnd;
        var tracker = new AnsiStyleTracker();
        for (var i = 0; i < line.Length;)
        {
            var sequence = SequenceLength(line, i);
            if (sequence > 0)
            {
                var code = line.AsSpan(i, sequence);
                tracker.Process(code);
                if (column < beforeEnd) pending += code.ToString();
                else if (column >= afterStart && column < afterEnd && (afterStarted || code[1] == '_')) after.Append(code);
                i += sequence;
                continue;
            }
            var end = NextSequence(line, i);
            while (i < end)
            {
                var length = Graphemes.NextLength(line.AsSpan(i, end - i));
                var cells = Graphemes.Width(line.AsSpan(i, length));
                if (column < beforeEnd && column + cells <= beforeEnd)
                {
                    before.Append(pending).Append(line, i, length);
                    pending = "";
                    beforeWidth += cells;
                }
                else if (column >= afterStart && column < afterEnd && (!strictAfter || column + cells <= afterEnd))
                {
                    if (!afterStarted) after.Append(tracker.ActiveCodes());
                    afterStarted = true;
                    after.Append(line, i, length);
                    afterWidth += cells;
                }
                column += cells;
                i += length;
                if (column >= stop) return (before.ToString(), beforeWidth, after.ToString(), afterWidth);
            }
        }
        return (before.ToString(), beforeWidth, after.ToString(), afterWidth);
    }
}
