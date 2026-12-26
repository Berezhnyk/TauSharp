using System.Globalization;
using System.Text.Json.Nodes;
using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Extensibility;

namespace TauSharp.Cli;

/// <summary>Shell commands that work without a session: packages, credentials, and those of extensions.</summary>
sealed class Commands(AgentServices services, string cwd)
{
    static readonly string[] Names = ["install", "remove", "uninstall", "update", "list", "config", "auth"];

    /// <summary>The exit code, or null when the arguments are not a command.</summary>
    public async Task<int?> RunAsync(IReadOnlyList<string> argv, CancellationToken ct)
    {
        if (argv.Count == 0) return null;
        if (Extension(argv[0]) is { } c) return await c.Run(argv.Skip(1).ToList(), new CliContext(services, cwd, Trusted(null)), ct);
        if (!Names.Contains(argv[0])) return null;
        var rest = argv.Skip(1).ToList();
        if (rest.Remove("-h") | rest.Remove("--help")) { Console.WriteLine(Help(argv[0])); return 0; }
        bool? approve = rest.Remove("-a") | rest.Remove("--approve") ? true : rest.Remove("-na") | rest.Remove("--no-approve") ? false : null;
        var local = argv[0] is "install" or "remove" or "uninstall" or "config" && (rest.Remove("-l") | rest.Remove("--local"));
        var settings = new Settings(services.AgentDir, cwd, local || Trusted(approve));
        var scope = local ? SettingsScope.Project : SettingsScope.Global;
        var packages = new PackageManager(services.AgentDir, cwd) { Progress = Console.Error.WriteLine };
        switch (argv[0])
        {
            case "install":
                Console.WriteLine($"Installed {One(rest)} to {AppPaths.Display(await packages.InstallAsync(settings, rest[0], scope, cwd, ct))}"); return 0;
            case "remove" or "uninstall":
                var done = packages.Remove(settings, One(rest), scope, cwd);
                (done ? Console.Out : Console.Error).WriteLine(done ? $"Removed {rest[0]}" : $"{rest[0]} is not configured in the {(local ? "project" : "user")} settings"); return done ? 0 : 1;
            case "list": return List(settings, packages);
            case "update": return await UpdateAsync(rest, settings, packages, ct);
            case "config": return await ConfigAsync(rest, settings, scope, ct);
            default: return await AuthAsync(rest, ct);
        }
    }

    static string One(List<string> rest) => rest.Count == 1 && !rest[0].StartsWith('-') ? rest[0] : throw new UsageException("Expected one package source");

    bool Trusted(bool? approve) => approve ?? (!TrustStore.IsNeeded(cwd) || new TrustStore(services.AgentDir).Get(cwd) == true);

    CliCommand? Extension(string name) => name.StartsWith('-') ? null : ExtensionCommands().FirstOrDefault(c => c.Name == name);

    public IEnumerable<CliCommand> ExtensionCommands() => services.BuiltIns.Select(b => b.Create()).OfType<ICliCommandProvider>().SelectMany(p => p.GetCliCommands());

    static string Help(string name) => name switch
    {
        "install" => "Usage: tausharp install <source> [-l]\n\nSources: nuget:<id>[@version], npm:<name>[@version], git:<host>/<path>[@ref], an https URL of a git repository, or a path.\n-l, --local  Store it in the project's settings",
        "remove" or "uninstall" => "Usage: tausharp remove <source> [-l]",
        "update" => "Usage: tausharp update [target]\n\n(none)              Install the newest version of TauSharp\n<source>            Update one package\n--extensions        Update all packages\n--models            Refresh model lists\n--all               Everything",
        "list" => "Usage: tausharp list",
        "config" => "Usage: tausharp config [-l] [enable|disable <kind> <path>]\n\nWithout arguments: turn extensions, skills, prompts and themes on and off in a list. Prints the list when not run in a terminal.",
        _ => "Usage: tausharp auth login <provider> [--api-key] [--no-browser]\n       tausharp auth logout <provider>\n       tausharp auth check|print-api-key|print-bearer-token --provider <p> | --model <m> [--json] [--credentials] [--no-refresh] [--min-expiry 30m]",
    };

