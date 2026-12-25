using System.Text;
using System.Text.RegularExpressions;

namespace TauSharp.CodingAgent;

/// <summary>Glob patterns with gitignore semantics: <c>*</c>, <c>**</c>, <c>?</c>, <c>[...]</c> and <c>{a,b}</c>.</summary>
public sealed class Glob
{
    readonly Regex _rx;
    readonly bool _nameOnly;

    /// <param name="ignoreCase">Null matches case-insensitively when the pattern has no upper-case letter.</param>
    public Glob(string pattern, bool? ignoreCase = null)
    {
        if (OperatingSystem.IsWindows()) pattern = pattern.Replace('\\', '/');
        while (pattern.StartsWith("./")) pattern = pattern[2..];
        _nameOnly = !pattern.Contains('/');
        _rx = new("^" + ToRegex(pattern.TrimStart('/')) + "$", RegexOptions.CultureInvariant | (ignoreCase ?? pattern == pattern.ToLowerInvariant() ? RegexOptions.IgnoreCase : 0));
    }

    /// <summary>A pattern without a slash matches the file name at any depth.</summary>
    public bool IsMatch(string relativePath) => _rx.IsMatch(_nameOnly ? relativePath[(relativePath.LastIndexOf('/') + 1)..] : relativePath);

    public static string ToRegex(string g)
    {
        var sb = new StringBuilder(); var brace = 0;
        for (var i = 0; i < g.Length; i++)
        {
            var c = g[i];
            switch (c)
            {
                case '*' when i + 1 < g.Length && g[i + 1] == '*':
                    i++;
                    if (i + 1 < g.Length && g[i + 1] == '/') { i++; sb.Append("(?:[^/]+/)*"); } else sb.Append(".*");
                    break;
                case '*': sb.Append("[^/]*"); break;
                case '?': sb.Append("[^/]"); break;
                case '[' when g.IndexOf(']', Math.Min(i + 2, g.Length)) is > 0 and var end:
                    var set = g[(i + 1)..end]; if (set.StartsWith('!')) set = "^" + set[1..];
                    sb.Append('[').Append(set.Replace("\\", "\\\\").Replace("[", "\\[")).Append(']'); i = end; break;
                case '{' when g.IndexOf('}', i) > 0: brace++; sb.Append("(?:"); break;
                case '}' when brace > 0: brace--; sb.Append(')'); break;
                case ',' when brace > 0: sb.Append('|'); break;
                case '\\' when i + 1 < g.Length: sb.Append(Regex.Escape(g[++i].ToString())); break;
                default: sb.Append(Regex.Escape(c.ToString())); break;
            }
        }
        while (brace-- > 0) sb.Append(')');
        return sb.ToString();
    }
}

/// <summary>Walks a directory tree and skips what <c>.gitignore</c>, <c>.ignore</c> and git's exclude file ignore, plus <c>.git</c>.</summary>
public static class FileWalker
{
    sealed record Rule(Regex Rx, bool Negate, bool DirOnly);
    sealed record Level(string Dir, List<Rule> Rules);

    static List<Rule> Parse(string file)
    {
        var rules = new List<Rule>();
        try
        {
            if (!File.Exists(file)) return rules;
            foreach (var raw in File.ReadLines(file))
            {
                var l = raw.TrimEnd('\r'); l = l.EndsWith("\\ ") ? l : l.TrimEnd(' ', '\t');
                if (l.Length == 0 || l[0] == '#') continue;
                var neg = l[0] == '!'; if (neg) l = l[1..];
                var dir = l.EndsWith('/'); if (dir) l = l.TrimEnd('/');
                if (l.Length == 0) continue;
                var anchored = l.Contains('/');
                try { rules.Add(new(new("^" + (anchored ? "" : "(?:.*/)?") + Glob.ToRegex(l.TrimStart('/')) + "$", RegexOptions.CultureInvariant), neg, dir)); } catch (ArgumentException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return rules;
    }

    static bool Ignored(List<Level> levels, string full, bool dir)
    {
        for (var i = levels.Count - 1; i >= 0; i--)
        {
            var rel = Path.GetRelativePath(levels[i].Dir, full).Replace('\\', '/');
            for (var j = levels[i].Rules.Count - 1; j >= 0; j--)
                if (levels[i].Rules[j] is var r && (dir || !r.DirOnly) && r.Rx.IsMatch(rel)) return !r.Negate;
        }
        return false;
    }

    static List<Rule> RulesOf(string dir) => [.. Parse(Path.Combine(dir, ".gitignore")), .. Parse(Path.Combine(dir, ".ignore"))];

    /// <summary>Yields entries in name order as paths relative to <paramref name="root"/> with forward slashes; directories end with a slash.</summary>
    public static IEnumerable<string> Walk(string root, bool directories, CancellationToken ct, Func<string, bool>? skipDir = null)
    {
        root = Path.GetFullPath(root);
        var levels = new List<Level>();
        // Rules of parent directories apply up to the repository root.
        var parents = new List<string>(); var inRepo = false;
        for (var d = root; d is not null; d = Path.GetDirectoryName(d)) { parents.Add(d); if (Path.Exists(Path.Combine(d, ".git"))) { inRepo = true; break; } }
        if (inRepo)
        {
            parents.Reverse();
            levels.Add(new(parents[0], Parse(Path.Combine(parents[0], ".git", "info", "exclude"))));
            foreach (var p in parents.SkipLast(1)) levels.Add(new(p, RulesOf(p)));
        }
        return Visit(root, "", levels);

        IEnumerable<string> Visit(string dir, string rel, List<Level> up)
        {
            ct.ThrowIfCancellationRequested();
            List<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal).ToList(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { yield break; }
            var rules = RulesOf(dir);
            // A nested repository has its own rules only.
            var here = rel.Length > 0 && Path.Exists(Path.Combine(dir, ".git")) ? [new Level(dir, rules)] : rules.Count > 0 ? [.. up, new Level(dir, rules)] : up;
            foreach (var e in entries)
            {
                var isLink = e.LinkTarget is not null;
                var isDir = e is DirectoryInfo;
                if (e.Name == ".git" || Ignored(here, e.FullName, isDir && !isLink)) continue;
                var path = rel + e.Name;
                if (!isDir) { yield return path; continue; }
                if (skipDir?.Invoke(path) == true) continue;
                if (directories) yield return path + "/";
                if (isLink) continue;
                foreach (var c in Visit(e.FullName, path + "/", here)) yield return c;
            }
        }
    }
}
