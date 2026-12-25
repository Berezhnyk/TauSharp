using System.Text;
using System.Text.RegularExpressions;
using TauSharp.Extensibility;
using YamlDotNet.Serialization;

namespace TauSharp.CodingAgent;

/// <summary>Where a resource was found.</summary>
/// <param name="Scope">user, project or temporary</param>
/// <param name="Package">Package source, when it came from one.</param>
public sealed record ResourceSource(string Scope, string? Package = null);

public sealed record Diagnostic(string Message, string? Path = null, bool IsError = false) { public override string ToString() => Path is null ? Message : $"{AppPaths.Display(Path)}: {Message}"; }

public static class Frontmatter
{
    static readonly IDeserializer Yaml = new DeserializerBuilder().Build();

    /// <summary>Splits a file into its YAML header and body. Throws <see cref="FormatException"/> on invalid YAML.</summary>
    public static (Dictionary<string, object?> Data, string Body) Parse(string text)
    {
        text = text.TrimStart('\uFEFF').ReplaceLineEndings("\n");
        if (!text.StartsWith("---\n")) return ([], text);
        var end = text.IndexOf("\n---", 3, StringComparison.Ordinal);
        if (end < 0 || end + 4 < text.Length && text[end + 4] != '\n') return ([], text);
        try { return (end < 4 ? [] : Yaml.Deserialize<Dictionary<string, object?>>(text[4..end]) ?? [], text[Math.Min(text.Length, end + 5)..].Trim()); }
        catch (YamlDotNet.Core.YamlException e) { throw new FormatException("Invalid frontmatter: " + e.Message, e); }
    }
    public static string? Text(this Dictionary<string, object?> d, string key) => d.GetValueOrDefault(key) as string;
}

public sealed record Skill(string Name, string Description, string FilePath, bool DisableModelInvocation, ResourceSource Source)
{
    public string BaseDir => Path.GetDirectoryName(FilePath)!;
    public SkillInfo Info => new(Name, Description, FilePath, DisableModelInvocation);

    /// <summary>The text that <c>/skill:name args</c> sends.</summary>
    public string Expand(string args)
    {
        var body = Frontmatter.Parse(File.ReadAllText(FilePath)).Body;
        return $"<skill name=\"{Name}\" location=\"{FilePath}\">\nReferences are relative to {BaseDir}.\n\n{body}\n</skill>" + (args.Length > 0 ? "\n\n" + args : "");
    }
}

public static partial class Skills
{
    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$")] private static partial Regex ValidName { get; }

    /// <summary>Loads a skill file, or all skills below a directory. Directories with a <c>SKILL.md</c> are one skill.</summary>
    public static void Load(string path, ResourceSource source, List<Skill> into, List<Diagnostic> problems, bool rootFiles = true)
    {
        if (File.Exists(path)) { One(path, source, into, problems); return; }
        if (!Directory.Exists(path)) return;
        var main = Path.Combine(path, "SKILL.md");
        if (File.Exists(main)) { One(main, source, into, problems); return; }
        try
        {
            foreach (var e in new DirectoryInfo(path).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal))
                if (e.Name.StartsWith('.') || e.Name == "node_modules") continue;
                else if (Directory.Exists(e.FullName)) Load(e.FullName, source, into, problems, false);
                else if (rootFiles && e.Name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) One(e.FullName, source, into, problems);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { problems.Add(new(e.Message, path)); }
    }

    static void One(string file, ResourceSource source, List<Skill> into, List<Diagnostic> problems)
    {
        var declared = Path.GetFileName(file) == "SKILL.md";
        try
        {
            var (d, _) = Frontmatter.Parse(File.ReadAllText(file));
            var description = d.Text("description");
            // A plain Markdown file without a description is just a note next to the skills.
            if (string.IsNullOrWhiteSpace(description)) { if (declared) problems.Add(new("description is required", file)); return; }
            var name = d.Text("name") ?? Path.GetFileName(Path.GetDirectoryName(file))!;
            if (name.Length > 64 || !ValidName.IsMatch(name)) problems.Add(new($"skill name \"{name}\" should have at most 64 lowercase letters, digits and single hyphens", file));
            if (description.Length > 1024) problems.Add(new($"description exceeds 1024 characters ({description.Length})", file));
            if (into.FirstOrDefault(s => s.Name == name) is { } other)
            {
                if (Path.GetFullPath(other.FilePath) != Path.GetFullPath(file)) problems.Add(new($"skill \"{name}\" is already defined by {AppPaths.Display(other.FilePath)}", file));
                return;
            }
            into.Add(new(name, description, Path.GetFullPath(file), d.Text("disable-model-invocation") == "true", source));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException) { if (declared) problems.Add(new(e.Message, file)); }
    }

