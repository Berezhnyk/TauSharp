using System.Text;
using System.Text.RegularExpressions;

namespace TauSharp.Projects;

public static partial class Text
{
    public static string OneLine(string s, int max)
    {
        s = Whitespace().Replace(s, " ").Trim();
        return Cut(s, max);
    }

    /// <summary>Shortens text without splitting a surrogate pair.</summary>
    public static string Cut(string s, int max)
    {
        if (s.Length <= max) return s;
        var end = max - 1;
        if (char.IsHighSurrogate(s[end - 1])) end--;
        return s[..end] + "…";
    }

    public static string Slug(string s, string fallback)
    {
        var sb = new StringBuilder();
        foreach (var c in s.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
            if (sb.Length >= 40) break;
        }
        var slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? fallback : slug;
    }

    public static bool IsInside(string parent, string path)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(parent), Path.GetFullPath(path));
        return relative == "." || (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar) && !Path.IsPathRooted(relative));
    }

    /// <summary>
    /// Wraps text in a tag that tells the model who wrote it. A closing or opening tag of the same
    /// kind inside the text is defused, so the text cannot pose as another author.
    /// </summary>
    public static string Envelope(string tag, string text, params (string Name, string? Value)[] attributes)
    {
        var sb = new StringBuilder("<").Append(tag);
        foreach (var (name, value) in attributes)
            if (value is not null) sb.Append(' ').Append(name).Append("=\"").Append(Attribute(value)).Append('"');
        return sb.Append(">\n").Append(EnvelopeTags().Replace(text, "&lt;$1$2")).Append("\n</").Append(tag).Append('>').ToString();
    }

    private static string Attribute(string v) =>
        OneLine(v, 200).Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;");

    [GeneratedRegex(@"\s+")] private static partial Regex Whitespace();
    [GeneratedRegex(@"<\s*(/?)\s*(project_event|person|message|project_instructions|project_memory|task|quoted_person)\b", RegexOptions.IgnoreCase)]
    private static partial Regex EnvelopeTags();
}
