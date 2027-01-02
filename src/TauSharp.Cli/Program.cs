using System.Text;
using TauSharp.Ai;
using TauSharp.Cli.Interactive;
using TauSharp.CodingAgent;
using TauSharp.Extensibility;
using TauSharp.Hosting;

namespace TauSharp.Cli;

static class Program
{
    static async Task<int> Main(string[] argv)
    {
        // Redirected output is read by programs, which expect UTF-8 without a byte order mark.
        if (Console.IsOutputRedirected) Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
        if (argv is [Installation.ApplyArgument, ..]) return await Installation.RunApplyAsync(argv);
        using var stop = new CancellationTokenSource();
        try { return await RunAsync(argv.ToList(), stop); }
        catch (UsageException e) { Console.Error.WriteLine(e.Message); return 2; }
        catch (OperationCanceledException) { return 130; }
        catch (Exception e) when (!AppPaths.EnvFlag("DEBUG")) { Console.Error.WriteLine("Error: " + e.Message); return 1; }
    }

    static async Task<int> RunAsync(List<string> argv, CancellationTokenSource stop)
    {
        // The configuration directory also applies to commands, so take it out first.
        for (var i = 0; i < argv.Count && argv[i] != "--"; i++)
        {
            if (argv[i] == "--agent-dir" && i + 1 < argv.Count) { SetAgentDir(argv[i + 1]); argv.RemoveRange(i, 2); break; }
            if (argv[i].StartsWith("--agent-dir=")) { SetAgentDir(argv[i][12..]); argv.RemoveAt(i); break; }
        }
        static void SetAgentDir(string d) => Environment.SetEnvironmentVariable(AppPaths.EnvPrefix + "AGENT_DIR", Path.GetFullPath(d));
        if (argv is ["--version" or "-v"]) { Console.WriteLine(AppPaths.Version); return 0; }

        var cwd = Environment.CurrentDirectory;
        await using var services = Host.CreateServices();
        services.Log?.CaptureCrashes();
        var commands = new Commands(services, cwd);
        using (OnInterrupt(stop)) if (await commands.RunAsync(argv, stop.Token) is { } code) return code;

        var a = Args.Parse(argv);
        if (a.Version) { Console.WriteLine(AppPaths.Version); return 0; }
        if (a.Offline) Environment.SetEnvironmentVariable(AppPaths.EnvPrefix + "OFFLINE", "1");
        if (a.Export is not null)
        {
            Console.WriteLine(SessionExport.Write(SessionStore.Open(AppPaths.Expand(a.Export, cwd)), a.ExportTo, cwd)); return 0;
        }

        var interactive = a.Mode is null or "text" && !a.Print && !Console.IsInputRedirected && !Console.IsOutputRedirected;
        var mode = interactive ? RunMode.Interactive : a.Mode switch { "json" => RunMode.Json, "rpc" => RunMode.Rpc, _ => RunMode.Print };
        // Protocol modes own the output; anything else that writes to the console goes to the error stream.
        var output = Console.OpenStandardOutput();
        if (mode is RunMode.Json or RunMode.Rpc) Console.SetOut(Console.Error);

        var user = new Settings(services.AgentDir, cwd, false);
        // Read before trust is decided, as sessions have to be found first.
        var sessionDir = a.SessionDir ?? AppPaths.Env("SESSION_DIR") ?? new Settings(services.AgentDir, cwd, true).Str("sessionDir");
        if (sessionDir is not null) sessionDir = AppPaths.Expand(sessionDir, cwd);
        SessionStore store;
        if (interactive && a is { Resume: true, Help: false, ListModels: false })
        {
            if (await StartDialogs.SessionAsync(services, user, sessionDir ?? SessionStore.DirectoryFor(cwd, services.AgentDir), cwd) is not { } picked) return 0;
            store = await OpenPickedAsync(picked.Path);
        }
        else if (interactive && a is { Session: { } wanted, Help: false, ListModels: false } && FindSession(wanted, services, sessionDir ?? SessionStore.DirectoryFor(cwd, services.AgentDir), cwd) is (var found, true))
        {
            if (!await StartDialogs.ConfirmAsync(services, user, "This session belongs to another directory. Copy it to this one?")) return 0;
            store = SessionStore.ForkFrom(found, cwd, sessionDir ?? SessionStore.DirectoryFor(cwd, services.AgentDir));
        }
        else store = OpenStore(a, services, cwd, sessionDir);
        // A picked session continues where it was made; its directory may be gone by now.
        async Task<SessionStore> OpenPickedAsync(string path)
        {
            var s = SessionStore.Open(path, sessionDir);
            if (Directory.Exists(s.Cwd)) return s;
            if (!await StartDialogs.ConfirmAsync(services, user, $"The directory of this session no longer exists:\n{s.Cwd}\n\nContinue in {AppPaths.Display(cwd)}?")) throw new OperationCanceledException();
            return SessionStore.ForkFrom(path, cwd, sessionDir ?? SessionStore.DirectoryFor(cwd, services.AgentDir));
        }

        var flags = new Dictionary<string, object?>();
        foreach (var (k, (inline, next)) in a.Unknown) flags[k] = inline ?? (next is { } n ? a.Messages[n] : (object)true);
        var warned = new List<string>();
        var (model, thinking) = ((Model?)null, a.Thinking);
        var options = new RuntimeOptions
        {
            Cwd = cwd, SessionDir = sessionDir, Mode = mode, Trust = a.Approve, AskTrust = interactive ? dir => InteractiveApp.AskTrustAsync(services, user, dir) : null, Flags = flags,
            Tools = new(a.Tools, a.ExcludeTools, a.NoBuiltInTools, a.NoTools),
            Resources = new()
            {
                Extensions = a.Extensions, Skills = a.Skills, Prompts = a.Prompts, Themes = a.Themes, NoExtensions = a.NoExtensions, NoSkills = a.NoSkills, NoPrompts = a.NoPrompts, NoThemes = a.NoThemes, NoContextFiles = a.NoContextFiles,
                WithoutBuiltIns = a.NoMcp ? ["mcp"] : [], SystemPrompt = a.SystemPrompt, AppendSystemPrompt = a.AppendSystemPrompt, BaseDir = cwd,
            },
            Configure = s => { if (a.UseTheme is not null) s.Override("theme", a.UseTheme); if (a.TuiMode is not null) s.Override("tuiMode", a.TuiMode); if (a.Verbose) s.Override("quietStartup", false); },
            Select = (settings, session) =>
            {
                // Extensions have registered their providers by now.
                var models = services.Models; var scope = new List<ScopedModel>();
                if ((a.Models ?? settings.List("enabledModels")) is { Count: > 0 } patterns)
                {
                    (scope, var warnings) = ModelResolver.Scope(patterns, a.ApiKey is null ? models.Available : models.All);
                    if (a.Models is not null) warned.AddRange(warnings);
                }
                if (a.Model is not null)
                {
                    var r = ModelResolver.ForCommandLine(models, a.Model, a.Provider, a.Thinking, a.ApiKey is not null);
                    if (r.Model is null) throw new UsageException(r.Error ?? $"Model not found: {a.Model}");
                    if (r.Warning is not null) warned.Add(r.Warning);
                    (model, thinking) = (r.Model, a.Thinking ?? r.Thinking);
                }
                if (a.ApiKey is not null) foreach (var p in (model is not null ? [model.Provider] : scope.Select(s => s.Model.Provider)).Distinct().ToList()) models.SetKeyOverride(p, a.ApiKey);
                return new(scope, model, thinking);
            },
        };

        await using var runtime = await AgentRuntime.CreateAsync(services, options, store);
        ApplyFlags(a, runtime.Session, flags);
        if (a.Help) { Console.WriteLine(Help(commands, runtime.Session)); return 0; }
        warned.AddRange(runtime.Session.Resources.Diagnostics.Concat(runtime.Session.Extensions.Errors).Select(d => d.ToString()!));
        warned.AddRange(services.Models.Errors);
        if (!interactive || a.ListModels) foreach (var w in warned) Console.Error.WriteLine("Warning: " + w);
        if (a.ListModels) return ListModels(services.Models, a.Search);
        if (a.Name is not null) runtime.Session.Name = a.Name;
        // The other modes end with their prompt.
        if (mode is RunMode.Interactive or RunMode.Rpc) services.Start();

        if (interactive)
        {
            using var ended = OnInterrupt(stop);
            stop.Token.Register(() => runtime.Shutdown());
            await InteractiveApp.RunAsync(runtime, new(AppPaths.Version, await PromptsAsync(a, cwd), warned, a.Verbose));
            return 0;
        }

        using var signals = OnInterrupt(stop);
        stop.Token.Register(() => { runtime.Shutdown(); _ = runtime.Session.AbortAsync(); });
        if (mode == RunMode.Rpc) { await RpcMode.RunAsync(runtime, Console.OpenStandardInput(), output); return 0; }
        var prompts = await PromptsAsync(a, cwd);
        if (prompts.Count == 0) throw new UsageException("No prompt given. Pass a message, @file or piped input.");
        var result = await OneShot.RunAsync(runtime, prompts, mode == RunMode.Json, Console.Out, Console.Error, output);
        return stop.IsCancellationRequested ? 130 : result;
    }

