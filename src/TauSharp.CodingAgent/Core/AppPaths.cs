using System.Reflection;

namespace TauSharp.CodingAgent;

/// <summary>Names, versions and well-known locations.</summary>
public static class AppPaths
{
    public const string AppName = "tausharp";
    public const string ConfigDirName = ".tausharp";
    /// <summary>Prefix of environment variables, as in <c>TAUSHARP_AGENT_DIR</c>.</summary>
    public const string EnvPrefix = "TAUSHARP_";
    public static string Version { get; } = typeof(AppPaths).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    /// <summary><c>~/.tausharp/agent</c>, or <c>TAUSHARP_AGENT_DIR</c>.</summary>
    public static string DefaultAgentDir => Env("AGENT_DIR") is { } d ? Expand(d, Environment.CurrentDirectory) : Path.Combine(Home, ConfigDirName, "agent");
    public static string ProjectDir(string cwd) => Path.Combine(cwd, ConfigDirName);
    /// <summary>The bundled documentation next to the program.</summary>
    public static string DocsDir => Path.Combine(AppContext.BaseDirectory, "docs");
    public static string ExamplesDir => Path.Combine(AppContext.BaseDirectory, "examples");

    public static string? Env(string name) => Environment.GetEnvironmentVariable(EnvPrefix + name) is { Length: > 0 } v ? v : null;
    public static bool EnvFlag(string name) => Env(name) is { } v && v is not ("0" or "false" or "no");
    public static bool Offline => EnvFlag("OFFLINE");

    /// <summary>Expands <c>~</c> and resolves against <paramref name="baseDir"/>.</summary>
    public static string Expand(string path, string baseDir)
    {
        if (path.StartsWith("file://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(path, UriKind.Absolute, out var u)) path = u.LocalPath;
        if (path == "~") path = Home;
        else if (path.StartsWith("~/") || path.StartsWith("~\\")) path = Path.Combine(Home, path[2..]);
        return Path.GetFullPath(path, Path.GetFullPath(baseDir));
    }

    /// <summary>Shortens a path for display: relative to the working directory, else with <c>~</c>.</summary>
    public static string Display(string path, string? cwd = null)
    {
        if (cwd is not null && IsInside(path, cwd)) return Path.GetRelativePath(cwd, path);
        return IsInside(path, Home) ? "~" + path[Home.TrimEnd(Path.DirectorySeparatorChar).Length..] : path;
    }

    public static bool IsInside(string path, string dir)
    {
        var c = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        dir = Path.TrimEndingDirectorySeparator(dir);
        return path.Equals(dir, c) || path.StartsWith(Path.EndsInDirectorySeparator(dir) ? dir : dir + Path.DirectorySeparatorChar, c);
    }

    /// <summary>A stable random id of this installation.</summary>
    public static string DeviceId(string agentDir)
    {
        var f = Path.Combine(agentDir, "device-id");
        if (File.Exists(f) && Guid.TryParse(File.ReadAllText(f).Trim(), out var g)) return g.ToString();
        var id = Guid.NewGuid().ToString();
        TauSharp.Ai.AtomicFile.WriteAllText(f, id + "\n", true);
        return id;
    }
}
