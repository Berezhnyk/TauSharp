using TauSharp.Extensibility;

namespace TauSharp.CodingAgent;

/// <summary>Resources named on the command line, and switches that turn discovery off.</summary>
public sealed record ResourceOptions
{
    public IReadOnlyList<string> Extensions { get; init; } = [];
    public IReadOnlyList<string> Skills { get; init; } = [];
    public IReadOnlyList<string> Prompts { get; init; } = [];
    public IReadOnlyList<string> Themes { get; init; } = [];
    public bool NoExtensions { get; init; }
    public bool NoSkills { get; init; }
    public bool NoPrompts { get; init; }
    public bool NoThemes { get; init; }
    public bool NoContextFiles { get; init; }
    /// <summary>Built-in extensions that stay off, by name.</summary>
    public IReadOnlyList<string> WithoutBuiltIns { get; init; } = [];
    /// <summary>Text or an existing file.</summary>
    public string? SystemPrompt { get; init; }
    public IReadOnlyList<string> AppendSystemPrompt { get; init; } = [];
    /// <summary>Base of relative paths.</summary>
    public string? BaseDir { get; init; }
}

/// <summary>One extension, skill, prompt or theme that was found, whether or not it is enabled.</summary>
/// <param name="BaseDir">What filters in settings are relative to.</param>
public sealed record ResourceItem(string Kind, string Path, ResourceSource Source, string BaseDir, bool Enabled);

/// <summary>
/// Finds extensions, skills, prompt templates, themes, context files and system prompt files of the user, the project,
/// installed packages and the command line. Project resources are only read when the project is trusted.
/// </summary>
public sealed class ResourceLoader(AgentServices services, Settings settings, string cwd, ResourceOptions options)
{
    public IReadOnlyList<ExtensionFactory> Extensions { get; private set; } = [];
    public IReadOnlyList<Skill> Skills { get; private set; } = [];
    public IReadOnlyList<PromptTemplate> Prompts { get; private set; } = [];
    public IReadOnlyList<Theme> Themes { get; private set; } = [Theme.Dark, Theme.Light];
    public IReadOnlyList<ContextFile> ContextFiles { get; private set; } = [];
    public IReadOnlyList<Diagnostic> Diagnostics { get; private set; } = [];
    public string? SystemPrompt { get; set; }
    public string? AppendSystemPrompt { get; set; }
    public ResourceOptions Options => options;

    /// <summary>A copy that can be changed without affecting this one.</summary>
    public ResourceLoader Clone() => (ResourceLoader)MemberwiseClone();

    /// <summary><c>.agents/skills</c> of the directory and its parents up to the repository root.</summary>
    public static IEnumerable<string> ProjectAgentDirs(string cwd)
    {
        var home = AppPaths.Home;
        for (var d = Path.GetFullPath(cwd); d is not null && d != home; d = Path.GetDirectoryName(d))
        {
            yield return Path.Combine(d, ".agents", "skills");
            if (Path.Exists(Path.Combine(d, ".git"))) yield break;
        }
    }

