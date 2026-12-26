using System.Diagnostics;
using System.Text.Json.Nodes;
using TauSharp.Agent;
using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Extensibility;
using TauSharp.Tui;

namespace TauSharp.Cli.Interactive;

// Slash commands.
sealed partial class InteractiveApp
{
    static readonly (string Name, string? Hint, string Description)[] BuiltInCommands =
    [
        ("settings", null, "Open settings"), ("model", "[provider/model]", "Select a model"), ("thinking", "[level]", "Set the thinking level"), ("scoped-models", null, "Choose the models that ctrl+p cycles through"),
        ("export", "[path]", "Export the session as HTML, or as Markdown or JSONL when the path ends with .md or .jsonl"), ("import", "<path>", "Import a session file"), ("share", null, "Upload the session as a secret GitHub gist"), ("bug", "[description]", "Report a bug"),
        ("copy", null, "Copy the last answer"), ("name", "[name]", "Set the session's name"), ("session", null, "Show session information"), ("changelog", null, "Show what changed"), ("hotkeys", null, "Show all keyboard shortcuts"),
        ("fork", null, "Start a new session from an earlier message"), ("clone", null, "Copy the session at its current position"), ("tree", null, "Go to another point of the session"), ("trust", null, "Decide whether to trust this project"),
        ("login", "[provider]", "Sign in to a provider or enter an API key"), ("logout", null, "Remove a provider's credentials"), ("new", null, "Start a new session"), ("compact", "[instructions]", "Summarize the conversation to free context"),
        ("resume", null, "Open another session"), ("reload", null, "Reload settings, key bindings, extensions, skills, prompts and themes"), ("quit", null, "Quit"),
    ];

    void RefreshCommands()
    {
        var s = Session; var names = BuiltInCommands.Select(c => c.Name).ToHashSet();
        static AutocompleteItem Item(CommandCompletion c) => new(c.Value, c.Label ?? c.Value, c.Description);
        var all = BuiltInCommands.Select(c => new SlashCommand(c.Name, c.Description, c.Hint) { CompleteArguments = c.Name switch
        {
            "model" => (q, _) => Task.FromResult<IReadOnlyList<AutocompleteItem>?>([.. FuzzyMatcher.Filter(Models(), q, ModelText).Take(20).Select(m => new AutocompleteItem(m.Key, m.Id, m.Provider))]),
            "thinking" => (q, _) => Task.FromResult<IReadOnlyList<AutocompleteItem>?>([.. (Session.Model?.SupportedThinkingLevels ?? []).Select(l => l.Wire()).Where(l => l.StartsWith(q)).Select(l => new AutocompleteItem(l, l))]),
            "login" => (q, _) => Task.FromResult<IReadOnlyList<AutocompleteItem>?>([.. FuzzyMatcher.Filter(_runtime.Services.Models.ProviderIds, q, x => x).Take(20).Select(p => new AutocompleteItem(p, p, _runtime.Services.Models.ProviderName(p)))]),
            _ => null,
        } }).ToList();
        foreach (var c in s.Commands.Where(c => names.Add(c.Name)))
        {
            var extension = s.Extensions.Commands.GetValueOrDefault(c.Name)?.Definition;
            var hint = extension?.ArgumentHint ?? (c.Source == "prompt" ? s.Resources.Prompts.FirstOrDefault(p => p.Name == c.Name)?.ArgumentHint : null);
            all.Add(new(c.Name, c.Description, hint) { CompleteArguments = extension?.Complete is not { } complete ? null : async (q, ct) => [.. (await Task.Run(() => complete(q, ct), ct)).Select(Item)] });
        }
        IAutocompleteProvider provider = new CombinedAutocompleteProvider(all, s.Cwd, FindFilesAsync);
        foreach (var wrap in _autocomplete) try { provider = wrap(provider); } catch (Exception e) { Error("An extension's autocomplete provider failed: " + e.Message); }
        _editor.AutocompleteProvider = provider;
    }

    static Task<IReadOnlyList<FoundFile>> FindFilesAsync(FileSearchRequest r, CancellationToken ct) => Task.Run<IReadOnlyList<FoundFile>>(() =>
    {
        // Letters in order are enough here; the editor ranks the hits.
        static bool Has(string text, string q) { var i = 0; foreach (var c in text) if (i < q.Length && char.ToLowerInvariant(c) == char.ToLowerInvariant(q[i])) i++; return i == q.Length; }
        var close = new List<FoundFile>(); var far = new List<FoundFile>(); var seen = 0;
        foreach (var p in FileWalker.Walk(r.Root, true, ct))
        {
            if (++seen > 200_000 || close.Count >= r.MaxResults) break;
            var folder = p.EndsWith('/'); var path = folder ? p[..^1] : p;
            if (r.MaxDepth is { } d && path.Count(c => c == '/') >= d) continue;
            if (path.Contains(r.Query, StringComparison.OrdinalIgnoreCase)) close.Add(new(path, folder)); else if (far.Count < r.MaxResults && Has(path, r.Query)) far.Add(new(path, folder));
        }
        return [.. close.Concat(far).Take(r.MaxResults)];
    }, ct);

    async Task Run(Func<Task> command) { try { await command(); } catch (OperationCanceledException) { } catch (Exception e) { Error(e.Message); } }

