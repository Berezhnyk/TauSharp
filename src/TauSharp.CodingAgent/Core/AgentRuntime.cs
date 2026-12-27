using TauSharp.Ai;
using TauSharp.Extensibility;

namespace TauSharp.CodingAgent;

/// <summary>How the program was started. Applies to every session it opens.</summary>
public sealed class RuntimeOptions
{
    public required string Cwd { get; init; }
    /// <summary>Overrides where sessions are stored.</summary>
    public string? SessionDir { get; init; }
    public RunMode Mode { get; init; } = RunMode.Print;
    /// <summary>Overrides the trust decision for the project.</summary>
    public bool? Trust { get; init; }
    /// <summary>Asks the user whether to trust a project. Null follows the settings only.</summary>
    public Func<string, Task<bool>>? AskTrust { get; init; }
    public ResourceOptions Resources { get; init; } = new();
    public ToolSelection Tools { get; init; } = new();
    public Dictionary<string, object?> Flags { get; init; } = [];
    /// <summary>Applied to settings after they were read.</summary>
    public Action<Settings>? Configure { get; init; }
    /// <summary>Chooses model and scope of the first session, after its extensions have registered their providers.</summary>
    public Func<Settings, AgentSession, ModelChoice>? Select { get; init; }
}

public sealed record ModelChoice(IReadOnlyList<ScopedModel> Scope, Model? Model = null, ThinkingLevel? ThinkingLevel = null);

/// <summary>Owns the current session and replaces it: new, resume, fork, clone, import, reload.</summary>
public sealed class AgentRuntime : ISessionActions, IAsyncDisposable
{
    readonly RuntimeOptions _options;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly List<Action<ExtensionEvent>> _subscribers = [];
    readonly Dictionary<string, (Settings Settings, ResourceLoader Resources)> _projects = [];
    readonly TaskCompletionSource _shutdown = new(TaskCreationOptions.RunContinuationsAsynchronously);
    IExtensionUI? _ui;

    AgentRuntime(AgentServices services, RuntimeOptions options) => (Services, _options) = (services, options);
    public AgentServices Services { get; }
    public RuntimeOptions Options => _options;
    public AgentSession Session { get; private set; } = null!;
    /// <summary>The session was replaced. Its extensions have not been started yet.</summary>
    public event Action<AgentSession>? SessionChanged;
    /// <summary>Completes when an extension or a command asked to end the program.</summary>
    public Task ShutdownRequested => _shutdown.Task;
    public void Shutdown() => _shutdown.TrySetResult();

    public IExtensionUI? UI { get => _ui; set { _ui = value; if (Session is not null) Session.UI = value; } }

    /// <summary>Listens to the current session and all that follow it.</summary>
    public void Subscribe(Action<ExtensionEvent> handler) { lock (_subscribers) _subscribers.Add(handler); }
    void Forward(ExtensionEvent e) { List<Action<ExtensionEvent>> all; lock (_subscribers) all = [.. _subscribers]; foreach (var s in all) s(e); }

    /// <summary>Creates the runtime with its first session. <see cref="StartAsync"/> then announces it to extensions.</summary>
    public static async Task<AgentRuntime> CreateAsync(AgentServices services, RuntimeOptions options, SessionStore store)
    {
        var r = new AgentRuntime(services, options);
        r.Attach(await r.CreateSessionAsync(store, true));
        return r;
    }
    public Task StartAsync() => Session.StartAsync(Session.Store.Entries.Count > 0 ? SessionStartReason.Resume : SessionStartReason.Startup);

    public string SessionDirFor(string cwd) => _options.SessionDir ?? SessionStore.DirectoryFor(cwd, Services.AgentDir);

    void Attach(AgentSession s)
    {
        s.Actions = this; s.UI = _ui; s.Subscribe(Forward);
        Session = s;
        SessionChanged?.Invoke(s);
    }

    async Task<(Settings, ResourceLoader)> ProjectAsync(string cwd)
    {
        if (_projects.TryGetValue(cwd, out var p))
        {
            if (await DecideTrustAsync(cwd, p.Settings)) await p.Resources.ReloadAsync();
            return p;
        }
        var settings = new Settings(Services.AgentDir, cwd, false);
        _options.Configure?.Invoke(settings);
        if (_options.Trust is null && !TrustStore.IsNeeded(cwd)) settings.TrustWhileEmpty();
        else settings.ProjectTrusted = await IsTrustedAsync(cwd, settings);
        var resources = new ResourceLoader(Services, settings, cwd, _options.Resources);
        await resources.ReloadAsync();
        return _projects[cwd] = (settings, resources);
    }

    /// <summary>Asks about a project that got its first settings or extensions while it was open, for example with <c>git pull</c>.</summary>
    /// <returns>False when there was nothing to decide.</returns>
    async Task<bool> DecideTrustAsync(string cwd, Settings settings)
    {
        if (!settings.TrustPending) return false;
        settings.ProjectTrusted = await IsTrustedAsync(cwd, settings);
        return true;
    }

