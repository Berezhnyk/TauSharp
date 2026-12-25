using System.Text.Json.Nodes;
using TauSharp.Ai;

namespace TauSharp.CodingAgent;

/// <summary>Remembers for which directories the user trusts project settings and extensions (<c>trust.json</c>).</summary>
public sealed class TrustStore(string agentDir)
{
    readonly string _file = Path.Combine(agentDir, "trust.json");
    static readonly StringComparison Compare = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    public static string Normalize(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        try { return Directory.ResolveLinkTarget(path, true)?.FullName ?? path; } catch (IOException) { return path; }
    }

    JsonObject Read() => File.Exists(_file) ? Json.ParseObject(File.ReadAllText(_file)) ?? throw new InvalidDataException($"Invalid trust store {_file}") : [];

    /// <summary>The decision for the directory or its closest parent that has one.</summary>
    public bool? Get(string cwd)
    {
        var data = Read();
        for (var d = Normalize(cwd); d is not null; d = Path.GetDirectoryName(d))
            foreach (var (k, v) in data) if (string.Equals(k, d, Compare) && v.Bool() is { } b) return b;
        return null;
    }

    /// <param name="decision">Null forgets the decision.</param>
    public void Set(string path, bool? decision)
    {
        path = Normalize(path);
        Directory.CreateDirectory(agentDir);
        using var _ = FileLock.AcquireAsync(_file + ".lock").GetAwaiter().GetResult();
        var data = Read();
        foreach (var k in data.Select(x => x.Key).Where(k => string.Equals(k, path, Compare)).ToList()) data.Remove(k);
        if (decision is { } b) data[path] = b;
        AtomicFile.WriteAllText(_file, data.ToJsonString(Json.Indented), false);
    }

    static readonly string[] Protected = ["settings.json", "mcp.json", "extensions", "skills", "prompts", "themes", "SYSTEM.md", "APPEND_SYSTEM.md"];

    /// <summary>Whether the project has anything that is only loaded with trust.</summary>
    public static bool IsNeeded(string cwd)
    {
        var dir = AppPaths.ProjectDir(cwd);
        if (Protected.Any(n => Path.Exists(Path.Combine(dir, n)))) return true;
        return ResourceLoader.ProjectAgentDirs(cwd).Any(Directory.Exists);
    }
}