    /// <summary>Runs a built-in command. False when the text is none.</summary>
    async Task<bool> CommandAsync(string text)
    {
        var i = text.IndexOfAny([' ', '\n']); var (name, args) = i < 0 ? (text[1..], "") : (text[1..i], text[(i + 1)..].Trim());
        switch (name)
        {
            case "settings": await SettingsCommand(); break;
            case "model": await ModelCommand(args); break;
            case "thinking": await ThinkingCommand(args); break;
            case "scoped-models": await ScopeCommand(); break;
            case "export": await ExportCommand(args); break;
            case "import": await ImportCommand(args); break;
            case "share": await ShareCommand(); break;
            case "bug": BugCommand(args); break;
            case "copy": await CopyCommand(); break;
            case "name":
                if (args.Length == 0) Status(Session.Name is { } n ? "Session name: " + n : "This session has no name. Use /name <name>.");
                else { Session.Name = args; Status("Session name: " + args); UpdateTitle(); }
                break;
            case "session": SessionCommand(); break;
            case "changelog": await ChangelogCommand(); break;
            case "hotkeys": HotkeysCommand(); break;
            case "fork": await ForkCommand(); break;
            case "clone": if (await Task.Run(_runtime.CloneAsync)) Status("Copied to a new session"); break;
            case "tree": await TreeCommand(null); break;
            case "trust": await TrustCommand(); break;
            case "login": await LoginCommand(args); break;
            case "logout": await LogoutCommand(); break;
            case "new": await NewCommand(); break;
            case "compact": await Task.Run(() => Session.CompactAsync(args.Length > 0 ? args : null)); break;
            case "resume": await ResumeCommand(); break;
            case "reload": await ReloadCommand(); break;
            case "quit" or "exit": await CloseAsync(); break;
            case "debug": WriteDebug(); break;
            default: return false;
        }
        return true;
    }

    async Task NewCommand() { if (await Task.Run(_runtime.NewSessionAsync)) Status("New session started"); }

    // ---- Models ----

    IReadOnlyList<Model> Models() => _runtime.Services.Models.Available;
    static string ModelText(Model m) => $"{m.Id} {m.Provider} {m.Key} {m.Name}";

    async Task ModelCommand(string text)
    {
        if (text.Length > 0)
        {
            var match = ModelResolver.Match(text, Models(), _runtime.Services.Models.HasAuth, fuzzy: false);
            if (match.Model is { } exact) { await Choose(exact, match.Thinking, false); return; }
        }
        var scoped = Session.ScopedModels.Count > 0; var scopeOnly = scoped;
        PickList<Model> list = null!; Panel panel = null!;
        var (picked, save) = await ShowAsync<(Model? Model, bool Save)>(done =>
        {
            list = new(_look, () => scopeOnly ? [.. Session.ScopedModels.Select(s => s.Model)] : [.. Models().OrderByDescending(m => m.Key == Session.Model?.Key).ThenBy(m => m.Provider, StringComparer.OrdinalIgnoreCase)], ModelText,
                (m, sel, _) => (sel ? _look.Accent(m.Id) : m.Id) + " " + _look.Muted($"[{m.Provider}]") + (m.Key == Session.Model?.Key ? _look.Fg("success", " ✓") : ""))
            {
                OnSelect = m => done((m, false)), OnCancel = () => done((null, false)), Empty = Models().Count == 0 ? "No models available. Use /login first." : "No matching models",
                Detail = m => _look.Muted($"{m.Name}  {Look.Tokens(m.ContextWindow)} context  ${m.Cost.Input:0.##}/${m.Cost.Output:0.##} per million tokens" + (m.Reasoning ? "  thinking" : "") + (m.SupportsImages ? "  images" : "")),
                Keys = (k, m) =>
                {
                    if (scoped && k.Is(TuiKeybindings.InputTab)) { scopeOnly = !scopeOnly; list.Refresh(); panel.Invalidate(); return true; }
                    if (m is not null && k.Is("app.models.save")) { done((m, true)); return true; }
                    return false;
                },
            };
            list.Query = text;
            return panel = new(_look, () => _look.Accent(_look.Bold("Select model")) + (scoped ? _look.Muted(scopeOnly ? "  scope (tab: all)" : "  all (tab: scope)") : ""), list, () => Dialogs.Keys(_look) + "  " + _look.Hint("app.models.save", "use and save as default"));
        });
        if (picked is not null) await Choose(picked, null, save);

        async Task Choose(Model m, ThinkingLevel? level, bool saveDefault)
        {
            await Task.Run(() => Session.SetModelAsync(m, level, saveDefault));
            Status($"Model: {m.Id}" + (saveDefault ? " (saved as default)" : ""));
        }
    }

    async Task ThinkingCommand(string text)
    {
        var levels = Session.Model?.SupportedThinkingLevels ?? [];
        if (levels.Count == 0) { Status("Current model does not support thinking"); return; }
        if (text.Length > 0)
        {
            if (!ThinkingLevels.TryParse(text, out var l) || !levels.Contains(l)) throw new ArgumentException($"Thinking level must be one of: {string.Join(", ", levels.Select(x => x.Wire()))}");
            Session.ThinkingLevel = l;
        }
        else
        {
            string Text(ThinkingLevel l) => l switch { ThinkingLevel.Off => "No reasoning", ThinkingLevel.Minimal => "Very brief reasoning", ThinkingLevel.Low => "Light reasoning", ThinkingLevel.Medium => "Moderate reasoning", ThinkingLevel.High => "Deep reasoning", ThinkingLevel.Xhigh => "Extra high reasoning", _ => "Maximum reasoning" };
            if (await PickAsync("Thinking level", [.. levels.Select(l => new Choice(l.Wire(), l.Wire(), Text(l)))], Session.ThinkingLevel.Wire()) is not { } c) return;
            ThinkingLevels.TryParse(c.Id, out var level); Session.ThinkingLevel = level;
        }
        Status("Thinking level: " + Session.ThinkingLevel.Wire()); UpdateBorder();
    }

