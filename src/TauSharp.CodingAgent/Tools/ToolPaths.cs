using System.Collections.Concurrent;
using System.Text;

namespace TauSharp.CodingAgent;

/// <summary>Resolves paths that a model writes, including spellings it tends to get wrong.</summary>
public static class ToolPaths
{
    public static string Resolve(string path, string cwd)
    {
        if (path.StartsWith('@') && path.Length > 1) path = path[1..];
        // Git Bash paths such as /c/Users mean C:\Users on Windows.
        if (OperatingSystem.IsWindows() && path.Length >= 2 && path[0] == '/' && char.IsAsciiLetter(path[1]) && (path.Length == 2 || path[2] == '/')) path = char.ToUpperInvariant(path[1]) + ":\\" + path[Math.Min(3, path.Length)..];
        return AppPaths.Expand(path, cwd);
    }

    static string Spaces(string s) => string.Concat(s.Select(c => c is '\u00A0' or (>= '\u2002' and <= '\u200A') or '\u202F' or '\u205F' or '\u3000' ? ' ' : c));

    /// <summary>The existing file or directory that <paramref name="path"/> means, or the plain resolved path when none exists.</summary>
    public static string ResolveExisting(string path, string cwd)
    {
        var p = Resolve(path, cwd);
        if (Path.Exists(p)) return p;
        // macOS screenshots use a narrow no-break space before AM/PM and decomposed characters.
        foreach (var v in new[] { Spaces(p), System.Text.RegularExpressions.Regex.Replace(p, " (AM|PM)\\.", "\u202F$1."), p.Normalize(NormalizationForm.FormD), p.Normalize(NormalizationForm.FormC), p.Replace('\'', '\u2019') })
            if (v != p && Path.Exists(v)) return v;
        return p;
    }

    static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

    /// <summary>Runs changes to one file one after the other, so parallel tool calls do not lose edits.</summary>
    public static async Task<T> MutateAsync<T>(string file, Func<Task<T>> action, CancellationToken ct)
    {
        try { if (new FileInfo(file).ResolveLinkTarget(true) is { } t) file = t.FullName; } catch (IOException) { }
        var gate = Gates.GetOrAdd(file, _ => new(1));
        await gate.WaitAsync(ct);
        try { return await action(); } finally { gate.Release(); }
    }
}
