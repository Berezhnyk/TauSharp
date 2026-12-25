using System.Security.Cryptography;
using System.Text;

namespace TauSharp.Projects;

public sealed record MemoryDocument(string Path, string Content, string Version, DateTimeOffset UpdatedAt);

/// <summary>
/// Notes shared by the coordinator and all threads, as Markdown files with an index in MEMORY.md.
/// Edits carry the version that was read, so two threads cannot silently overwrite each other.
/// </summary>
public sealed class MemoryStore(string root, Func<IDisposable> acquire)
{
    public const string Index = "MEMORY.md";
    public const int MaxDocument = 32_000;
    public const int MaxIndexInPrompt = 12_000;
    public string Root { get; } = Path.GetFullPath(root);

    internal void EnsureIndex(Project project)
    {
        using var _ = acquire();
        if (!File.Exists(Path.Combine(Root, Index)))
            ProjectStore.WriteAtomic(Path.Combine(Root, Index), $"# {project.Name}\n");
    }

    public IReadOnlyList<MemoryDocument> List() => !Directory.Exists(Root) ? [] :
        [.. Directory.EnumerateFiles(Root, "*.md", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Select(f => Load(Path.GetRelativePath(Root, f).Replace('\\', '/')))
            .OfType<MemoryDocument>()
            .OrderBy(d => d.Path != Index).ThenBy(d => d.Path, StringComparer.Ordinal)];

    public MemoryDocument Read(string path)
    {
        path = Normalize(path);
        return Load(path) ?? throw new ProjectException($"There is no memory document {path}.");
    }

    /// <summary>The index as it goes into a system prompt.</summary>
    public string IndexForPrompt()
    {
        var text = Load(Index)?.Content ?? "";
        return text.Length <= MaxIndexInPrompt ? text
            : Text.Cut(text, MaxIndexInPrompt) + $"\n[The index is longer than {MaxIndexInPrompt} characters. Read {Index} for the rest, and shorten it.]";
    }

    public MemoryDocument Write(string path, string content, string? ifVersion)
    {
        path = Normalize(path);
        using var _ = acquire();
        var current = Load(path);
        if (current is null && ifVersion is not (null or "new"))
            throw new ProjectException($"{path} no longer exists. Pass if_version \"new\" to create it.");
        if (current is not null && current.Version != ifVersion)
            throw new ProjectException($"{path} exists at version {current.Version}. Merge your change with its current content and pass that version.\n\n{current.Content}");
        return Save(path, content);
    }

    public MemoryDocument Append(string path, string content)
    {
        path = Normalize(path);
        using var _ = acquire();
        var current = Load(path)?.Content ?? "";
        if (current.Length > 0 && !current.EndsWith('\n')) current += "\n";
        return Save(path, current + content.TrimEnd() + "\n");
    }

    public MemoryDocument Replace(string path, string oldText, string newText)
    {
        path = Normalize(path);
        if (oldText.Length == 0) throw new ProjectException("old_text is empty.");
        using var _ = acquire();
        var current = Read(path).Content;
        var first = current.IndexOf(oldText, StringComparison.Ordinal);
        if (first < 0) throw new ProjectException($"old_text was not found in {path}.");
        if (current.IndexOf(oldText, first + 1, StringComparison.Ordinal) >= 0)
            throw new ProjectException($"old_text occurs more than once in {path}. Include more of the surrounding text.");
        return Save(path, string.Concat(current.AsSpan(0, first), newText, current.AsSpan(first + oldText.Length)));
    }

    public void Delete(string path)
    {
        path = Normalize(path);
        if (path == Index) throw new ProjectException($"{Index} is the index and can't be deleted. Edit it instead.");
        using var _ = acquire();
        Read(path);
        File.Delete(Path.Combine(Root, path));
    }

    /// <summary>Returns lines that contain every word of the query, best documents first.</summary>
    public IReadOnlyList<(string Path, int Line, string Text)> Search(string query, int max = 30)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return [];
        return [.. List()
            .Select(d => (Doc: d, Hits: words.Count(w => d.Content.Contains(w, StringComparison.OrdinalIgnoreCase) || d.Path.Contains(w, StringComparison.OrdinalIgnoreCase))))
            .Where(x => x.Hits > 0)
            .OrderByDescending(x => x.Hits)
            .SelectMany(x =>
            {
                var lines = x.Doc.Content.Split('\n').Select((t, i) => (x.Doc.Path, Line: i + 1, Text: t.Trim()))
                    .Where(l => words.Any(w => l.Text.Contains(w, StringComparison.OrdinalIgnoreCase))).Take(5).ToList();
                return lines.Count > 0 ? lines : [(x.Doc.Path, 1, "(the path matches)")];
            })
            .Take(max)];
    }

    private MemoryDocument Save(string path, string content)
    {
        if (string.IsNullOrWhiteSpace(content)) throw new ProjectException("The document would be empty. Delete it instead.");
        if (content.Length > MaxDocument) throw new ProjectException($"A memory document can hold {MaxDocument} characters; this one would have {content.Length}. Split it by subject.");
        ProjectStore.WriteAtomic(Path.Combine(Root, path), content);
        return Load(path)!;
    }

    private MemoryDocument? Load(string path)
    {
        var full = Path.Combine(Root, path);
        try
        {
            var content = File.ReadAllText(full);
            var version = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)))[..12];
            return new(path, content, version, File.GetLastWriteTimeUtc(full));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private string Normalize(string path)
    {
        path = path.Replace('\\', '/').Trim().TrimStart('/');
        if (path.StartsWith("memory/", StringComparison.Ordinal)) path = path["memory/".Length..];
        if (path.Length == 0 || !path.EndsWith(".md", StringComparison.Ordinal)) throw new ProjectException("A memory path ends in .md, such as decisions.md.");
        if (path.Split('/').Any(p => p is "" or "." or ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || p.Contains(':')))
            throw new ProjectException("That is not a valid memory path.");
        // A linked file or folder would let a note reach outside the memory directory.
        var at = Root;
        foreach (var part in path.Split('/'))
        {
            at = Path.Combine(at, part);
            if (new FileInfo(at).LinkTarget is not null) throw new ProjectException("Memory paths can't go through links.");
        }
        return path;
    }
}