    async Task ScopeCommand()
    {
        var all = Models(); var on = Session.ScopedModels.Select(s => s.Model.Key).ToList(); var thinking = Session.ScopedModels.ToDictionary(s => s.Model.Key, s => s.Thinking);
        PickList<Model> list = null!; Panel panel = null!; var saved = false;
        void Apply() { Session.ScopedModels = [.. on.Select(k => all.FirstOrDefault(m => m.Key == k)).OfType<Model>().Select(m => new ScopedModel(m, thinking.GetValueOrDefault(m.Key)))]; list.Refresh(); saved = false; panel.Invalidate(); }
        await ShowAsync<Choice>(done =>
        {
            list = new(_look, () => [.. on.Select(k => all.FirstOrDefault(m => m.Key == k)).OfType<Model>(), .. all.Where(m => !on.Contains(m.Key))], ModelText,
                (m, sel, _) => (on.Contains(m.Key) ? _look.Fg("success", "✓ ") : "  ") + (sel ? _look.Accent(m.Id) : m.Id) + " " + _look.Muted($"[{m.Provider}]"))
            {
                OnSelect = m => { if (!on.Remove(m.Key)) on.Add(m.Key); Apply(); list.Select(m); }, OnCancel = () => done(null),
                Keys = (k, m) =>
                {
                    var shown = list.Visible.Select(x => x.Key).ToList();
                    if (k.Is("app.models.enableAll")) on.AddRange(shown.Except(on).ToList());
                    else if (k.Is("app.models.clearAll")) on.RemoveAll(shown.Contains);
                    else if (m is not null && k.Is("app.models.toggleProvider")) { var own = all.Where(x => x.Provider == m.Provider).Select(x => x.Key).ToList(); if (own.All(on.Contains)) on.RemoveAll(own.Contains); else on.AddRange(own.Except(on).ToList()); }
                    else if (m is not null && (k.Is("app.models.reorderUp") || k.Is("app.models.reorderDown")))
                    { var at = on.IndexOf(m.Key); var to = at + (k.Is("app.models.reorderUp") ? -1 : 1); if (at >= 0 && to >= 0 && to < on.Count) (on[at], on[to]) = (on[to], on[at]); }
                    else if (k.Is("app.models.save")) { Settings.Set("enabledModels", on.Count > 0 ? new JsonArray([.. on.Select(x => JsonValue.Create(x))]) : null); saved = true; panel.Invalidate(); return true; }
                    else return false;
                    Apply(); if (m is not null) list.Select(m);
                    return true;
                },
            };
            return panel = new(_look, () => _look.Accent(_look.Bold("Models to cycle through")) + _look.Muted($"  {(on.Count == 0 ? "all" : on.Count.ToString())}" + (saved ? "  saved" : "")), list, () => string.Join("  ",
                _look.Hint(TuiKeybindings.SelectConfirm, "toggle"), _look.Hint("app.models.enableAll", "all"), _look.Hint("app.models.clearAll", "none"), _look.Hint("app.models.toggleProvider", "provider"), _look.Hint("app.models.reorderUp", "up"), _look.Hint("app.models.reorderDown", "down"), _look.Hint("app.models.save", "save"), _look.Hint(TuiKeybindings.SelectCancel, "close")));
        });
        BuildHeader();
    }

    // ---- Sign in ----

