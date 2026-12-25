using System.Text;

namespace TauSharp.Extensions.BuiltIn.Discovery;

/// <summary>How code mode names tools: the identifiers scripts use, and how the names scripts write match tool names.</summary>
static class Names
{
    static bool Start(char c) => char.IsAsciiLetter(c) || c is '_' or '$';
    static bool Part(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '$';

    public static bool IsIdentifier(string name) => name.Length > 0 && Start(name[0]) && name.All(Part);

    /// <summary>The identifier a script uses for a tool: characters that are not valid in one become <c>_</c>.</summary>
    public static string ToIdentifier(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var rune in name.EnumerateRunes())
        {
            var c = rune.IsAscii ? (char)rune.Value : '\0';
            sb.Append(sb.Length == 0 ? Start(c) ? c : '_' : Part(c) ? c : '_');
        }
        return sb.Length == 0 ? "_" : sb.ToString();
    }

    /// <summary>A name as code mode compares names: lowercase, without punctuation. The prelude compares members the same way.</summary>
    public static string Comparable(string name) => string.Concat(name.ToLowerInvariant().Where(char.IsAsciiLetterOrDigit));

    /// <summary>The tool of that exact name, else the only one that equals it as a <see cref="Comparable"/> name.</summary>
    public static T? FindNamed<T>(IReadOnlyList<T> tools, Func<T, string> nameOf, string name) where T : class
    {
        if (tools.FirstOrDefault(t => nameOf(t) == name) is { } exact) return exact;
        var wanted = Comparable(name);
        var close = tools.Where(t => Comparable(nameOf(t)) == wanted).Take(2).ToList();
        return close.Count == 1 ? close[0] : null;
    }

    /// <summary>The longest of <paramref name="namespaces"/> that <paramref name="name"/> starts with, followed by <c>__</c>.</summary>
    public static string? PendingNamespaceOf(string name, IEnumerable<string> namespaces) =>
        namespaces.Where(n => name.StartsWith(n + "__", StringComparison.Ordinal)).MaxBy(n => n.Length);
}