    /// <summary>The first interrupt ends the program in order; a second one kills it.</summary>
    static IDisposable OnInterrupt(CancellationTokenSource stop)
    {
        void Handle(System.Runtime.InteropServices.PosixSignalContext c) { if (stop.IsCancellationRequested) return; c.Cancel = true; stop.Cancel(); }
        return new Many([.. new[] { System.Runtime.InteropServices.PosixSignal.SIGINT, System.Runtime.InteropServices.PosixSignal.SIGTERM, System.Runtime.InteropServices.PosixSignal.SIGHUP }.Select(s => System.Runtime.InteropServices.PosixSignalRegistration.Create(s, Handle))]);
    }
    sealed class Many(List<IDisposable> all) : IDisposable { public void Dispose() => all.ForEach(d => d.Dispose()); }

    static SessionStore OpenStore(Args a, AgentServices services, string cwd, string? sessionDir)
    {
        var dir = sessionDir ?? SessionStore.DirectoryFor(cwd, services.AgentDir);
        if (a.Fork is { } from) return SessionStore.ForkFrom(FindSession(from, services, dir, cwd).Path, cwd, dir, a.SessionId);
        if (a.NoSession || a.Help || a.ListModels) return SessionStore.InMemory(cwd, a.SessionId);
        if (a.Session is { } name)
        {
            var (path, elsewhere) = FindSession(name, services, dir, cwd);
            return elsewhere ? throw new UsageException($"Session {name} belongs to another directory. Use --fork {name} to copy it here, or --session with its file path.") : SessionStore.Open(path, sessionDir);
        }
        if (a.SessionId is { } id) return SessionStore.List(dir, cwd).FirstOrDefault(s => s.Id == id) is { } hit ? SessionStore.Open(hit.Path, dir) : SessionStore.Create(cwd, dir, id);
        if (a.Resume) throw new UsageException("--resume needs a terminal. Use --continue or --session <id>.");
        return a.Continue ? SessionStore.ContinueRecent(cwd, dir) : SessionStore.Create(cwd, dir);
    }