    /// <summary>Lists everything that settings and directories offer. Installs missing packages.</summary>
    public async Task<List<ResourceItem>> FindAsync(List<Diagnostic> problems, bool install = true, CancellationToken ct = default)
    {
        var r = new List<ResourceItem>(); var seen = new HashSet<(string, string)>();
        void Add(string kind, string path, ResourceSource source, string baseDir, bool enabled) { path = Path.GetFullPath(path); if (seen.Add((kind, path))) r.Add(new(kind, path, source, baseDir, enabled)); }

        var scopes = new[] { (Scope: SettingsScope.Project, Name: "project", Dir: AppPaths.ProjectDir(cwd)), (Scope: SettingsScope.Global, Name: "user", Dir: services.AgentDir) }.Where(s => s.Scope == SettingsScope.Global || settings.ProjectTrusted && settings.ProjectFile is not null && s.Dir != services.AgentDir).ToList();
        foreach (var (scope, name, dir) in scopes)
        {
            var own = settings.Snapshot(scope);
            foreach (var kind in PackageManager.Kinds)
            {
                var entries = (own[kind] as System.Text.Json.Nodes.JsonArray)?.Select(x => TauSharp.Ai.Json.Str(x)).OfType<string>().ToList() ?? [];
                var source = new ResourceSource(name);
                foreach (var e in entries.Where(e => e.Length > 0 && !"!+-".Contains(e[0]) && !e.StartsWith("builtin:")))
                {
                    var p = AppPaths.Expand(e, dir);
                    if (!Path.Exists(p)) { problems.Add(new($"{kind} path from the {name} settings does not exist", p)); continue; }
                    foreach (var i in PackageManager.Items(kind, p)) Add(kind, i, source, dir, PackageManager.Filter(i, dir, entries, true));
                }
                IEnumerable<string> dirs = [Path.Combine(dir, kind)];
                if (kind == "skills") dirs = dirs.Concat(scope == SettingsScope.Global ? [Path.Combine(AppPaths.Home, ".agents", "skills")] : ProjectAgentDirs(cwd));
                foreach (var d in dirs) foreach (var i in PackageManager.Items(kind, d)) Add(kind, i, source, dir, PackageManager.Filter(i, dir, entries, true));
            }
        }

        // Packages: a project entry replaces the user's entry, or refines it when it does not load on its own.
        var manager = new PackageManager(services.AgentDir, cwd);
        var packages = scopes.SelectMany(s => PackageManager.Configured(settings, s.Scope)).ToList();
        foreach (var g in packages.GroupBy(p => p.Source.Identity))
        {
            var main = g.FirstOrDefault(p => p.Autoload) ?? g.First(); var delta = g.First() is { Autoload: false } d && d != main ? d : null;
            string path;
            try { path = install ? await manager.EnsureAsync(main.Source, main.Scope, false, ct) : manager.PathOf(main.Source, main.Scope); }
            catch (Exception e) when (e is not OperationCanceledException) { problems.Add(new($"Could not install {main.Source.Text}: {e.Message}")); continue; }
            var source = new ResourceSource(main.Scope == SettingsScope.Global ? "user" : "project", main.Source.Text);
            if (File.Exists(path)) { Add("extensions", path, source, Path.GetDirectoryName(path)!, true); continue; }
            if (!Directory.Exists(path)) { problems.Add(new($"Package {main.Source.Text} not found", path)); continue; }
            foreach (var (kind, items) in PackageManager.Contents(path))
                foreach (var i in items)
                {
                    var on = main.Autoload;
                    if (main.Filters.TryGetValue(kind, out var f)) { var plain = f.Where(x => !"!+-".Contains(x[0])).ToList(); on = PackageManager.Filter(i, path, f, plain.Count > 0 ? plain.Any(p => !PackageManager.Filter(i, path, ["!" + p], true)) : f.Count > 0); }
                    if (delta?.Filters.TryGetValue(kind, out f) == true) on = PackageManager.Filter(i, path, f!, on);
                    Add(kind, i, source, path, on);
                }
        }
        return r;
    }