    static int List(Settings settings, PackageManager packages)
    {
        var any = false;
        foreach (var scope in new[] { SettingsScope.Global, SettingsScope.Project })
        {
            var all = PackageManager.Configured(settings, scope);
            if (all.Count == 0) continue;
            any = true;
            Console.WriteLine(scope == SettingsScope.Global ? "User packages:" : "Project packages:");
            foreach (var p in all) { var path = packages.PathOf(p.Source, scope); Console.WriteLine($"  {p.Source.Text}{(Path.Exists(path) ? "" : " (not installed)")}\n    {AppPaths.Display(path)}"); }
        }
        if (!any) Console.WriteLine("No packages installed.");
        return 0;
    }

    async Task<int> UpdateAsync(List<string> rest, Settings settings, PackageManager packages, CancellationToken ct)
    {
        rest.Remove("--force"); rest.Remove("--extension");
        var target = rest.FirstOrDefault(); var failed = false;
        var all = target == "--all";
        if (target is null or "--self" or "self" or AppPaths.AppName || all) failed |= !await SelfAsync(settings, ct);
        if (target is "--models" || all)
        {
            foreach (var (p, e) in await services.Models.RefreshAsync(null, ct)) { Console.Error.WriteLine($"{p}: {e}"); failed = true; }
            Console.WriteLine($"Model lists refreshed. {services.Models.Available.Count} models are available.");
        }
        if (target is "--extensions" || all || target is not null && !target.StartsWith('-') && target is not ("self" or AppPaths.AppName))
        {
            var id = target!.StartsWith('-') ? null : PackageSource.Parse(target, cwd).Identity;
            var list = new[] { SettingsScope.Global, SettingsScope.Project }.SelectMany(s => PackageManager.Configured(settings, s)).Where(p => id is null || p.Source.Identity == id).ToList();
            if (id is not null && list.Count == 0) { Console.Error.WriteLine($"{target} is not configured"); return 1; }
            foreach (var p in list)
                try { await packages.EnsureAsync(p.Source, p.Scope, true, ct); Console.WriteLine($"{p.Source.Text} is up to date"); }
                catch (Exception e) when (e is not OperationCanceledException) { Console.Error.WriteLine($"{p.Source.Text}: {e.Message}"); failed = true; }
        }
        return failed ? 1 : 0;
    }

    static async Task<bool> SelfAsync(Settings settings, CancellationToken ct)
    {
        try
        {
            Installation.Current?.TakeResult();
            if (await Updates.CheckAsync(AppPaths.Version, Updates.Previews(settings.Get, AppPaths.Version), ct: ct) is not { } release) { Console.WriteLine($"tausharp {AppPaths.Version} is the latest version."); return true; }
            if (Installation.Current is not { } installation || release.Archive is null) { Console.WriteLine($"tausharp {release.Version} is available (this is {AppPaths.Version}): {release.Url}"); return true; }
            if (installation.IsUsedByOthers()) throw new UpdateException($"tausharp {release.Version} is available, but TauSharp still runs in another window or terminal. Close it and update again.");
            Console.WriteLine($"Downloading tausharp {release.Version}");
            var unpacked = await installation.PrepareAsync(release, Console.IsErrorRedirected ? null : new Progress<double>(p => Console.Error.Write($"\r{p:P0} ")), ct);
            if (!Console.IsErrorRedirected) Console.Error.WriteLine();
            using var swap = installation.Apply(unpacked, false);
            // From here on an interruption would leave a mix of versions.
            await swap.WaitForExitAsync(CancellationToken.None);
            if (swap.ExitCode != 0) return false;
            Console.WriteLine($"Updated from {AppPaths.Version} to {release.Version}. What is new: {release.Url}");
            return true;
        }
        catch (UpdateException e) { Console.Error.WriteLine(e.Message); return false; }
        catch (Exception e) when (e is not OperationCanceledException) { Console.Error.WriteLine($"Could not check for updates: {e.Message}"); return false; }
    }

