using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TauSharp.Tui.Diagrams;

/// <summary>Cleans, measures, wraps and shortens the texts of a diagram.</summary>
internal static partial class Labels
{
    /// <summary>Labels of nodes wrap to this many cells...</summary>
    public const int WrapWidth = 24;
    /// <summary>...and this many lines.</summary>
    public const int MaxLines = 4;
    /// <summary>Labels of edges are cut to this many cells.</summary>
    public const int MaxEdgeLabel = 28;

    private const int LongestEntity = 10;
    private static readonly SearchValues<char> BreakAfter = SearchValues.Create("_-./");

    // Tags that only format text. Others, such as the one in List<String>, are left alone.
    private static readonly HashSet<string> FormatTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "b", "strong", "i", "em", "u", "s", "strike", "del", "ins", "mark", "small", "big", "sub", "sup", "code", "kbd",
        "samp", "var", "tt", "span", "font", "q", "abbr", "cite", "pre",
    };

    // They take no cell when printed, and an escape character could smuggle sequences into the terminal.
    [GeneratedRegex(@"[\0-\x08\x0b\x0c\x0e-\x1f\x7f-\x9f]")]
    private static partial Regex Controls { get; }

    [GeneratedRegex("</?((?>[0-9A-Za-z]+))(?>[^<>]*)>")]
    private static partial Regex Tag { get; }

    public static string StripControls(string text) => Controls.Replace(text, "");

    /// <summary>Cells of one grapheme cluster. A tab is drawn as one space.</summary>
    private static int ClusterWidth(string cluster) => cluster == "\t" ? 1 : Graphemes.Width(cluster);

    public static IEnumerable<(string Cluster, int Width)> Measure(string text) =>
        Graphemes.Enumerate(text).Select(cluster => (cluster, ClusterWidth(cluster)));

    public static int Width(string text)
    {
        var width = 0;
        foreach (var cluster in Graphemes.Enumerate(text)) width += ClusterWidth(cluster);
        return width;
    }

    /// <summary>UTF-16 units of the identifier character at <paramref name="index"/>, or 0 when there is none.</summary>
    public static int IdentifierLength(string text, int index)
    {
        if (index < 0 || index >= text.Length) return 0;
        if (char.IsAscii(text[index])) return char.IsAsciiLetterOrDigit(text[index]) || text[index] == '_' ? 1 : 0;
        if (!Rune.TryGetRuneAt(text, index, out var rune)) return 0;
        return Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune)
            is UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
            ? rune.Utf16SequenceLength
            : 0;
    }

    /// <summary>Whether an identifier character ends right before <paramref name="index"/>.</summary>
    public static bool IdentifierEndsAt(string text, int index) =>
        index > 0 && IdentifierLength(text, index > 1 && char.IsLowSurrogate(text[index - 1]) ? index - 2 : index - 1) > 0;

    /// <summary>Decodes HTML entities in one pass, so <c>&amp;amp;lt;</c> becomes <c>&amp;lt;</c>.</summary>
    public static string DecodeEntities(string text)
    {
        if (!text.Contains('&')) return text;
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '&')
            {
                var length = text.AsSpan(i + 1, Math.Min(LongestEntity, text.Length - i - 1)).IndexOf(';');
                if (length >= 0 && DecodeEntity(text.AsSpan(i + 1, length)) is { } decoded)
                {
                    result.Append(decoded);
                    i += length + 1;
                    continue;
                }
            }
            result.Append(text[i]);
        }
        return result.ToString();
    }

    private static string? DecodeEntity(ReadOnlySpan<char> entity)
    {
        switch (entity)
        {
            case "lt": return "<";
            case "gt": return ">";
            case "amp": return "&";
            case "quot": return "\"";
            case "apos": return "'";
        }
        if (entity is not ['#', .. var digits]) return null;
        var isHex = digits is ['x' or 'X', ..];
        if (!int.TryParse(isHex ? digits[1..] : digits, isHex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out var code)) return null;
        return Rune.IsValid(code) && !char.IsControl((char)Math.Min(code, char.MaxValue)) ? new Rune(code).ToString() : null;
    }

    private static string StripMarkdown(string text)
    {
        text = text.Replace("`", "").Replace("**", "").Replace("__", "");
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            // Inside a word they are part of a name.
            if (text[i] is '*' or '_' && !(IsWordEnd(text, i) && IsWordStart(text, i + 1))) continue;
            result.Append(text[i]);
        }
        return result.ToString().Trim();

        static bool IsWordStart(string text, int index) => IdentifierLength(text, index) > 0 && text[index] != '_';
        static bool IsWordEnd(string text, int index) => IdentifierEndsAt(text, index) && text[index - 1] != '_';
    }

    private static string StripTags(string text) => !text.Contains('<') ? text : Tag.Replace(text, match =>
        match.Groups[1].ValueSpan.Equals("br", StringComparison.OrdinalIgnoreCase) ? " " : FormatTags.Contains(match.Groups[1].Value) ? "" : match.Value);

    private static string? Unwrap(string text, char quote) => text.Length > 1 && text[0] == quote && text[^1] == quote ? text[1..^1] : null;

    /// <summary>Removes markup and quotes from a label. Entities are decoded last: an escaped tag is text.</summary>
    public static string Clean(string raw)
    {
        var text = StripTags(raw.Trim()).Trim();
        text = (Unwrap(text, '"') ?? Unwrap(text, '\'') ?? text).Trim();
        return DecodeEntities(Unwrap(text, '`') is { } markdown ? StripMarkdown(markdown.Trim()) : text);
    }

    /// <summary>Mermaid writes generic types as <c>List~T~</c>.</summary>
    public static string ShowGenerics(string text)
    {
        if (!text.Contains('~')) return text;
        var isOpen = false;
        return string.Concat(text.Select(c => c != '~' ? c : (isOpen = !isOpen) ? '<' : '>'));
    }

    /// <summary>Wraps a label. Long words break after <c>_-./</c> where possible; what is too much is cut.</summary>
    public static List<string> Wrap(string label, int width, int maxLines)
    {
        var lines = new List<string>();
        var current = "";
        var currentWidth = 0;
        foreach (var word in label.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var wordWidth = Width(word);
            if (current != "" && wordWidth <= width && currentWidth + 1 + wordWidth <= width)
            {
                current += " " + word;
                currentWidth += 1 + wordWidth;
                continue;
            }
            if (current != "") lines.Add(current);
            current = word;
            currentWidth = wordWidth;
            if (wordWidth <= width) continue;

            current = "";
            currentWidth = 0;
            foreach (var (cluster, clusterWidth) in Measure(word))
            {
                if (currentWidth + clusterWidth > width && current != "")
                {
                    var end = current.AsSpan().LastIndexOfAny(BreakAfter) + 1;
                    if (end == 0) end = current.Length;
                    lines.Add(current[..end]);
                    current = current[end..];
                    currentWidth = Width(current);
                }
                current += cluster;
                currentWidth += clusterWidth;
            }
        }
        if (current != "" || lines.Count == 0) lines.Add(current);

        if (lines.Count > maxLines)
        {
            lines.RemoveRange(maxLines, lines.Count - maxLines);
            lines[^1] = Cut(lines[^1], Math.Max(1, width - 1));
        }
        return lines;
    }

    /// <summary>Shortens a label to a width, with an ellipsis.</summary>
    public static string Fit(string label, int width) => Width(label) <= width ? label : Cut(label, width - 1);

    private static string Cut(string text, int width)
    {
        var length = 0;
        var used = 0;
        foreach (var (cluster, clusterWidth) in Measure(text))
        {
            if (used + clusterWidth > width) break;
            length += cluster.Length;
            used += clusterWidth;
        }
        return text[..length] + "…";
    }
}
