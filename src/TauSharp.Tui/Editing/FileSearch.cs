using System.Diagnostics;
using System.Text.RegularExpressions;

namespace TauSharp.Tui;

/// <param name="Root">The directory to search in.</param>
/// <param name="Query">A part of the file name. With a slash in it, a part of the path.</param>
/// <param name="MaxDepth">1 for the entries of the directory itself only.</param>
public sealed record FileSearchRequest(string Root, string Query, int MaxResults, int? MaxDepth = null);

/// <param name="Path">The path below the searched directory.</param>
public readonly record struct FoundFile(string Path, bool IsDirectory);

/// <summary>Searches files and directories by name.</summary>
public delegate Task<IReadOnlyList<FoundFile>> FileSearch(FileSearchRequest request, CancellationToken cancellationToken);

public static class FileSearches
{
    private const int MaxVisited = 50_000;

    /// <summary>
    /// Walks through the directories, the upper ones first. Skips <c>.git</c> and <c>node_modules</c>, but does not read <c>.gitignore</c>.
    /// </summary>
    public static Task<IReadOnlyList<FoundFile>> Walk(FileSearchRequest request, CancellationToken cancellationToken) => Task.Run<IReadOnlyList<FoundFile>>(() =>
    {
        var found = new List<FoundFile>();
        var byPath = request.Query.Contains('/');
        var visited = 0;
        var level = new List<string> { request.Root };
        for (var depth = 1; level.Count > 0 && depth <= (request.MaxDepth ?? int.MaxValue); depth++)
        {
            var next = new List<string>();
            foreach (var directory in level)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                    {
                        if (++visited > MaxVisited) return found;
                        var isDirectory = entry is DirectoryInfo;
                        if (isDirectory && entry.Name is ".git" or "node_modules") continue;
                        var path = Path.GetRelativePath(request.Root, entry.FullName);
                        if ((byPath ? path.Replace('\\', '/') : entry.Name).Contains(request.Query, StringComparison.OrdinalIgnoreCase))
                        {
                            found.Add(new(path, isDirectory));
                            if (found.Count >= request.MaxResults) return found;
                        }
                        if (isDirectory && entry.LinkTarget is null) next.Add(entry.FullName);
                    }
                }
                catch (IOException) { } // Gone or not readable
                catch (UnauthorizedAccessException) { }
            }
            level = next;
        }
        return found;
    }, cancellationToken);

    /// <summary>Searches with <c>fd</c>, which is fast and leaves out what <c>.gitignore</c> names.</summary>
    /// <param name="fdPath">The path of the program.</param>
    public static FileSearch WithFd(string fdPath) => async (request, cancellationToken) =>
    {
        var start = new ProcessStartInfo(fdPath) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in (string[])["--base-directory", request.Root, "--max-results", $"{request.MaxResults}", "--type", "f", "--type", "d", "--follow", "--hidden",
            "--exclude", ".git", "--exclude", ".git/*", "--exclude", ".git/**"]) start.ArgumentList.Add(argument);
        if (request.MaxDepth is { } depth) { start.ArgumentList.Add("--max-depth"); start.ArgumentList.Add($"{depth}"); }
        if (request.Query.Contains('/')) start.ArgumentList.Add("--full-path");
        if (request.Query.Length > 0) { start.ArgumentList.Add("--"); start.ArgumentList.Add(ToPattern(request.Query)); }

        using var process = Process.Start(start) ?? throw new IOException("fd did not start.");
        process.StandardInput.Close();
        await using var kill = cancellationToken.Register(() => { try { process.Kill(); } catch (InvalidOperationException) { } });
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var output = await process.StandardOutput.ReadToEndAsync(CancellationToken.None).ConfigureAwait(false);
        await errors.ConfigureAwait(false);
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (process.ExitCode != 0) return [];
        return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            var path = line.TrimEnd('\r').Replace('\\', '/');
            if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..]; // Protects names that start with a dash
            return new FoundFile(path.TrimEnd('/'), path.EndsWith('/'));
        })];
    };

    private static string ToPattern(string query)
    {
        var parts = query.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return query;
        const string separator = @"[\\/]";
        return string.Join(separator, parts.Select(Escape)) + (query.EndsWith('/') ? separator : "");

        // Not Regex.Escape: fd rejects its escaped spaces and number signs
        static string Escape(string text) => Regex.Replace(text, @"[.*+?^${}()|\[\]\\]", @"\$0");
    }
}
