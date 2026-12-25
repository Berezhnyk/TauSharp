using System.Text.RegularExpressions;

namespace TauSharp.Tui.Diagrams;

/// <summary>Splits source into statements, and reads the parts that several kinds of diagrams share.</summary>
internal static partial class Statements
{
    [GeneratedRegex("\"([^\"]+)\"")]
    private static partial Regex Quoted { get; }

    private static string[] Lines(string source)
    {
        var lines = source.Split('\n');
        for (var i = 0; i < lines.Length; i++) if (lines[i].EndsWith('\r')) lines[i] = lines[i][..^1];
        return lines;
    }

    /// <summary>The lines after the frontmatter. All lines belong to it while its end is missing.</summary>
    public static ReadOnlySpan<string> BodyLines(string source)
    {
        var lines = Lines(source);
        return lines.AsSpan(Math.Min(lines.Length, FrontmatterEnd(lines)));
    }

    private static int FrontmatterEnd(string[] lines)
    {
        var start = Array.FindIndex(lines, line => !string.IsNullOrWhiteSpace(line));
        if (start < 0 || lines[start].Trim() != "---") return 0;
        var end = Array.FindIndex(lines, start + 1, line => line.Trim() == "---");
        return end < 0 ? lines.Length : end + 1;
    }

    /// <summary>The <c>title</c> in the frontmatter. Other keys configure Mermaid's own renderer.</summary>
    public static string? FrontmatterTitle(string source)
    {
        var lines = Lines(source);
        foreach (var line in lines.AsSpan(0, FrontmatterEnd(lines)))
        {
            // An indented title belongs to another key.
            if (SplitOnce(line, ":") is not var (key, value) || key.TrimEnd() != "title") continue;
            value = value.Trim();
            if (value.Length > 1 && value[0] is '"' or '\'' && value[^1] == value[0]) value = value[1..^1].Trim();
            return NullIfEmpty(value);
        }
        return null;
    }

    /// <summary>All statements, split at line ends and semicolons, without comments.</summary>
    public static List<string> Of(string source)
    {
        var statements = new List<string>();
        foreach (var line in BodyLines(source)) Split(line, statements);
        return statements;
    }

    public static string HeaderOf(string source)
    {
        var statements = new List<string>();
        foreach (var line in BodyLines(source))
        {
            Split(line, statements);
            if (statements.Count > 0) return statements[0];
        }
        return "";
    }

    private static void Split(string line, List<string> statements)
    {
        var start = 0;
        var inQuotes = false;
        var i = 0;
        for (; i < line.Length; i++)
        {
            if (line[i] == '"') inQuotes = !inQuotes;
            else if (inQuotes) continue;
            else if (line[i] == ';')
            {
                Add(line[start..i]);
                start = i + 1;
            }
            else if (line[i] == '%' && i + 1 < line.Length && line[i + 1] == '%') break;
        }
        Add(line[start..i]);

        void Add(string statement)
        {
            statement = statement.Trim();
            if (statement != "") statements.Add(statement);
        }
    }

    /// <summary>Marks the characters in double quotes, quotes included.</summary>
    public static bool[] QuoteMask(string text)
    {
        var mask = new bool[text.Length];
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            mask[i] = inQuotes || text[i] == '"';
            if (text[i] == '"') inQuotes = !inQuotes;
        }
        return mask;
    }

    /// <summary>Splits at commas outside of quotes and parentheses, without empty parts.</summary>
    public static List<string> SplitAtCommas(string text)
    {
        var parts = new List<string>();
        var start = 0;
        var depth = 0;
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"') inQuotes = !inQuotes;
            else if (inQuotes) continue;
            else if (c == '(') depth++;
            else if (c == ')' && depth > 0) depth--;
            else if (c == ',' && depth == 0)
            {
                if (i > start) parts.Add(text[start..i]);
                start = i + 1;
            }
        }
        if (start < text.Length) parts.Add(text[start..]);
        return parts;
    }

    /// <summary>Splits at the first colon that is not part of a class tag (<c>:::</c>).</summary>
    public static (string Head, string Tail)? SplitAtColon(string text)
    {
        for (var i = text.IndexOf(':'); i >= 0; i = text.IndexOf(':', i))
        {
            var end = i;
            while (end < text.Length && text[end] == ':') end++;
            if (end - i < 3) return (text[..i], text[(i + 1)..]);
            i = end;
            if (i >= text.Length) break;
        }
        return null;
    }

    /// <summary>Takes the class tags from an identifier: <c>A:::hot</c>.</summary>
    public static (string Id, string[] Classes) TakeTags(string token)
    {
        var parts = token.Split(":::");
        return parts.Length == 1 || parts[0] == "" ? (token, []) : (parts[0], [.. parts.Skip(1).Where(part => part != "")]);
    }

    /// <summary>Reads <c>A,B name</c>, what follows a <c>class</c> keyword.</summary>
    public static (string[] Ids, string[] Classes)? ClassAssignment(string text)
    {
        text = text.Trim();
        var space = LastWhiteSpace(text);
        return space < 0 ? null : (Names(text[..space]), Names(text[space..]));

        static int LastWhiteSpace(string text)
        {
            var i = text.Length - 1;
            while (i >= 0 && !char.IsWhiteSpace(text[i])) i--;
            return i;
        }
    }

    private static string[] Names(string text) => text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Reads <c>A "url"</c> or <c>A href "url"</c>. The quoted text after <c>call</c> is a tooltip.</summary>
    public static (string Id, string Url)? Href(string text)
    {
        var words = Words(text);
        if (words.Length == 0 || words is [_, "call" or "callback", ..]) return null;
        var url = Quoted.Match(text);
        return url.Success ? (words[0], url.Groups[1].Value) : null;
    }

    /// <summary>Reads <c>name,other key:value,key:value</c>, what follows <c>classDef</c>.</summary>
    public static void AddClassDefinition(string text, Dictionary<string, IReadOnlyDictionary<string, string>> definitions)
    {
        text = text.Trim();
        var space = FirstWord(text).Length;
        if (space == text.Length) return;
        var properties = new Dictionary<string, string>();
        foreach (var pair in SplitAtCommas(text[space..].Trim()))
        {
            if (SplitOnce(pair, ":") is not var (key, value)) continue;
            key = key.Trim();
            value = value.Trim();
            if (key != "" && value != "") properties[key] = value;
        }
        foreach (var name in Names(text[..space])) definitions[name] = properties;
    }

    public static string[] Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The first word of a text without leading spaces.</summary>
    public static string FirstWord(string text)
    {
        var end = 0;
        while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        return text[..end];
    }

    public static bool HasWhiteSpace(string text) => text.Any(char.IsWhiteSpace);

    public static (string Head, string Tail)? SplitOnce(string text, string separator)
    {
        var index = text.IndexOf(separator, StringComparison.Ordinal);
        return index < 0 ? null : (text[..index], text[(index + separator.Length)..]);
    }

    public static string? NullIfEmpty(string text) => text == "" ? null : text;

    public static string Unreadable(string statement) => $"dropped, unreadable statement: \"{statement}\"";
}