    internal static (string Path, bool Elsewhere) FindSession(string name, AgentServices services, string dir, string cwd)
    {
        if (name.Contains('/') || name.Contains('\\') || name.EndsWith(".jsonl"))
        {
            var p = AppPaths.Expand(name, cwd);
            return File.Exists(p) ? (p, false) : throw new UsageException($"Session file not found: {name}");
        }
        foreach (var (list, elsewhere) in new[] { (SessionStore.List(dir, cwd), false), (SessionStore.ListAll(services.AgentDir), true) })
        {
            if (list.FirstOrDefault(s => s.Id == name) is { } exact) return (exact.Path, elsewhere);
            var hits = list.Where(s => s.Id.StartsWith(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count > 1) throw new UsageException($"Several sessions start with {name}: {string.Join(", ", hits.Take(5).Select(h => h.Id))}");
            if (hits.Count == 1) return (hits[0].Path, elsewhere);
        }
        throw new UsageException($"No session matches {name}");
    }

    /// <summary>Checks options that no built-in one matched, now that extensions have registered theirs.</summary>
    static void ApplyFlags(Args a, AgentSession s, Dictionary<string, object?> flags)
    {
        foreach (var (k, (inline, next)) in a.Unknown)
        {
            if (!s.Extensions.Flags.TryGetValue(k, out var f)) throw new UsageException($"Unknown option: --{k}");
            if (f.Type == FlagType.Boolean) flags[k] = inline is null or "true" or "1"; // A following word was a message.
            else { flags[k] = inline ?? (next is { } n ? a.Messages[n] : throw new UsageException($"--{k} needs a value")); if (next is { } m) a.Messages[m] = null; }
        }
    }

    static string Help(Commands commands, AgentSession s)
    {
        var extra = string.Concat(commands.ExtensionCommands().Select(c => $"  {c.Name,-26} {c.Description}\n"));
        var flags = s.Extensions.Flags.Values.ToList();
        return Args.Usage.Replace("{commands}\n", extra + "\n").Replace("{flags}", flags.Count == 0 ? "" : "\nFrom extensions:\n" + string.Join('\n', flags.Select(f => $"  {"--" + f.Name + (f.Type == FlagType.Boolean ? "" : " <value>"),-26} {f.Description}"))).TrimEnd();
    }

    static int ListModels(ModelRegistry models, string? search)
    {
        var words = search?.Split([' ', '/'], StringSplitOptions.RemoveEmptyEntries) ?? [];
        var all = models.Available.Where(m => words.All(w => m.Key.Contains(w, StringComparison.OrdinalIgnoreCase) || m.Name.Contains(w, StringComparison.OrdinalIgnoreCase))).OrderBy(m => m.Provider).ThenBy(m => m.Id).ToList();
        if (all.Count == 0) { Console.Error.WriteLine(search is null ? $"No models available. Sign in with: {AppPaths.AppName} auth login <provider>" : $"No available models match \"{search}\""); return search is null ? 1 : 0; }
        static string K(long n) => n >= 1_000_000 ? $"{n / 1_000_000.0:0.#}M" : $"{n / 1000}K";
        var (p, i) = (all.Max(m => m.Provider.Length), all.Max(m => m.Id.Length));
        Console.WriteLine($"{"provider".PadRight(p)}  {"model".PadRight(i)}  context  output  thinking  images");
        foreach (var m in all) Console.WriteLine($"{m.Provider.PadRight(p)}  {m.Id.PadRight(i)}  {K(m.ContextWindow),-7}  {K(m.MaxTokens),-6}  {(m.Reasoning ? "yes" : "no"),-8}  {(m.Input.Contains("image") ? "yes" : "no")}");
        return 0;
    }

    /// <summary>Piped input, then files, then the first message form the first prompt; more messages follow one by one.</summary>
    internal static async Task<List<PromptInput>> PromptsAsync(Args a, string cwd)
    {
        var text = new StringBuilder(); var images = new List<ImageContent>();
        if (Console.IsInputRedirected && await Console.In.ReadToEndAsync() is { } piped && piped.Trim().Length > 0) text.Append(piped.TrimEnd()).Append("\n\n");
        foreach (var f in a.Files)
        {
            var path = AppPaths.Expand(f, cwd);
            if (!File.Exists(path)) throw new UsageException($"File not found: {f}");
            var bytes = await File.ReadAllBytesAsync(path);
            if (bytes.Length == 0) continue;
            if (Images.Detect(bytes) is { } type) { images.Add(new(Convert.ToBase64String(bytes), type)); text.Append($"<file name=\"{path}\"></file>\n"); }
            else text.Append($"<file name=\"{path}\">\n{Encoding.UTF8.GetString(bytes)}\n</file>\n");
        }
        var messages = a.Messages.OfType<string>().ToList();
        var r = new List<PromptInput>();
        if (messages.Count > 0) { text.Append(messages[0]); messages.RemoveAt(0); }
        if (text.ToString().Trim().Length > 0 || images.Count > 0) r.Add(new(text.ToString(), images));
        r.AddRange(messages.Select(m => new PromptInput(m, [])));
        return r;
    }
}