    async Task<int> ConfigAsync(List<string> rest, Settings settings, SettingsScope scope, CancellationToken ct)
    {
        var problems = new List<Diagnostic>();
        var items = await new ResourceLoader(services, settings, cwd, new()).FindAsync(problems, false, ct);
        if (rest is ["enable" or "disable", var kind, var name])
        {
            if (kind == "extensions" && name.StartsWith("builtin:")) { ResourceSwitch.Set(settings, scope, name, rest[0] == "enable"); Console.WriteLine($"{rest[0]}d {name}"); return 0; }
            var hit = items.FirstOrDefault(i => i.Kind == kind && (i.Path == AppPaths.Expand(name, cwd) || Path.GetFileNameWithoutExtension(i.Path) == name || Path.GetFileName(Path.GetDirectoryName(i.Path)) == name)) ?? throw new UsageException($"No {kind} entry matches {name}");
            ResourceSwitch.Set(settings, scope, hit, rest[0] == "enable");
            Console.WriteLine($"{rest[0]}d {AppPaths.Display(hit.Path)}"); return 0;
        }
        if (rest.Count > 0) throw new UsageException("Usage: tausharp config [-l] [enable|disable <kind> <path>]");
        var off = settings.List("extensions");
        if (!Console.IsInputRedirected && !Console.IsOutputRedirected)
        {
            foreach (var p in problems) Console.Error.WriteLine(p);
            var builtIns = services.BuiltIns.Select(b => "builtin:" + b.Name).ToList();
            await Interactive.StartDialogs.ToggleAsync(services, settings, scope == SettingsScope.Project ? "Resources of this project" : "Resources",
                [.. builtIns.Select(b => ("extensions", b, !off.Contains("-" + b))), .. items.Select(i => (i.Kind, $"{AppPaths.Display(i.Path)}  ({i.Source.Package ?? i.Source.Scope})", i.Enabled))],
                (n, on) => { if (n < builtIns.Count) ResourceSwitch.Set(settings, scope, builtIns[n], on); else ResourceSwitch.Set(settings, scope, items[n - builtIns.Count], on); return on; });
            return 0;
        }
        Console.WriteLine("extensions");
        foreach (var b in services.BuiltIns) Console.WriteLine($"  [{(off.Contains("-builtin:" + b.Name) ? ' ' : 'x')}] builtin:{b.Name}");
        foreach (var g in items.GroupBy(i => i.Kind))
        {
            if (g.Key != "extensions") Console.WriteLine(g.Key);
            foreach (var i in g) Console.WriteLine($"  [{(i.Enabled ? 'x' : ' ')}] {AppPaths.Display(i.Path)}  ({i.Source.Package ?? i.Source.Scope})");
        }
        foreach (var p in problems) Console.Error.WriteLine(p);
        return 0;
    }

    // ---- Credentials ----

