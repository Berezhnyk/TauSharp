using System.Text.RegularExpressions;
using TauSharp.Ai;
using TauSharp.Extensibility;

namespace TauSharp.CodingAgent;

/// <summary>Builds the system prompt as named sections, so that a change to one keeps the rest of the prompt cache valid.</summary>
public static partial class SystemPrompt
{
    [GeneratedRegex("^[a-z][a-z0-9_-]*$")] private static partial Regex SectionName { get; }

    /// <param name="hidden">Selected tools that are not declared because another tool offers them.</param>
    public static SystemMessage Build(SystemPromptOptions o, IReadOnlySet<string>? hidden = null)
    {
        if (o.ForcePrompt is not null) return new() { Content = [new TextContent(o.ForcePrompt)] };
        foreach (var n in o.Sections.Keys) if (!SectionName.IsMatch(n) || n == "preamble") throw new ArgumentException($"Invalid system prompt section name: {n}");
        var tools = o.SelectedTools.Where(t => hidden?.Contains(t) != true).ToList();
        var s = new OrderedDictionary<string, string?>();
        void Tag(string name, string text) => s[name] = $"<{name}>\n{text}\n</{name}>";
        s["preamble"] = o.CustomPrompt is { Length: > 0 } c ? c : $"You are a coding assistant running inside {AppPaths.AppName}, a coding agent harness. Help users inspect files, run commands, and modify code.";
        if (string.IsNullOrEmpty(o.CustomPrompt))
        {
            var listed = tools.Where(t => o.ToolSnippets.GetValueOrDefault(t) is { Length: > 0 }).Select(t => $"- {t}: {o.ToolSnippets[t]}").ToList();
            Tag("tools", (listed.Count > 0 ? string.Join('\n', listed) : "(none)") + "\n\nAdditional tools may be available.");
            Tag("rules", Rules(o, tools));
            Tag("docs", $"""
                {AppPaths.AppName} documentation (read only when the user asks about the harness itself, its SDK, extensions, themes, skills, or terminal interface):
                - Docs: {AppPaths.DocsDir}
                - Examples: {AppPaths.ExamplesDir} (extensions, custom tools, SDK)
                - Start with README.md in the docs directory, which lists the pages
                - Before implementing harness changes, read the relevant docs and examples in full.
                """);
        }
        if (o.AppendPrompt.Length > 0) Tag("addendum", o.AppendPrompt);
        if (o.ContextFiles.Count > 0) Tag("project_context", "Project-specific instructions and guidelines:\n\n" + string.Join("\n\n", o.ContextFiles.Select(f => $"<project_instructions path=\"{f.Path}\">\n{f.Content}\n</project_instructions>")));
        string[] readers = ["read", "bash"];
        if (readers.Any(o.SelectedTools.Contains) && Skills.ForPrompt(o.Skills, readers.FirstOrDefault(tools.Contains)) is { Length: > 0 } skills) Tag("skills", skills);
        if (o.Model is { } m) Tag("model", $"You are powered by the model {m.Name} ({(m.Name == m.Id ? "" : $"id: {m.Id}, ")}provider: {m.Provider}).");
        Tag("cwd", o.Cwd.Replace('\\', '/'));
        foreach (var (n, t) in o.Sections) if (t.Length > 0) Tag(n, t);
        return new() { Sections = s };
    }

    static string Rules(SystemPromptOptions o, List<string> tools)
    {
        var rules = new List<string>();
        void Add(string r) { r = r.Trim(); if (r.Length > 0 && !rules.Contains(r)) rules.Add(r); }
        bool bash = tools.Contains("bash"), ps = tools.Contains("powershell");
        if ((bash || ps) && !tools.Any(t => t is "grep" or "find" or "ls"))
            Add(bash && ps ? "Use bash or PowerShell for file operations like listing, searching, and finding files" : ps ? "Use PowerShell for file operations like listing, searching, and finding files" : "Use bash for file operations like ls, rg, find");
        foreach (var t in tools) foreach (var r in o.ToolGuidelines.GetValueOrDefault(t) ?? []) Add(r);
        foreach (var r in o.Guidelines) Add(r);
        Add("Be concise in your responses");
        Add("Show file paths clearly when working with files");
        return string.Join('\n', rules.Select(r => "- " + r));
    }

    /// <summary>The message that turns the transcript's prompt into <paramref name="wanted"/>, or null when nothing changed.</summary>
    public static SystemMessage? Diff(IEnumerable<Message> transcript, SystemMessage wanted)
    {
        if (Transcript.Current(transcript) is not { } have) return wanted;
        var text = wanted.Content.PlainText();
        // Free text cannot be replaced by name, so repeat it only when it is new.
        var content = text.Length > 0 && !have.Content.PlainText().EndsWith(text) ? wanted.Content : [];
        var patch = new OrderedDictionary<string, string?>();
        foreach (var (k, v) in wanted.Sections ?? []) if (!have.Sections!.TryGetValue(k, out var old) || old != v) patch[k] = v;
        foreach (var k in have.Sections!.Keys) if (wanted.Sections?.ContainsKey(k) != true) patch[k] = null;
        return content.Count == 0 && patch.Count == 0 ? null : new() { Content = content, Sections = patch.Count > 0 ? patch : null };
    }

    static readonly string[] ContextNames = ["AGENTS.override.md", "AGENTS.md", "AGENTS.MD", "CLAUDE.md", "CLAUDE.MD"];

    /// <summary>Instruction files of the user and of every directory from the root down to the working directory.</summary>
    public static List<ContextFile> LoadContextFiles(string cwd, string agentDir, List<Diagnostic> problems)
    {
        var r = new List<ContextFile>(); var seen = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        void From(string dir)
        {
            foreach (var n in ContextNames)
            {
                var f = Path.Combine(dir, n);
                if (!File.Exists(f)) continue;
                if (!seen.Add(Path.GetFullPath(f))) return;
                try { r.Add(new(f, File.ReadAllText(f))); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { problems.Add(new(e.Message, f)); }
                return;
            }
        }
        From(agentDir);
        var dirs = new List<string>();
        for (var d = Path.GetFullPath(cwd); d is not null; d = Path.GetDirectoryName(d)) dirs.Insert(0, d);
        dirs.ForEach(From);
        return r;
    }
}
