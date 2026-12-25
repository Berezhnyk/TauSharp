using System.Diagnostics;

namespace TauSharp.Desktop.Hosting;

/// <summary>Finds files for @ mentions. In a git repository it lists what git knows, so that ignored folders stay out.</summary>
public static class FileIndex
{
    private const int MaxFiles = 50_000;
    private static readonly Lock Gate = new();
    private static (string Root, long At, IReadOnlyList<string> Files) _cache = ("", 0, []);

    public static IReadOnlyList<string> Search(string root, string query, int max)
    {
        IReadOnlyList<string> files;
        lock (Gate)
        {
            if (_cache.Root != root || Stopwatch.GetElapsedTime(_cache.At) > TimeSpan.FromSeconds(15)) _cache = (root, Stopwatch.GetTimestamp(), FromGit(root) ?? FromDisk(root));
            files = _cache.Files;
        }
        return [.. files.Select(f => (File: f, Score: Score(f, query))).Where(f => f.Score > 0).OrderByDescending(f => f.Score).ThenBy(f => f.File.Length).Take(max).Select(f => f.File)];
    }

    /// <summary>File name matches come first, then path matches, then letters in order.</summary>
    internal static int Score(string path, string query)
    {
        if (query.Length == 0) return 1;
        query = query.Replace('\\', '/');
        var name = path[(path.LastIndexOf('/') + 1)..];
        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 5;
        if (name.Contains(query, StringComparison.OrdinalIgnoreCase)) return 4;
        if (path.Contains(query, StringComparison.OrdinalIgnoreCase)) return 3;
        var q = 0;
        foreach (var c in path) if (q < query.Length && char.ToLowerInvariant(c) == char.ToLowerInvariant(query[q])) q++;
        return q == query.Length ? 2 : 0;
    }

    private static IReadOnlyList<string>? FromGit(string root)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("git", ["ls-files", "-z", "--cached", "--others", "--exclude-standard"]) { WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true });
            if (p is null) return null;
            p.ErrorDataReceived += (_, _) => { };
            p.BeginErrorReadLine();
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 ? output.Split('\0', StringSplitOptions.RemoveEmptyEntries) : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { return null; }
    }

    private static List<string> FromDisk(string root) =>
        [.. new DirectoryInfo(root).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 8, IgnoreInaccessible = true })
            .Where(f => !f.FullName.Contains("node_modules")).Take(MaxFiles).Select(f => Path.GetRelativePath(root, f.FullName).Replace('\\', '/'))];
}