    async Task<int> AuthAsync(List<string> rest, CancellationToken ct)
    {
        var action = rest.FirstOrDefault() ?? throw new UsageException(Help("auth"));
        rest.RemoveAt(0);
        string? Option(string n) { var i = rest.IndexOf(n); if (i < 0) return null; if (i + 1 >= rest.Count) throw new UsageException($"{n} needs a value"); var v = rest[i + 1]; rest.RemoveRange(i, 2); return v; }
        var models = services.Models;
        if (action is "login" or "logout")
        {
            var key = rest.Remove("--api-key"); var noBrowser = rest.Remove("--no-browser");
            if (rest.Count != 1) throw new UsageException(Help("auth"));
            var provider = models.ProviderIds.FirstOrDefault(p => p.Equals(rest[0], StringComparison.OrdinalIgnoreCase)) ?? throw new UsageException($"Unknown provider: {rest[0]}");
            if (action == "logout") { await models.Credentials.DeleteAsync(provider, ct); Console.WriteLine($"Removed stored credentials of {models.ProviderName(provider)}."); return 0; }
            if (Console.IsInputRedirected) throw new UsageException("tausharp auth login needs an interactive terminal");
            if (key && noBrowser) throw new UsageException("--api-key cannot be combined with --no-browser");
            await Login.RunAsync(models, provider, key, new ConsoleLogin(!noBrowser), ct);
            Console.WriteLine($"Signed in to {models.ProviderName(provider)}.");
            return 0;
        }
        var (id, model, expiry) = (Option("--provider"), Option("--model"), Option("--min-expiry"));
        var (json, show, noRefresh) = (rest.Remove("--json"), rest.Remove("--credentials"), rest.Remove("--no-refresh"));
        if (action is not ("check" or "print-api-key" or "print-bearer-token") || rest.Count > 0 || id is null && model is null) throw new UsageException(Help("auth"));
        if (model is not null)
        {
            var r = ModelResolver.ForCommandLine(models, model, id, null, false);
            if (r.Model is null) { Console.Error.WriteLine(r.Error); return 2; }
            id = r.Model.Provider;
        }
        if (!models.ProviderIds.Contains(id!)) { Console.Error.WriteLine($"Unknown provider: {id}"); return 2; }
        var stored = models.Credentials.Get(id!);
        RequestAuth? auth = null; string? problem = null;
        try { if (!(noRefresh && stored is { Type: "oauth" } && stored.Expires < DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())) auth = await models.ResolveAuthAsync(id!, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { problem = e.Message; }
        var ready = auth is not null;
        if (action == "check")
        {
            var status = ready ? "ready" : problem is not null ? "invalid" : "not_ready";
            if (json) { var o = new JsonObject { ["status"] = status, ["provider"] = id, ["source"] = models.AuthSource(id!), ["type"] = stored?.Type }; if (problem is not null) o["error"] = problem; if (show && ready) o["credential"] = auth!.ApiKey; Console.WriteLine(o.ToJsonString(Json.Indented)); }
            else { Console.WriteLine(status); if (show && ready) Console.WriteLine(auth!.ApiKey); if (problem is not null) Console.Error.WriteLine(problem); }
            return ready ? 0 : problem is not null ? 2 : 1;
        }
        if (!ready || auth!.ApiKey is null) { Console.Error.WriteLine(problem ?? $"No credentials for {id}"); return 1; }
        if (action == "print-bearer-token")
        {
            stored = models.Credentials.Get(id!);
            if (stored is not { Type: "oauth" }) { Console.Error.WriteLine($"{id} does not use an account sign-in"); return 1; }
            if (expiry is not null && stored.Expires is { } at && DateTimeOffset.FromUnixTimeMilliseconds(at) - DateTimeOffset.UtcNow < Duration(expiry)) { Console.Error.WriteLine($"The token expires in less than {expiry}"); return 1; }
        }
        Console.WriteLine(auth.ApiKey);
        return 0;
    }

    static TimeSpan Duration(string s)
    {
        var unit = s.EndsWith("ms") ? "ms" : s[^1..];
        if (!double.TryParse(s[..^unit.Length], CultureInfo.InvariantCulture, out var n)) throw new UsageException($"Invalid duration: {s}");
        return unit switch { "ms" => TimeSpan.FromMilliseconds(n), "s" => TimeSpan.FromSeconds(n), "m" => TimeSpan.FromMinutes(n), "h" => TimeSpan.FromHours(n), _ => throw new UsageException($"Invalid duration: {s}") };
    }
}

sealed class CliContext(AgentServices services, string cwd, bool trusted) : ICliContext
{
    public string Cwd => cwd;
    public string AgentDir => services.AgentDir;
    public string ProjectConfigDir => AppPaths.ProjectDir(cwd);
    public bool IsProjectTrusted => trusted;
    public bool IsInteractive => !Console.IsInputRedirected && !Console.IsOutputRedirected;
    public ICredentialStore Credentials => services.Models.Credentials;
    public async Task<string?> GetApiKeyAsync(string provider, CancellationToken ct) => (await services.Models.ResolveAuthAsync(provider, ct))?.ApiKey;
    public TextWriter Out => Console.Out;
    public TextWriter Error => Console.Error;
}