    public static string ForPrompt(IEnumerable<SkillInfo> skills, string? reader)
    {
        var visible = skills.Where(s => !s.DisableModelInvocation).ToList();
        if (visible.Count == 0) return "";
        var sb = new StringBuilder("The following skills provide specialized instructions for specific tasks.\n")
            .Append(reader is null ? "Load a skill's file" : reader == "read" ? "Use the read tool to load a skill's file" : $"Use {reader} to load a skill's file").Append(" when the task matches its description.\n")
            .Append("Resolve relative paths against the skill's directory (parent of SKILL.md). Use absolute paths in tool calls.\n\n<available_skills>\n");
        foreach (var s in visible) sb.Append($"  <skill>\n    <name>{Xml(s.Name)}</name>\n    <description>{Xml(s.Description)}</description>\n    <location>{Xml(s.FilePath)}</location>\n  </skill>\n");
        return sb.Append("</available_skills>").ToString();
    }
    static string Xml(string s) => System.Security.SecurityElement.Escape(s);
}

public sealed record PromptTemplate(string Name, string Description, string? ArgumentHint, string Content, string FilePath, ResourceSource Source);

public static partial class PromptTemplates
{
    public static void Load(string path, ResourceSource source, List<PromptTemplate> into, List<Diagnostic> problems)
    {
        var files = File.Exists(path) ? [path] : Directory.Exists(path) ? Directory.GetFiles(path, "*.md").Order(StringComparer.Ordinal).ToArray() : [];
        foreach (var f in files)
            try
            {
                var (d, body) = Frontmatter.Parse(File.ReadAllText(f));
                var name = Path.GetFileNameWithoutExtension(f);
                var first = body.Split('\n').FirstOrDefault(l => l.Trim().Length > 0) ?? "";
                if (into.FirstOrDefault(p => p.Name == name) is { } other) { problems.Add(new($"prompt \"/{name}\" is already defined by {AppPaths.Display(other.FilePath)}", f)); continue; }
                into.Add(new(name, d.Text("description") is { Length: > 0 } t ? t : first.Length > 60 ? first[..60] + "..." : first, d.Text("argument-hint"), body, Path.GetFullPath(f), source));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException) { problems.Add(new(e.Message, f)); }
    }

    /// <summary>Splits arguments at spaces. Quotes group words; an unclosed quote is a normal character.</summary>
    public static List<string> SplitArgs(string s)
    {
        var args = new List<string>();
        var i = 0;
        while (i < s.Length)
        {
            if (char.IsWhiteSpace(s[i])) { i++; continue; }
            var sb = new StringBuilder();
            if (s[i] is '"' or '\'')
            {
                var q = s[i]; var j = i + 1; var closed = false;
                for (; j < s.Length; j++)
                    if (s[j] == '\\' && j + 1 < s.Length && s[j + 1] == q) { sb.Append(q); j++; }
                    else if (s[j] == q) { closed = true; j++; break; }
                    else sb.Append(s[j]);
                if (closed) i = j; else { sb.Clear().Append(q); i++; }
            }
            while (i < s.Length && !char.IsWhiteSpace(s[i])) sb.Append(s[i++]);
            args.Add(sb.ToString());
        }
        return args;
    }

    [GeneratedRegex(@"\$\{(\d+|ARGUMENTS|@):-([^}]*)\}|\$\{@:(\d+)(?::(\d+))?\}|\$(ARGUMENTS|@|\d+)")] private static partial Regex Placeholder { get; }

    /// <summary>Fills <c>$1</c>, <c>$@</c>, <c>$ARGUMENTS</c>, <c>${1:-default}</c> and <c>${@:2:3}</c>.</summary>
    public static string Substitute(string content, IReadOnlyList<string> args) => Placeholder.Replace(content, m =>
    {
        string Value(string t) => t is "@" or "ARGUMENTS" ? string.Join(' ', args) : int.TryParse(t, out var n) && n >= 1 && n <= args.Count ? args[n - 1] : "";
        if (m.Groups[1].Success) return Value(m.Groups[1].Value) is { Length: > 0 } v ? v : m.Groups[2].Value;
        if (!m.Groups[3].Success) return Value(m.Groups[5].Value);
        var rest = args.Skip(Math.Max(0, int.Parse(m.Groups[3].Value) - 1));
        return string.Join(' ', m.Groups[4].Success ? rest.Take(int.Parse(m.Groups[4].Value)) : rest);
    });
}
