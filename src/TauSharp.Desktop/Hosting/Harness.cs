using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Extensibility;
using TauSharp.Hosting;
using TauSharp.Projects;
using IAgentSession = TauSharp.Extensibility.IAgentSession;

namespace TauSharp.Desktop.Hosting;

/// <summary>The real harness, in this process. It uses the same files as the terminal interface.</summary>
public sealed class Harness : IHarness
{
    private readonly ConcurrentDictionary<Conversation, byte> _open = new();

    public Harness(string? agentDir = null, Action<AgentServices>? configure = null)
    {
        Services = Host.CreateServices(agentDir);
        configure?.Invoke(Services);
        Services.Start();
        Projects = new(Path.Combine(Services.AgentDir, "projects"));
        Conversations = ConversationDirectory.In(Services.AgentDir);
        Mcp = new(Services.AgentDir, async (provider, ct) => (await Models.ResolveAuthAsync(provider, ct))?.ApiKey, () => UserSettings().Str("defaultProjectTrust", "ask") == "always");
        Packages = new(Services, () => { foreach (var c in _open.Keys) c.Runtime.Session.Settings.Reload(); });
    }

    public AgentServices Services { get; }
    public string AgentDir => Services.AgentDir;
    public ModelRegistry Models => Services.Models;
    public EventLog Log => Services.Log!;
    public string ExportLog(DateTimeOffset now) => LogExport.Text(Services, Log, now);
    public ProjectCatalog Projects { get; }
    public ConversationDirectory Conversations { get; }
    public McpServers Mcp { get; }
    public PackageStore Packages { get; }

    public IReadOnlyList<SavedSession> ListSessions(string? cwd = null)
    {
        // A thread's conversation belongs to its project, which shows it.
        var projects = Projects.List();
        var threads = projects.SelectMany(p => p.ListThreads()).Select(t => t.SessionFile).OfType<string>().ToHashSet();
        var worktrees = projects.Select(p => p.WorktreesDirectory + Path.DirectorySeparatorChar).ToList();
        return [.. (cwd is null ? SessionStore.ListAll(AgentDir) : SessionStore.List(SessionStore.DirectoryFor(cwd, AgentDir), cwd))
            .Where(s => s.MessageCount > 0 && !threads.Contains(s.Path) && !worktrees.Any(w => (s.Cwd + Path.DirectorySeparatorChar).StartsWith(w, StringComparison.OrdinalIgnoreCase))).Select(s => new SavedSession(s.Path, s.Cwd, s.Name ?? s.FirstMessage, s.Modified))];
    }

    public void RenameSession(SavedSession session, string name)
    {
        if (_open.Keys.FirstOrDefault(c => c.Session.SessionFile == session.File) is { } open) open.Session.Name = name;
        else SessionStore.Open(session.File).SetName(name);
        // Others find a conversation by its title.
        foreach (var c in Conversations.List().Where(c => c.SessionFile == session.File)) Conversations.Save(c.Id, name, c.SessionFile, c.Directory);
    }

    public void DeleteSession(SavedSession session)
    {
        foreach (var c in Conversations.List().Where(c => c.SessionFile == session.File)) Conversations.Remove(c.Id);
        File.Delete(session.File);
    }

    public string ExportSession(string file, ExportFormat format) => SessionExport.Render(SessionStore.Open(file), format);

    public async Task<IConversation> OpenAsync(string cwd, string? file, IExtensionUI ui, Func<string, Task<bool>> askTrust)
    {
        var store = file is null ? SessionStore.Create(cwd, SessionStore.DirectoryFor(cwd, AgentDir)) : SessionStore.Open(file);
        var runtime = await AgentRuntime.CreateAsync(Services, new RuntimeOptions { Cwd = store.Cwd, Mode = RunMode.Interactive, AskTrust = askTrust }, store);
        var conversation = new Conversation(runtime, c => _open.TryRemove(c, out _));
        _open[conversation] = 0;
        runtime.UI = ui;
        await runtime.StartAsync();
        return conversation;
    }

    private readonly SemaphoreSlim _loading = new(1, 1);
    private AgentRuntime? _extensions;
    private bool _disposed;
    public IReadOnlyList<RegisteredSettings> ExtensionPages { get; private set; } = [];

    public async Task LoadProvidersAsync()
    {
        await _loading.WaitAsync();
        try
        {
            if (_disposed) return;
            Directory.CreateDirectory(AgentDir);
            // It is never started, so extensions only register what they offer. It stays loaded, because its end takes the providers with it.
            var next = await AgentRuntime.CreateAsync(Services, new RuntimeOptions { Cwd = AgentDir, Trust = false }, SessionStore.InMemory(AgentDir));
            if (_extensions is { } old) await old.DisposeAsync();
            _extensions = next;
            ExtensionPages = next.Session.Extensions.SettingsPages;
        }
        finally { _loading.Release(); }
    }

    public Task LoginAsync(string provider, bool apiKey, ILoginInteraction ui, CancellationToken ct) => Login.RunAsync(Models, provider, apiKey, ui, ct);