    async Task LoginCommand(string text)
    {
        var models = _runtime.Services.Models; string? provider = null; bool? key = null;
        if (text.Length > 0) provider = models.ProviderIds.FirstOrDefault(p => p.Equals(text, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException($"Unknown provider: {text}");
        if (provider is null)
        {
            if (await PickAsync("Sign in", [new("account", "Use an account or subscription"), new("key", "Use an API key"), new("local", "Connect a local server", "LM Studio, Ollama and others")]) is not { } how) return;
            key = how.Id != "account";
            var ids = models.ProviderIds.Where(p => how.Id == "account" ? models.GetOAuth(p) is not null : how.Id == "local" == (models.GetProvider(p)?.LocalServer is not null));
            string State(string p) => models.AuthSource(p) is { } source ? $"signed in ({source})" : "";
            if (await PickAsync("Provider", [.. ids.Select(p => new Choice(p, models.ProviderName(p), State(p))).OrderBy(c => c.Label, StringComparer.OrdinalIgnoreCase)], search: true) is not { } c) return;
            provider = c.Id;
        }
        else if (models.GetOAuth(provider) is { } flow)
        {
            if (await PickAsync($"Sign in to {models.ProviderName(provider)}", [new("account", flow.LoginLabel), new("key", "Use an API key")]) is not { } how) return;
            key = how.Id == "key";
        }
        var ui = new AppLogin(async (p, ct) => await await _ui.InvokeAsync(async () => p.Kind switch
            {
                LoginPromptKind.Select => (await PickAsync(p.Message, [.. p.Options!.Select(o => new Choice(o.Id, o.Label, o.Description))], ct: ct))?.Id,
                _ => await AskAsync(p.Message, null, p.Placeholder, p.Kind == LoginPromptKind.Secret, ct),
            }), t => _ui.Run(() => Add(new Note(_look, () => t))), t => _ui.Run(() => Status(t)));
        // Escape stops the login also while nothing is asked, for example while the browser is open.
        using var stop = new CancellationTokenSource();
        var login = Task.Run(() => Login.RunAsync(models, provider, key ?? true, ui, stop.Token));
        _ = login.ContinueWith(_ => { try { _ui.Post(() => waiting?.Invoke()); } catch (ObjectDisposedException) { } }, TaskScheduler.Default);
        await ShowAsync<Choice>(done =>
        {
            waiting = () => done(null); if (login.IsCompleted) done(null);
            return new Panel(_look, null, new Waiting(_look, $"Signing in to {models.ProviderName(provider)}...", () => { stop.Cancel(); done(null); }), () => _look.Hint(TuiKeybindings.SelectCancel, "cancel"));
        });
        waiting = null;
        await login;
        Status($"Signed in to {models.ProviderName(provider)}. Credentials are in {AppPaths.Display(Path.Combine(_runtime.Services.AgentDir, "auth.json"))}.");
        IReadOnlyDictionary<string, string>? errors = null;
        await Work(async () => errors = await models.RefreshAsync([provider]));
        if (models.GetProvider(provider)?.LocalServer is not null && errors?.GetValueOrDefault(provider) is { } problem) { Warn(problem); _footer.Changed(); return; }
        if (Session.Model is null || !models.HasAuth(Session.Model.Provider))
        {
            if (ModelResolver.Default(models, provider, null) is { } m && m.Provider == provider) { await Task.Run(() => Session.SetModelAsync(m)); Status($"Signed in to {models.ProviderName(provider)}. Model: {m.Id}"); }
            else Status($"Signed in to {models.ProviderName(provider)}. Use /model to choose a model.");
        }
        _footer.Changed();
    }
    Action? waiting;

    sealed class Waiting(Look look, string text, Action cancel) : IFocusable
    {
        public bool Focused { get; set; }
        public bool HandleKey(KeyEvent k) { if (!k.Is(TuiKeybindings.SelectCancel)) return false; cancel(); return true; }
        public IReadOnlyList<string> Render(int width) => new Text(look.Muted(text), 1, 0).Render(width);
    }

    async Task LogoutCommand()
    {
        var models = _runtime.Services.Models; var stored = new List<string>();
        foreach (var p in models.ProviderIds) if (models.Credentials.Get(p) is not null) stored.Add(p);
        if (stored.Count == 0) { Status("No stored credentials. Keys from environment variables and models.json are not managed here."); return; }
        if (await PickAsync("Remove credentials", [.. stored.Select(p => new Choice(p, models.ProviderName(p)))]) is not { } c) return;
        await Task.Run(() => models.Credentials.DeleteAsync(c.Id));
        Status($"Removed the credentials of {c.Label}" + (models.HasAuth(c.Id) ? ". It is still available through " + models.AuthSource(c.Id) : ""));
    }

    // ---- Sessions ----

    async Task ResumeCommand()
    {
        var s = await ShowAsync<SessionSummary>(done => new SessionPicker(_look, _ui, _tui.RequestRender, all => LoadSessions(_runtime, all), Session.SessionFile, _terminal.Rows, done));
        if (s is null || s.Path == Session.SessionFile) return;
        if (await Task.Run(() => _runtime.SwitchSessionAsync(s.Path))) Status("Resumed session");
    }
    static List<SessionSummary> LoadSessions(AgentRuntime r, bool all) => all ? SessionStore.ListAll(r.Services.AgentDir) : SessionStore.List(r.SessionDirFor(r.Session.Cwd), r.Session.Cwd);

    async Task ForkCommand()
    {
        var messages = Session.UserMessages;
        if (messages.Count == 0) { Status("No messages to fork from"); return; }
        if (await PickAsync("Fork from a message", [.. messages.Select(m => new Choice(m.Id, AnsiText.ReplaceControlCharacters(m.Text.ReplaceLineEndings(" "))))], messages[^1].Id, search: false) is not { } c) return;
        if (!await Task.Run(() => _runtime.ForkAsync(c.Id))) return;
        _editor.SetText(_runtime.ForkedText ?? ""); Status("Forked to a new session");
    }

    async Task TreeCommand(string? selected)
    {
        if (Session.Store.Entries.Count == 0) { Status("The session is empty"); return; }
        if (Session.IsStreaming) { Status("Wait until the agent has finished, or stop it first"); return; }
        while (await ShowAsync<SessionEntry>(done => new TreePicker(_look, Session, _terminal.Rows, (title, value) => AskAsync(title, value), t => _ = CopyAsync(t), selected, done)) is { } entry)
        {
            selected = entry.Id;
            var target = entry.Message is UserMessage or CustomMessage ? entry.ParentId : entry.Id;
            if (entry.Id == Session.Store.LeafId && entry.Message is not UserMessage) { Status("Already at this point"); return; }
            var keep = target is null ? [] : Session.Store.Branch(target).Select(e => e.Id).ToHashSet();
            var leaves = Session.Store.Branch().Any(e => !keep.Contains(e.Id) && e.Id != entry.Id && e.Message is not (null or SystemMessage));
            var (summarize, instructions) = (false, (string?)null);
            if (leaves && !Settings.Bool("branchSummary.skipPrompt"))
            {
                if (await PickAsync("Summarize the branch that you leave?", [new("no", "No summary"), new("yes", "Summarize"), new("own", "Summarize with own instructions")]) is not { } c) continue;
                summarize = c.Id != "no";
                if (c.Id == "own") { instructions = await AskAsync("Instructions for the summary"); if (instructions is null) continue; }
            }
            if (summarize) StartLoader($"Summarizing branch... ({AppKeys.Text("app.interrupt")} to cancel)");
            try
            {
                var r = await Task.Run(() => Session.NavigateTreeAsync(entry.Id, summarize, instructions));
                if (!r.Done) { Status("Cancelled"); return; }
                if (r.EditorText is { } t && _editor.GetText().Trim().Length == 0) _editor.SetText(t);
                Status("Continued at the selected point");
            }
            finally { if (summarize) StopLoader(); }
            return;
        }
    }

    async Task ReloadCommand()
    {
        if (Session.IsStreaming || Session.IsCompacting) { Warn("Wait until the agent has finished before reloading"); return; }
        Working("Reloading...");
        try
        {
            await Task.Run(_runtime.ReloadAsync);
            var problems = AppKeys.Load(_runtime.Services.AgentDir);
            _look.Read(Settings); await ApplyThemeAsync(); BuildHeader(); RefreshCommands();
            foreach (var p in problems.Concat(Settings.Errors)) Warn(p);
        }
        finally { StopLoader(); }
        Status("Reloaded settings, key bindings, extensions, skills, prompts and themes");
    }

    async Task TrustCommand()
    {
        var store = new TrustStore(_runtime.Services.AgentDir); var cwd = Session.Cwd; var saved = store.Get(cwd);
        if (await PickAsync($"Trust {AppPaths.Display(cwd)}?\n{_look.Muted($"Now: {(Settings.ProjectTrusted ? "trusted" : "not trusted")}, saved: {(saved is null ? "nothing" : saved.Value ? "trusted" : "not trusted")}")}", TrustPrompt.Choices(cwd, false)) is not { } c) return;
        TrustPrompt.Save(store, cwd, c.Id);
        Status("Saved. It applies when TauSharp starts again.");
    }

    // ---- Export ----

    static string? OnePath(string args) => args.Length == 0 ? null : args[0] is '"' or '\'' ? PromptTemplates.SplitArgs(args).FirstOrDefault() : args;

    async Task ExportCommand(string args)
    {
        var path = OnePath(args); var s = Session;
        Status("Session exported to: " + await Task.Run(() => SessionExport.Write(s, path)));
    }

    async Task ImportCommand(string args)
    {
        if (OnePath(args) is not { } p) throw new ArgumentException("Usage: /import <path.jsonl>");
        var path = AppPaths.Expand(p, Session.Cwd);
        if (!File.Exists(path)) throw new FileNotFoundException($"File not found: {path}");
        if (await PickAsync("Replace the open session with the imported one?", [new("yes", "Yes"), new("no", "No")]) is not { Id: "yes" }) return;
        if (await Task.Run(() => _runtime.ImportAsync(path))) Status("Imported " + path);
    }

    async Task ShareCommand()
    {
        var s = Session; var file = Path.Combine(Path.GetTempPath(), $"tausharp-session-{s.SessionId}.html");
        Working("Creating gist...");
        try
        {
            await Task.Run(() => SessionExport.Write(s, file));
            ProcessStartInfo start = new("gh", ["gist", "create", "--public=false", file]) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(start)!;
            p.StandardInput.Close();
            var (output, error) = (p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync());
            await p.WaitForExitAsync();
            if (p.ExitCode != 0) throw new InvalidOperationException("Could not create the gist: " + (await error).Trim());
            var url = (await output).Trim().Split('\n')[^1];
            Add(new Note(_look, () => $"Secret gist: {url}\n" + _look.Muted("Anyone with this address can read the session. Download the file and open it in a browser to view it.")));
        }
        catch (System.ComponentModel.Win32Exception) { throw new InvalidOperationException("Sharing needs the GitHub CLI. Install it from https://cli.github.com and run: gh auth login"); }
        finally { StopLoader(); try { File.Delete(file); } catch (IOException) { } }
    }

    void BugCommand(string text)
    {
        var body = $"{text}\n\n---\nTauSharp {_start.Version}\n{System.Runtime.InteropServices.RuntimeInformation.OSDescription} {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}\n.NET {Environment.Version}\nTerminal: {Environment.GetEnvironmentVariable("TERM_PROGRAM") ?? Environment.GetEnvironmentVariable("TERM") ?? "unknown"}, {_terminal.Columns}x{_terminal.Rows}\nModel: {Session.Model?.Key ?? "none"}";
        var url = $"https://github.com/{Updates.Repository}/issues/new?title={Uri.EscapeDataString(text.Split('\n')[0])}&body={Uri.EscapeDataString(body)}";
        var opened = OpenUrl(url);
        Add(new Note(_look, () => (opened ? "Opened a new issue in the browser. " : "Open this page to report the bug: " + url + "\n") + _look.Muted("Nothing from the conversation is in it. Attach /export output yourself if it helps.")));
    }

    async Task CopyCommand()
    {
        if (_tui is AltScreenTui { HasSelection: true } screen) { await screen.CopySelectionAsync(); return; }
        if (Session.LastAssistantText is not { } t) { Status("No answer to copy yet"); return; }
        await CopyAsync(t);
    }
    async Task CopyAsync(string text)
    {
        var problem = await Task.Run(() => Clipboard.CopyAsync(text, s => _ui.Post(() => _terminal.Write(s))));
        if (problem is not null) Error(problem); else if (_tui is AltScreenTui screen) screen.Flash("Copied"); else Status("Copied to clipboard");
    }

    // ---- Information ----

    void SessionCommand()
    {
        var s = Session; var x = s.Stats(); var u = x.Usage; var c = s.GetContextUsage();
        string L(string name, string value) => _look.Dim(name + ": ") + value;
        var parent = s.Store.ParentSession;
        Add(new Note(_look, () => string.Join('\n', new[]
        {
            _look.Bold("Session"), s.Name is { } n ? L("Name", n) : null, L("File", s.SessionFile ?? "in memory"), L("ID", s.SessionId), parent is null ? null : L("Forked from", parent), "",
            _look.Bold("Messages"), L("User", $"{x.UserMessages}"), L("Assistant", $"{x.AssistantMessages}"), L("Tool calls", $"{x.ToolCalls}"), L("Tool results", $"{x.ToolResults}"), L("Total", $"{x.TotalMessages}"), "",
            _look.Bold("Tokens"), L("Input", $"{u.Input:N0}"), L("Output", $"{u.Output:N0}"), u.CacheRead > 0 ? L("Cache read", $"{u.CacheRead:N0}") : null, u.CacheWrite > 0 ? L("Cache write", $"{u.CacheWrite:N0}") : null,
            c is null ? null : L("Context", c.Tokens is null ? "unknown until the next answer" : $"{c.Tokens:N0} of {c.ContextWindow:N0} ({c.Percent:0.0}%)"), L("Cache warming", s.CacheWarmingStatus), u.Cost.Total > 0 ? L("Cost", $"${u.Cost.Total:0.0000}") : null,
        }.OfType<string>())));
    }

    async Task ChangelogCommand()
    {
        var file = Path.Combine(AppPaths.DocsDir, "changelog.md");
        var text = File.Exists(file) ? await File.ReadAllTextAsync(file) : "No changelog in this build.";
        Add(new Spacer(1)); Add(_look.Markdown(text, 1));
    }

    void HotkeysCommand()
    {
        var k = Keybindings.Current; var text = new System.Text.StringBuilder();
        void Section(string title, Func<string, bool> of)
        {
            text.Append($"**{title}**\n\n| Key | Action |\n|---|---|\n");
            foreach (var (id, d) in k.Definitions.Where(d => of(d.Key))) if (AppKeys.Text(id) is { Length: > 0 } keys) text.Append($"| `{keys}` | {d.Description} |\n");
            text.Append('\n');
        }
        Section("Editing", id => id.StartsWith("tui.editor.") || id.StartsWith("tui.input."));
        Section("Application", id => id.StartsWith("app.") && !id.StartsWith("app.tree.") && !id.StartsWith("app.models.") && !id.StartsWith("app.session.") || id is "app.session.new" or "app.session.tree" or "app.session.fork" or "app.session.resume");
        if (_scroll is not null) Section("Transcript", id => id.StartsWith("tui.altScreen."));
        if (Session.Extensions.Shortcuts.Count > 0) { text.Append("**Extensions**\n\n| Key | Action |\n|---|---|\n"); foreach (var s in Session.Extensions.Shortcuts.Values) text.Append($"| `{s.Key}` | {s.Description} |\n"); text.Append('\n'); }
        text.Append($"Change keys in `{AppPaths.Display(Path.Combine(_runtime.Services.AgentDir, "keybindings.json"))}`.");
        Add(new Spacer(1)); Add(_look.Markdown(text.ToString(), 1));
    }

    // ---- Settings ----

    async Task SettingsCommand()
    {
        var s = Settings;
        static SettingItem Item(string id, string label, string description, string value, params string[] values) => new(id, label, value) { Description = description, Values = values };
        SettingItem Flag(string id, string label, string description, bool standard = false) => Item(id, label, description, s.Bool(id, standard) ? "true" : "false", "true", "false");
        IComponent Sub(string title, IReadOnlyList<Choice> choices, string current, CloseSubmenu close, Action<Choice>? preview = null, Action? undo = null) =>
            Dialogs.Pick(_look, title, choices, c => { if (c is null) undo?.Invoke(); close(c?.Id); }, current, preview: preview);
        var themes = new[] { "system" }.Concat(Session.Resources.Themes.Select(t => t.Name)).Select(n => new Choice(n, n)).ToList();
        var items = new List<SettingItem>
        {
            Flag("compaction.enabled", "Auto-compact", "Summarize the conversation when the context is almost full", true),
            new("theme", "Theme", s.Str("theme", "system")) { Description = "Colors. \"system\" follows the terminal", Submenu = (v, close) => Sub("Theme", themes, v, close, c => SetTheme(c.Id), () => SetTheme(s.Str("theme", "system"))) },
            new("thinking", "Thinking level", Session.ThinkingLevel.Wire()) { Description = "How much the model reasons before it answers", Submenu = (v, close) => Sub("Thinking level", [.. (Session.Model?.SupportedThinkingLevels ?? []).Select(l => new Choice(l.Wire(), l.Wire()))], v, close) },
            Item("tuiMode", "Screen mode", "fullscreen: own scrolling and selection. regular: the terminal's scrollback", _scroll is null ? "regular" : "fullscreen", "fullscreen", "regular"),
            Item("steeringMode", "Steering mode", "Deliver messages sent while the agent works one by one or all at once", s.Str("steeringMode", "one-at-a-time"), "one-at-a-time", "all"),
            Item("followUpMode", "Follow-up mode", "Deliver follow-up messages one by one or all at once", s.Str("followUpMode", "one-at-a-time"), "one-at-a-time", "all"),
            Flag("hideThinkingBlock", "Hide thinking", "Hide thinking blocks in answers"),
            Flag("terminal.showImages", "Show images", "Show images in terminals that can", true),
            Item("terminal.imageWidthCells", "Image width", "Width of images in terminal cells", s.Int("terminal.imageWidthCells", 60).ToString(), "40", "60", "80", "100", "120"),
            Flag("images.autoResize", "Resize images", "Shrink large images before they are sent", true),
            Flag("images.blockImages", "Block images", "Never send images to a model"),
            Item("doubleEscapeAction", "Double escape", "What pressing escape twice in an empty editor does", s.Str("doubleEscapeAction", "tree"), "tree", "fork", "none"),
            Item("treeFilterMode", "Tree filter", "What /tree shows first", s.Str("treeFilterMode", "default"), "default", "no-tools", "user-only", "labeled-only", "all"),
            Item("cacheWarming", "Cache warming", "Keep the provider's prompt cache alive between requests", s.Str("cacheWarming", "idle"), "off", "streaming", "idle"),
            Item("defaultProjectTrust", "Project trust", "What to do with settings and extensions of a new project", s.Str("defaultProjectTrust", "ask"), "ask", "always", "never"),
            Item("quietStartup", "Quiet startup", "true hides the header, header hides only what was loaded", s.Get("quietStartup") is { } q ? q.Str() ?? (q.Bool() == true ? "true" : "false") : "false", "false", "header", "true"),
            Flag("enableSkillCommands", "Skill commands", "Offer skills as /skill:name commands", true),
            Item("markdown.mermaid", "Mermaid diagrams", "Draw diagrams while they arrive, only when complete, or not at all", _look.Mermaid.ToString().ToLowerInvariant(), "streaming", "final", "off"),
            Flag("terminal.showTerminalProgress", "Terminal progress", "Show progress in the terminal's tab or taskbar"),
            Flag("showHardwareCursor", "Hardware cursor", "Show the terminal's own cursor"),
            Item("editorPaddingX", "Editor padding", "Space at the sides of the editor", s.Int("editorPaddingX", 0).ToString(), "0", "1", "2", "3"),
            Item("outputPad", "Output padding", "Space at the sides of messages", s.Int("outputPad", 1).ToString(), "0", "1"),
            Item("autocompleteMaxVisible", "Autocomplete rows", "How many suggestions show at once", s.Int("autocompleteMaxVisible", 5).ToString(), "3", "5", "7", "10", "15", "20"),
            Item("fullscreenScrollbar", "Scrollbar", "Scrollbar in fullscreen mode", s.Str("fullscreenScrollbar", "auto"), "auto", "always", "hidden"),
            Flag("fullscreenCopyOnSelect", "Copy on select", "Copy selected text at once in fullscreen mode", true),
            Item("fullscreenExitOutput", "Output on exit", "What stays in the terminal after fullscreen mode", s.Str("fullscreenExitOutput", "transcript"), "transcript", "resume-hint"),
            Flag("notices.cacheMisses", "Cache notices", "Tell when much of the prompt cache was missed"),
            Flag("notices.compactionCosts", "Compaction costs", "Tell what a compaction cost"),
        };
        // Pages of extensions take the place of this list, and leaving one leads back here.
        var pages = Session.Extensions.SettingsPages;
        string? opened = null;
        Action<Choice?> leave = null!;
        items.AddRange(pages.Select(p => new SettingItem(PageId(p), p.Page.Title, "…")
        {
            Description = p.Page.Description ?? "Settings of this extension",
            Submenu = (_, close) => { leave(new(PageId(p), "")); close(); return new Text(""); },
        }));
        static string PageId(RegisteredSettings p) => "extension:" + p.Extension;
        while ((await ShowAsync<Choice>(done =>
        {
            leave = done;
            SettingsList list = null!;
            list = new(items, Math.Clamp(_terminal.Rows - 14, 6, 20), _look.SettingsList, (id, value) =>
            {
                try { Change(id, value); list.UpdateValue(id, value); } catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { Error(e.Message); }
            }, () => done(null), true);
            if (opened is not null) list.SelectItem(opened);
            return new Panel(_look, () => _look.Accent(_look.Bold("Settings")), list);
        }))?.Id is { } id)
        {
            opened = id;
            await ExtensionSettingsAsync(pages.First(p => PageId(p) == id));
        }

        void Change(string id, string value)
        {
            if (id == "thinking") { ThinkingLevels.TryParse(value, out var l); Session.ThinkingLevel = l; s.Set("defaultThinkingLevel", value); UpdateBorder(); return; }
            s.Set(id, value switch { "true" => true, "false" => false, _ when int.TryParse(value, out var n) => n, _ => JsonValue.Create(value) });
            switch (id)
            {
                case "theme": _ = ApplyThemeAsync(); break;
                case "tuiMode": Mount(value == "fullscreen"); break;
                case "showHardwareCursor": _tui.ShowHardwareCursor = value == "true"; break;
                case "editorPaddingX": _editor.PaddingX = s.Int(id, 0); break;
                case "autocompleteMaxVisible": _editor.AutocompleteMaxVisible = s.Int(id, 5); break;
                case "fullscreenScrollbar": _scroll?.SetScrollbar(Scrollbar()); break;
                case "fullscreenCopyOnSelect": if (_tui is AltScreenTui a) a.CopyOnSelect = value == "true"; break;
                case "enableSkillCommands": RefreshCommands(); break;
                default: _look.Read(s); foreach (var v in _chat.Children.OfType<AssistantView>()) v.ShowThinking(); _document.Invalidate(); break;
            }
            _footer.Changed(); _tui.RequestRender();
        }
    }
}

/// <summary>Questions before the application runs.</summary>
static class TrustPrompt
{
    public static string Question(Look look, string cwd) => $"Do you trust this project?\n{AppPaths.Display(cwd)}\n\n{look.Muted("It has its own settings, extensions, skills or prompts. Extensions run code on your computer.\nWithout trust, TauSharp works here but does not load them.")}";

    public static IReadOnlyList<Choice> Choices(string cwd, bool once) =>
    [
        new("yes", "Trust this directory"), .. Path.GetDirectoryName(TrustStore.Normalize(cwd)) is { } p ? new[] { new Choice("parent", $"Trust {AppPaths.Display(p)} and everything in it") } : [],
        .. once ? new[] { new Choice("once", "Trust it this time only") } : [], new("no", "Do not trust"), .. once ? new[] { new Choice("not-now", "Do not trust it this time") } : [],
    ];

    public static bool Save(TrustStore store, string cwd, string id)
    {
        if (id == "yes") store.Set(cwd, true); else if (id == "parent") store.Set(Path.GetDirectoryName(TrustStore.Normalize(cwd))!, true); else if (id == "no") store.Set(cwd, false);
        return id is "yes" or "parent" or "once";
    }
}

/// <summary>Shows one dialog without the application, for questions at the start.</summary>
static class StartDialogs
{
    static async Task<T?> ShowAsync<T>(string agentDir, Settings settings, Func<Look, TuiBase, UiDispatcher, Action<T?>, IFocusable> create)
    {
        using var ui = new UiDispatcher(); var look = new Look(); var result = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tui = await await ui.InvokeAsync(async () =>
        {
            AppKeys.Load(agentDir); look.Read(settings);
            var t = new MainScreenTui(new ProcessTerminal(ui), ui);
            t.Start();
            var themes = new List<Theme> { Theme.Dark, Theme.Light }; Theme.Load(Path.Combine(agentDir, "themes"), themes, []);
            look.Theme.Current = ThemeChoice.Pick(settings.Str("theme", "system"), themes, await t.QueryTerminalColorsAsync(TimeSpan.FromMilliseconds(150)));
            var c = create(look, t, ui, v => result.TrySetResult(v)); t.AddChild(c); t.SetFocus(c); t.RequestRender();
            return t;
        });
        var r = await result.Task;
        await await ui.InvokeAsync(async () => { tui.Clear(); tui.RenderNow(); try { await tui.Terminal.DrainInputAsync(); } catch (IOException) { } tui.Stop(); return 0; });
        return r;
    }

    public static Task<SessionSummary?> SessionAsync(AgentServices services, Settings settings, string dir, string cwd) => ShowAsync<SessionSummary>(services.AgentDir, settings, (look, tui, ui, done) =>
        new SessionPicker(look, ui, tui.RequestRender, all => all ? SessionStore.ListAll(services.AgentDir) : SessionStore.List(dir, cwd), null, tui.Terminal.Rows, done));

    public static async Task<bool> TrustAsync(AgentServices services, Settings settings, string cwd)
    {
        var c = await ShowAsync<Choice>(services.AgentDir, settings, (look, _, _, done) => Dialogs.Pick(look, TrustPrompt.Question(look, cwd), TrustPrompt.Choices(cwd, true), done));
        return c is not null && TrustPrompt.Save(new(services.AgentDir), cwd, c.Id);
    }

    public static async Task<bool> ConfirmAsync(AgentServices services, Settings settings, string question) =>
        (await ShowAsync<Choice>(services.AgentDir, settings, (look, _, _, done) => Dialogs.Pick(look, question, [new("yes", "Yes"), new("no", "No")], done)))?.Id == "yes";

    /// <summary>A list whose entries the user turns on and off until escape.</summary>
    /// <param name="toggle">Turns an entry on or off, and returns its new state.</param>
    public static async Task ToggleAsync(AgentServices services, Settings settings, string title, IReadOnlyList<(string Group, string Name, bool On)> entries, Func<int, bool, bool> toggle)
    {
        var rows = entries.Select((e, i) => new ToggleRow(i, e.Group, e.Name) { On = e.On }).ToList();
        await ShowAsync<Choice>(services.AgentDir, settings, (look, tui, _, done) =>
        {
            var list = new PickList<ToggleRow>(look, () => rows, r => $"{r.Group} {r.Name}", (r, sel, _) => (r.On ? look.Fg("success", "✓ ") : "  ") + look.Muted(r.Group.PadRight(11)) + (sel ? look.Accent(r.Name) : r.Name))
            { OnSelect = r => { r.On = toggle(r.Index, !r.On); tui.RequestRender(); }, OnCancel = () => done(null), MaxVisible = Math.Max(5, tui.Terminal.Rows - 8) };
            return new Panel(look, () => look.Accent(look.Bold(title)), list, () => look.Hint(TuiKeybindings.SelectConfirm, "turn on or off") + "  " + look.Hint(TuiKeybindings.SelectCancel, "done"));
        });
    }
    sealed record ToggleRow(int Index, string Group, string Name) { public bool On { get; set; } }
}