    public async Task ReloadAsync(CancellationToken ct = default)
    {
        var problems = settings.Errors.Select(e => new Diagnostic(e, null, true)).ToList();
        var found = (await FindAsync(problems, true, ct)).Where(i => i.Enabled).ToList();
        var baseDir = options.BaseDir ?? cwd; var cli = new ResourceSource("command line");
        IEnumerable<ResourceItem> Of(string kind, bool off) => off ? [] : found.Where(i => i.Kind == kind);
        // Command line resources, possibly from a package that is only used for this run.
        var given = new List<(string Kind, string Path)>();
        given.AddRange(options.Skills.Select(p => ("skills", AppPaths.Expand(p, baseDir)))); given.AddRange(options.Prompts.Select(p => ("prompts", AppPaths.Expand(p, baseDir)))); given.AddRange(options.Themes.Select(p => ("themes", AppPaths.Expand(p, baseDir))));
        var named = new HashSet<string>();
        foreach (var e in options.Extensions)
        {
            if (e.StartsWith("builtin:")) { named.Add(e[8..]); if (services.BuiltIns.All(b => b.Name != e[8..])) problems.Add(new($"Unknown built-in extension {e[8..]}", null, true)); continue; }
            try
            {
                var s = PackageSource.Parse(e, baseDir);
                var path = s.Kind == PackageKind.Local ? s.Location : await new PackageManager(services.AgentDir, cwd).EnsureTemporaryAsync(s, ct);
                if (!Path.Exists(path)) throw new FileNotFoundException("Extension not found");
                if (File.Exists(path)) given.Add(("extensions", path)); else foreach (var (kind, items) in PackageManager.Contents(path)) given.AddRange(items.Select(i => (kind, i)));
            }
            catch (Exception x) when (x is not OperationCanceledException) { problems.Add(new(x.Message, e, true)); }
        }
        foreach (var (_, p) in given.Where(g => !Path.Exists(g.Path))) problems.Add(new("File not found", p, true));

        // Extensions later in the list win, everything else is found first.
        var off = settings.List("extensions").Where(e => e.StartsWith("-builtin:")).Select(e => e[9..]).ToHashSet();
        var factories = services.BuiltIns.Where(b => named.Contains(b.Name) || !options.NoExtensions && !off.Contains(b.Name) && !options.WithoutBuiltIns.Contains(b.Name)).ToList();
        foreach (var (path, source) in Of("extensions", options.NoExtensions).Reverse().Select(i => (i.Path, i.Source)).Concat(given.Where(g => g.Kind == "extensions").Select(g => (Path.GetFullPath(g.Path), cli))).DistinctBy(x => x.Item1))
            try { factories.AddRange(await Task.Run(() => services.Loader.Load(path, source), ct)); }
            catch (Exception e) when (e is not OperationCanceledException) { problems.Add(new($"Failed to load extension: {e.Message}", path, true)); }
        Extensions = factories;

        var skills = new List<Skill>(); var prompts = new List<PromptTemplate>(); var themes = new List<Theme> { Theme.Dark, Theme.Light };
        foreach (var (k, p) in given) if (k == "skills") CodingAgent.Skills.Load(p, cli, skills, problems); else if (k == "prompts") PromptTemplates.Load(p, cli, prompts, problems); else if (k == "themes") Theme.Load(p, themes, problems);
        foreach (var i in Of("skills", options.NoSkills)) CodingAgent.Skills.Load(i.Path, i.Source, skills, problems);
        foreach (var i in Of("prompts", options.NoPrompts)) PromptTemplates.Load(i.Path, i.Source, prompts, problems);
        foreach (var i in Of("themes", options.NoThemes)) Theme.Load(i.Path, themes, problems);
        (Skills, Prompts, Themes) = (skills, prompts, themes);

        ContextFiles = options.NoContextFiles ? [] : CodingAgent.SystemPrompt.LoadContextFiles(cwd, services.AgentDir, problems);
        SystemPrompt = Text(options.SystemPrompt, baseDir) ?? Own("SYSTEM.md");
        AppendSystemPrompt = options.AppendSystemPrompt.Count > 0 ? string.Join("\n\n", options.AppendSystemPrompt.Select(p => Text(p, baseDir))) : Own("APPEND_SYSTEM.md");
        Diagnostics = problems;
    }

    static string? Text(string? value, string baseDir)
    {
        if (value is null) return null;
        try { var p = AppPaths.Expand(value, baseDir); return File.Exists(p) ? File.ReadAllText(p) : value; } catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { return value; }
    }

    string? Own(string name)
    {
        if (settings.ProjectTrusted && Path.Combine(AppPaths.ProjectDir(cwd), name) is var p && File.Exists(p)) return File.ReadAllText(p);
        var user = Path.Combine(services.AgentDir, name);
        return File.Exists(user) ? File.ReadAllText(user) : null;
    }

    /// <summary>Adds the paths that extensions contributed.</summary>
    public void Extend(ResourcesDiscoverEvent d)
    {
        var problems = Diagnostics.ToList(); var source = new ResourceSource("extension");
        var skills = Skills.ToList(); var prompts = Prompts.ToList(); var themes = Themes.ToList();
        foreach (var p in d.SkillPaths) CodingAgent.Skills.Load(AppPaths.Expand(p, cwd), source, skills, problems);
        foreach (var p in d.PromptPaths) PromptTemplates.Load(AppPaths.Expand(p, cwd), source, prompts, problems);
        foreach (var p in d.ThemePaths) Theme.Load(AppPaths.Expand(p, cwd), themes, problems);
        (Skills, Prompts, Themes, Diagnostics) = (skills, prompts, themes, problems);
    }
}