    async Task<bool> IsTrustedAsync(string cwd, Settings settings)
    {
        if (_options.Trust is { } t) return t;
        var store = new TrustStore(Services.AgentDir);
        // Extensions of the user, but not those of the project, may decide.
        var resources = new ResourceLoader(Services, settings, cwd, _options.Resources);
        await resources.ReloadAsync();
        if (resources.Extensions.Any(e => e.Path is not null))
        {
            await using var probe = await AgentSession.CreateAsync(new() { Services = Services, Store = SessionStore.InMemory(cwd), Settings = settings, Resources = resources, Flags = _options.Flags, Mode = _options.Mode, IncludeExtension = n => resources.Extensions.First(e => e.Name == n).Path is not null });
            probe.UI = _ui;
            var e = new ProjectTrustEvent(cwd);
            await probe.Extensions.EmitAsync(e);
            if (e.Trusted is { } answer) { if (e.Remember) store.Set(cwd, answer); return answer; }
        }
        if (store.Get(cwd) is { } saved) return saved;
        return settings.Str("defaultProjectTrust", "ask") switch { "always" => true, "never" => false, _ => _options.AskTrust is { } ask && await ask(cwd) };
    }

    async Task<AgentSession> CreateSessionAsync(SessionStore store, bool first, Model? model = null, ThinkingLevel? level = null, IReadOnlyList<ScopedModel>? scope = null)
    {
        if (!Directory.Exists(store.Cwd)) throw new DirectoryNotFoundException($"The session's directory no longer exists: {store.Cwd}");
        var (settings, resources) = await ProjectAsync(store.Cwd);
        return await AgentSession.CreateAsync(new()
        {
            Services = Services, Store = store, Settings = settings, Resources = resources, Mode = _options.Mode, Flags = _options.Flags, Tools = _options.Tools,
            ScopedModels = scope ?? [], Model = model, ThinkingLevel = level, Select = first ? _options.Select : null,
        });
    }

    async Task<bool> ReplaceAsync(Func<AgentSession, Task<(SessionStore Store, bool KeepModel)?>> open, SessionShutdownReason end, SessionStartReason start)
    {
        await _gate.WaitAsync();
        try
        {
            var old = Session;
            if (await open(old) is not { } next) return false;
            // Create first: when that fails, the old session goes on.
            var s = await CreateSessionAsync(next.Store, false, next.KeepModel ? old.Model : null, next.KeepModel ? old.ThinkingLevel : null, old.ScopedModels);
            await old.DisposeAsync(end);
            Attach(s);
            await s.StartAsync(start, old.SessionFile);
            return true;
        }
        finally { _gate.Release(); }
    }

    SessionStore Fresh(string cwd, string? parent = null) => Session.Store.Persisted ? SessionStore.Create(cwd, _options.SessionDir ?? (cwd == Session.Cwd ? Session.Store.Directory : SessionDirFor(cwd)), null, parent) : SessionStore.InMemory(cwd);

    static async Task<bool> Allowed(AgentSession s, CancellableEvent e) { await s.Extensions.EmitAsync(e); return !e.Cancel; }

    public Task<bool> NewSessionAsync() => NewSessionAsync(null);
    public Task<bool> NewSessionAsync(string? parentSession) => ReplaceAsync(async s => await Allowed(s, new SessionBeforeSwitchEvent(null)) ? (Fresh(s.Cwd, parentSession), true) : null, SessionShutdownReason.New, SessionStartReason.New);

    public Task<bool> SwitchSessionAsync(string path) => ReplaceAsync(async s => await Allowed(s, new SessionBeforeSwitchEvent(path)) ? (SessionStore.Open(path, _options.SessionDir), false) : null, SessionShutdownReason.Resume, SessionStartReason.Resume);

    /// <summary>The text of the message that the last fork started before, for the editor.</summary>
    public string? ForkedText { get; private set; }

    /// <summary>Starts a new session with the conversation up to just before a user message.</summary>
    public Task<bool> ForkAsync(string entryId) => ReplaceAsync(async s =>
    {
        var e = s.Store.Find(entryId) ?? throw new ArgumentException($"Entry {entryId} not found");
        if (e.Message is not UserMessage m) throw new ArgumentException("Only user messages can be forked");
        if (!await Allowed(s, new SessionBeforeForkEvent(entryId, false))) return null;
        ForkedText = m.PreviewText();
        return (e.ParentId is null ? Fresh(s.Cwd, s.SessionFile) : s.Store.ExtractBranch(e.ParentId), true);
    }, SessionShutdownReason.Fork, SessionStartReason.Fork);

    /// <summary>Copies the current branch into a new session.</summary>
    public Task<bool> CloneAsync() => ReplaceAsync(async s =>
    {
        if (s.Store.LeafId is not { } leaf) throw new InvalidOperationException("There is nothing to clone yet");
        return await Allowed(s, new SessionBeforeForkEvent(leaf, true)) ? (s.Store.ExtractBranch(leaf), true) : null;
    }, SessionShutdownReason.Fork, SessionStartReason.Fork);

    /// <summary>Copies a session file into this directory's sessions and opens it.</summary>
    public Task<bool> ImportAsync(string file) => ReplaceAsync(async s =>
        await Allowed(s, new SessionBeforeSwitchEvent(file)) ? (SessionStore.ForkFrom(file, s.Cwd, s.Store.Persisted ? s.Store.Directory : SessionDirFor(s.Cwd)), false) : null, SessionShutdownReason.Resume, SessionStartReason.Resume);

    public async Task ReloadAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await DecideTrustAsync(Session.Cwd, Session.Settings);
            await Session.ReloadAsync(() => SessionChanged?.Invoke(Session));
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync() { if (Session is not null) await Session.DisposeAsync(); }
}