    private Settings UserSettings() => new(AgentDir, null, false);
    public JsonNode? GetSetting(string path) => UserSettings().Get(path)?.DeepClone();
    public void SetSetting(string path, JsonNode? value)
    {
        UserSettings().Set(path, value);
        foreach (var c in _open.Keys) c.Runtime.Session.Settings.Reload();
    }

    public async Task<IReadOnlyList<ResourceEntry>> ListResourcesAsync()
    {
        var settings = UserSettings();
        var off = settings.List("extensions");
        var builtIn = Services.BuiltIns.Select(b => new ResourceEntry("extensions", b.Name, "Built in", !off.Contains("-builtin:" + b.Name),
            on => ResourceSwitch.Set(UserSettings(), SettingsScope.Global, "builtin:" + b.Name, on), About.GetValueOrDefault(b.Name).Title, About.GetValueOrDefault(b.Name).Text));
        // The user's home stands in for a project here, because only user-level resources are listed.
        var found = await new ResourceLoader(Services, settings, AppPaths.Home, new()).FindAsync([], install: false);
        return [.. builtIn, .. found.Select(r => new ResourceEntry(r.Kind, Path.GetFileNameWithoutExtension(r.Path) is "SKILL" or "index" ? Path.GetFileName(Path.GetDirectoryName(r.Path)!) : Path.GetFileNameWithoutExtension(r.Path),
            r.Source.Package ?? AppPaths.Display(r.Path), r.Enabled, on => ResourceSwitch.Set(UserSettings(), SettingsScope.Global, r, on), Description: r.Kind == "skills" ? DescriptionOf(r.Path) : null))];
    }

    private static readonly Dictionary<string, (string Title, string Text)> About = new()
    {
        ["codemode"] = ("Code mode", "The agent can call its tools from a script, which saves round trips."),
        ["tool-search"] = ("Tool search", "Tools that are rarely needed load only when the agent looks for them."),
        ["llama.cpp"] = ("llama.cpp", "Models on your own llama.cpp server."),
        ["local-models"] = ("Local models", "Models in LM Studio, Ollama and other servers on your computer."),
        ["mcp"] = ("MCP servers", "Tools from Model Context Protocol servers. Add them under MCP servers."),
        ["computer-use"] = ("Computer use", "The agent sees your screen and uses mouse and keyboard, after you allow it."),
        ["projects"] = ("Projects", "Several agents on one goal, with shared memory."),
    };

    private static string? DescriptionOf(string path)
    {
        try { return Frontmatter.Parse(File.ReadAllText(Directory.Exists(path) ? Path.Combine(path, "SKILL.md") : path)).Data.Text("description"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException) { return null; }
    }

    public async ValueTask DisposeAsync()
    {
        await Mcp.DisposeAsync();
        foreach (var c in _open.Keys.ToList()) await c.DisposeAsync();
        await _loading.WaitAsync();
        try { _disposed = true; if (_extensions is { } e) await e.DisposeAsync(); _extensions = null; }
        finally { _loading.Release(); }
        await Services.DisposeAsync();
    }
}

internal sealed class Conversation : IConversation
{
    private readonly Action<Conversation> _closed;
    private readonly List<Action<ExtensionEvent>> _handlers = [];
    private readonly Lock _lock = new();
    private bool _disposed;
    private int _runs;

    public Conversation(AgentRuntime runtime, Action<Conversation> closed)
    {
        (Runtime, _closed) = (runtime, closed);
        runtime.SessionChanged += _ => SessionChanged?.Invoke();
        runtime.Subscribe(OnEvent);
    }

    public AgentRuntime Runtime { get; }
    private AgentSession Current => Runtime.Session;
    public IAgentSession Session => Current;
    public IReadOnlyList<CommandInfo> Commands => Current.Commands;
    public IReadOnlyList<string> Problems =>
        [.. Current.Resources.Diagnostics.Concat(Current.Extensions.Errors).Select(d => d.ToString()).Concat(Current.Settings.Errors), .. Current.TakeStartNotice() is { } n ? [n] : (string[])[]];

    public event Action? SessionChanged;
    public event Action<IReadOnlyList<string>>? QueueChanged;
    public event Action<NotifyLevel, string>? Noticed;

    private void OnEvent(ExtensionEvent e)
    {
        switch (e)
        {
            case QueueUpdateEvent q: QueueChanged?.Invoke([.. q.Steering, .. q.FollowUp]); break;
            case NoticeEvent n: Noticed?.Invoke(n.Level, n.Message); break;
            case RetryStartEvent r: Noticed?.Invoke(NotifyLevel.Warning, $"The request failed, so it runs again in {Math.Max(1, (int)r.Delay.TotalSeconds)} s (try {r.Attempt} of {r.MaxAttempts}). {r.Error}"); break;
            case CompactionEndEvent { Error: { } error }: Noticed?.Invoke(NotifyLevel.Error, $"Summarizing failed: {error}"); break;
            case EntryAppendedEvent a when Note(a.Entry) is { } note: Noticed?.Invoke(NotifyLevel.Info, note); break;
            case CompactionStartEvent: Noticed?.Invoke(NotifyLevel.Info, "Summarizing earlier messages to free up context."); break;
            case CompactionEndEvent { Result: { } r }: Noticed?.Invoke(NotifyLevel.Info, $"Summarized. The context went from {r.TokensBefore:N0} to about {r.EstimatedTokensAfter:N0} tokens."); break;
            case SessionTreeEvent: SessionChanged?.Invoke(); break;
            case AgentSettledEvent: Interlocked.Increment(ref _runs); break;
        }
        Action<ExtensionEvent>[] all;
        lock (_lock) all = [.. _handlers];
        foreach (var h in all) h(e);
    }

    public int Runs => Volatile.Read(ref _runs);

    public IDisposable Subscribe(Action<ExtensionEvent> handler)
    {
        lock (_lock) _handlers.Add(handler);
        return new Subscription(() => { lock (_lock) _handlers.Remove(handler); });
    }

    private sealed class Subscription(Action remove) : IDisposable { public void Dispose() => remove(); }

    /// <summary>The whole branch, including what a compaction has since replaced for the model.</summary>
    public IReadOnlyList<TranscriptEntry> Transcript
    {
        get
        {
            var all = new List<TranscriptEntry>();
            foreach (var e in Current.Store.Branch())
                if (e.Message is { } m) all.Add(new(m));
                else if (Note(e) is { } note) all.Add(new(null, note));
            return all;
        }
    }

    public string? Describe(Message message)
    {
        if (message is not CustomMessage { Display: true } m || Runtime.UI is not { } ui) return null;
        try
        {
            if (Current.Extensions.MessageRenderer(m.CustomType) is { } render && render(new(m.CustomType, m.Content, m.Details, false), ui.Theme) is { } c)
                return DesktopUI.AnsiPattern().Replace(string.Join('\n', c.Render(100)), "").Trim();
        }
        catch (Exception x) { Runtime.Services.Log?.Handled($"Showing a message of type {m.CustomType}", x); return $"A message of type {m.CustomType} could not be shown: {x.Message}"; }
        return m.Content.PlainText();
    }

    /// <summary>The text of an extension's own entry, drawn by its renderer. Most entries have none, because they only hold state.</summary>
    private string? Note(SessionEntry e)
    {
        if (e.Type != "custom" || e["customType"] is not { } type || Runtime.UI is not { } ui || Current.Extensions.EntryRenderer(type) is not { } render) return null;
        try { return render(e.Raw["data"], ui.Theme) is { } c && string.Join('\n', c.Render(100)).Trim() is { Length: > 0 } text ? DesktopUI.AnsiPattern().Replace(text, "") : null; }
        catch (Exception x) { Runtime.Services.Log?.Handled($"Showing an entry of type {type}", x); return $"An entry of type {type} could not be shown: {x.Message}"; }
    }

    public Task SubmitAsync(string text, IReadOnlyList<ImageContent> images, MessageDelivery delivery) => Current.SubmitAsync(text, images, delivery, "interactive");
    public IReadOnlyList<string> ClearQueue() { var (steering, followUp) = Current.ClearQueue(); return [.. steering, .. followUp]; }
    public Task RunShellAsync(string command, bool excludeFromContext) => Current.ExecuteBashAsync(command, excludeFromContext);
    public Task CompactAsync(string? instructions) => Current.CompactAsync(instructions);
    public Task NewAsync() => Runtime.NewSessionAsync();
    public Task ReloadAsync() => Runtime.ReloadAsync();
    public string Export(ExportFormat format) => SessionExport.Render(Current, format);

    public IReadOnlyList<HistoryPoint> History
    {
        get
        {
            var branch = Current.Store.Branch().Select(e => e.Id).ToHashSet();
            var points = new List<HistoryPoint>();
            void Walk(IEnumerable<SessionTreeNode> nodes, int depth)
            {
                // A loop over single children keeps long conversations from nesting this call thousands deep.
                foreach (var start in nodes)
                    for (var node = start; ;)
                    {
                        if (node.Entry.Message is UserMessage m) points.Add(new(node.Entry.Id, node.Label ?? m.PreviewText(), depth, branch.Contains(node.Entry.Id)));
                        if (node.Children.Count != 1) { Walk(node.Children, depth + 1); break; }
                        node = node.Children[0];
                    }
            }
            Walk(Current.Store.Tree(), 0);
            return points;
        }
    }

    public async Task<string?> GoToAsync(string entryId, bool summarize) => (await Current.NavigateTreeAsync(entryId, summarize)).EditorText;

    public async Task<string?> ForkAsync(string entryId) => await Runtime.ForkAsync(entryId) ? Runtime.ForkedText : null;

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _closed(this);
        await Runtime.DisposeAsync();
    }
}
