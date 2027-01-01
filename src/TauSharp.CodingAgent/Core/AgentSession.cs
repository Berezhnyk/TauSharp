using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TauSharp.Agent;
using TauSharp.Ai;
using TauSharp.Extensibility;

namespace TauSharp.CodingAgent;

/// <summary>What sessions of one process share. Dispose it after the last session.</summary>
public sealed class AgentServices : IAsyncDisposable
{
    public required string AgentDir { get; init; }
    public required ModelRegistry Models { get; init; }
    public required ExtensionLoader Loader { get; init; }
    public IReadOnlyList<ExtensionFactory> BuiltIns { get; init; } = [];
    /// <summary>Null keeps no log.</summary>
    public EventLog? Log { get; init; }
    /// <summary>What runs for all sessions and ends with these services.</summary>
    public IReadOnlyList<IAsyncDisposable> Owned { get; init; } = [];
    public Action? OnStart { get; init; }

    /// <summary>Begins work that needs no conversation, such as jobs. An application calls this when it stays open for a while.</summary>
    public void Start() => OnStart?.Invoke();

    public async ValueTask DisposeAsync() { foreach (var o in Owned) await o.DisposeAsync(); }
}

/// <summary>Tool choice from the command line. <see cref="Tools"/> has plain names and patterns, or only <c>+name</c>/<c>-name</c> changes.</summary>
public sealed record ToolSelection(IReadOnlyList<string>? Tools = null, IReadOnlyList<string>? Exclude = null, bool NoBuiltIns = false, bool None = false)
{
    public bool IsAllowList => None || Tools is { Count: > 0 } t && !t[0].StartsWith('+') && !t[0].StartsWith('-');
    static bool Match(IReadOnlyList<string>? list, string name) => list?.Any(p => p == name || p.Contains('*') && Regex.IsMatch(name, "^" + Regex.Escape(p).Replace("\\*", ".*") + "$")) == true;
    public bool Listed(string name) => !None && Match(Tools, name);
    static bool IsMcp(string n) => n.StartsWith("mcp__") || n is "list_mcp_resources" or "list_mcp_resource_templates" or "read_mcp_resource";
    /// <summary>Whether the tool may exist at all. An allow list keeps MCP tools unless it names some itself.</summary>
    public bool Allows(string name) => !None && !Match(Exclude, name) && (!IsAllowList || Listed(name) || IsMcp(name) && !Tools!.Any(t => t.StartsWith("mcp__")));
}

public sealed class SessionConfig
{
    public required AgentServices Services { get; init; }
    public required SessionStore Store { get; init; }
    public required Settings Settings { get; init; }
    public required ResourceLoader Resources { get; init; }
    public Model? Model { get; init; }
    public ThinkingLevel? ThinkingLevel { get; init; }
    public IReadOnlyList<ScopedModel> ScopedModels { get; init; } = [];
    public Func<Settings, AgentSession, ModelChoice>? Select { get; init; }
    public ToolSelection Tools { get; init; } = new();
    public IReadOnlyList<ToolDefinition> CustomTools { get; init; } = [];
    public IReadOnlyDictionary<string, object?> Flags { get; init; } = new Dictionary<string, object?>();
    public RunMode Mode { get; init; } = RunMode.Print;
    public Func<string, bool>? IncludeExtension { get; init; }
}

/// <summary>Runs a declared tool through its <see cref="ToolDefinition"/>.</summary>
sealed class HostTool : AgentTool
{
    readonly AgentSession _session;
    public ToolDefinition Definition { get; }
    public HostTool(AgentSession session, ToolDefinition d, string? description = null)
    {
        (_session, Definition) = (session, d);
        Name = d.Name; Label = d.Label ?? d.Name; Description = description ?? d.Description; Parameters = d.Parameters; ConstrainedSampling = d.ConstrainedSampling; OutputSchema = d.OutputSchema; ExecutionMode = d.ExecutionMode;
    }
    public override JsonObject PrepareArguments(JsonObject args) => Definition.PrepareArguments?.Invoke(args) ?? args;
    public override Task<ToolResult> ExecuteAsync(ToolInvocation call, CancellationToken ct) => Definition.Execute(call, _session.Extensions.Context, ct);
}

public sealed record TreeNavigation(bool Done, string? EditorText = null);

public sealed record SessionStats(int UserMessages, int AssistantMessages, int ToolCalls, int ToolResults, int TotalMessages, Usage Usage);

/// <summary>
/// One conversation: runs prompts through the agent loop, stores everything in the session, and handles tools, extensions,
/// queued messages, retries, compaction and branches. User interfaces and the RPC server sit on top of it.
/// </summary>
public sealed partial class AgentSession : IAgentSession
{
    public const string VirtualApi = "virtual";
    const string VirtualState = "tausharp.virtual-model-state";
    readonly SessionConfig _config;
    readonly Lock _lock = new();
    readonly List<Action<ExtensionEvent>> _observers = [];
    readonly ToolOptions _toolOptions = new();
    readonly ToolSelection _selection;
    internal SessionLogger? Logger { get; }

    // Tools
    readonly OrderedDictionary<string, (ToolDefinition Tool, string Source)> _tools = [];
    List<string> _active = [];
    /// <summary>Tools to activate once their extension registers them.</summary>
    readonly HashSet<string> _awaited = [];

    // Run state, guarded by _lock
    readonly List<(string? Text, Message Message)> _steering = [], _followUps = [];
    readonly List<Message> _nextTurn = [], _held = [];
    CancellationTokenSource? _run;
    TaskCompletionSource _idle = Completed();
    bool _running, _compacting;
    CancellationTokenSource? _compaction, _retryDelay, _bash;
    SystemPromptOptions? _runPrompt;
    AssistantMessage? _lastReply;
    bool _overflowTried;
    int _nestedIds, _attempt;

    static TaskCompletionSource Completed() { var t = new TaskCompletionSource(); t.SetResult(); return t; }

    AgentSession(SessionConfig c)
    {
        _config = c; Store = c.Store; Settings = c.Settings; Resources = c.Resources; _selection = c.Tools; Mode = c.Mode;
        UIProxy = new UIProxy(this);
        ModelView = new RegistryView(c.Services.Models, () => Signal);
        Extensions = new(this, c.Flags);
        ScopedModels = c.ScopedModels;
        _warmer = new(this);
        if (c.Services.Log is { } log) Logger = new(this, log);
    }

    /// <summary>Creates the session and loads its extensions. Call <see cref="StartAsync"/> once a user interface is attached.</summary>
    public static async Task<AgentSession> CreateAsync(SessionConfig config)
    {
        var s = new AgentSession(config);
        await s.LoadExtensionsAsync();
        var choice = config.Select?.Invoke(config.Settings, s);
        if (choice is not null) s.ScopedModels = choice.Scope;
        s.SelectInitialModel(choice?.Model ?? config.Model, choice?.ThinkingLevel ?? config.ThinkingLevel);
        s.SelectInitialTools();
        return s;
    }

    async Task LoadExtensionsAsync()
    {
        ReadToolSettings();
        await Extensions.LoadAsync(Resources.Extensions.Where(f => _config.IncludeExtension?.Invoke(f.Name) != false));
        RebuildTools();
    }

    /// <summary>Announces the session to its extensions.</summary>
    public async Task StartAsync(SessionStartReason reason = SessionStartReason.Startup, string? previous = null)
    {
        var d = new ResourcesDiscoverEvent(Cwd, reason == SessionStartReason.Reload);
        await Extensions.EmitAsync(d);
        if (d.SkillPaths.Count + d.PromptPaths.Count + d.ThemePaths.Count > 0) Resources.Extend(d);
        await EmitAsync(new SessionStartEvent(reason, previous));
        await EmitAsync(new CapabilitiesChangedEvent());
    }

    // ---- Properties ----

    public AgentServices Services => _config.Services;
    public SessionStore Store { get; }
    public Settings Settings { get; }
    public ResourceLoader Resources { get; }
    public ExtensionHost Extensions { get; private set; }
    public RunMode Mode { get; }
    /// <summary>The attached user interface. Null answers dialogs with their defaults.</summary>
    public IExtensionUI? UI { get; set; }
    internal IExtensionUI UIProxy { get; }
    internal IModelView ModelView { get; }
    public ISessionActions? Actions { get; set; }
    public string SessionId => Store.SessionId;
    public string? SessionFile => Store.SessionFile;
    public string Cwd => Store.Cwd;
    public string? Name
    {
        get => Store.Name;
        set { Store.SetName(value ?? ""); Fire(new SessionInfoChangedEvent(Store.Name)); }
    }
    public bool IsStreaming { get { lock (_lock) return _running; } }
    public bool IsCompacting { get { lock (_lock) return _compacting; } }
    public bool IsRetrying => _retryDelay is not null;
    public bool IsBashRunning => _bash is not null;
    public CancellationToken Signal { get { lock (_lock) return _run?.Token ?? CancellationToken.None; } }
    public int PendingCount { get { lock (_lock) return _steering.Count + _followUps.Count; } }
    public IReadOnlyList<Message> Messages => Store.Context().Messages;
    public string SystemPromptText => SystemPrompt.Build(PromptOptions()).Text;
    public string? LastAssistantText => Store.Branch().Select(e => e.Message).OfType<AssistantMessage>().LastOrDefault(m => m.Text.Length > 0)?.Text;
    public string? LastError { get; private set; }
    public Usage TotalUsage => Store.TotalUsage(IsFree);
    /// <summary>Models on the user's own server, and those that a provider offers for free.</summary>
    bool IsFree(AssistantMessage m) => m.Model.EndsWith(":free", StringComparison.Ordinal) || Services.Models.GetProvider(m.Provider)?.LocalServer is not null;

    // ---- Events ----

    public IDisposable Subscribe(Action<ExtensionEvent> handler)
    {
        lock (_observers) _observers.Add(handler);
        return new Unsubscriber(() => { lock (_observers) _observers.Remove(handler); });
    }
    sealed class Unsubscriber(Action a) : IDisposable { public void Dispose() => a(); }

    internal async Task EmitAsync(ExtensionEvent e) { await Extensions.EmitAsync(e); Observe(e); }
    void Observe(ExtensionEvent e)
    {
        Logger?.Observe(e);
        List<Action<ExtensionEvent>> now; lock (_observers) now = [.. _observers];
        foreach (var o in now) try { o(e); } catch (Exception x) { System.Diagnostics.Trace.TraceError(x.ToString()); Services.Log?.Handled($"Showing {e.GetType().Name}", x); }
    }
    void Fire(ExtensionEvent e) { Observe(e); _ = Task.Run(() => Extensions.EmitAsync(e)); }
    public void Notice(string message, NotifyLevel level = NotifyLevel.Warning, Exception? error = null) => Observe(new NoticeEvent(message, level) { Error = error });

    // ---- Model ----

    public Model? Model { get; private set; }
    ThinkingLevel _wanted;
    public ThinkingLevel ThinkingLevel
    {
        get => Model?.Clamp(_wanted) ?? _wanted;
        set
        {
            var old = ThinkingLevel; _wanted = Model?.Clamp(value) ?? value;
            if (ThinkingLevel != old) Fire(new ThinkingLevelSelectEvent(ThinkingLevel, old));
        }
    }
    public IReadOnlyList<ScopedModel> ScopedModels { get; set; }

    void SelectInitialModel(Model? model, ThinkingLevel? level)
    {
        var c = Store.Context();
        var saved = c.Provider is not null && c.ModelId is not null ? Services.Models.Find(c.Provider, c.ModelId) : null;
        if (model is null && c.ModelId is not null && (saved is null || !Services.Models.HasAuth(saved.Provider)))
            _startNotice = $"Could not restore model {c.Provider}/{c.ModelId}" + (saved is null ? "" : ": no credentials");
        if (saved is not null && !Services.Models.HasAuth(saved.Provider)) saved = null;
        Model = model ?? saved ?? ScopedModels.FirstOrDefault(s => s.Model.Provider == Settings.DefaultProvider && s.Model.Id == Settings.DefaultModel)?.Model ?? ScopedModels.FirstOrDefault()?.Model
            ?? ModelResolver.Default(Services.Models, Settings.DefaultProvider, Settings.DefaultModel);
        _wanted = level ?? c.ThinkingLevel ?? ScopedModels.FirstOrDefault(s => s.Model.Key == Model?.Key)?.Thinking ?? Settings.DefaultThinking(Model) ?? ThinkingLevel.Medium;
    }
    string? _startNotice;
    /// <summary>A problem found while the session was created, reported once.</summary>
    public string? TakeStartNotice() => Interlocked.Exchange(ref _startNotice, null);

    public Task SetModelAsync(Model model) => SetModelAsync(model, null, false);
    /// <param name="saveDefault">Also makes the model the default for new sessions.</param>
    public async Task SetModelAsync(Model model, ThinkingLevel? level, bool saveDefault, string source = "set")
    {
        if (!Services.Models.HasAuth(model.Provider)) throw new InvalidOperationException($"No API key for {model.Key}. Use /login {model.Provider}.");
        var (old, oldLevel) = (Model, ThinkingLevel);
        Model = model;
        _wanted = model.Clamp(level ?? (Settings.Get("modelThinkingLevels").Get(model.Key) is not null ? Settings.DefaultThinking(model) : null) ?? _wanted);
        if (saveDefault) { Settings.Set("defaultProvider", model.Provider); Settings.Set("defaultModel", model.Id); }
        if (old?.Key != model.Key) await EmitAsync(new ModelSelectEvent(model, old, source));
        if (oldLevel != ThinkingLevel) await EmitAsync(new ThinkingLevelSelectEvent(ThinkingLevel, oldLevel));
    }

    /// <summary>Switches to the next or previous model of the scope, or of all available models. Null when there is only one.</summary>
    public async Task<Model?> CycleModelAsync(int step = 1, bool saveDefault = false)
    {
        var list = ScopedModels.Where(s => Services.Models.HasAuth(s.Model.Provider)).ToList();
        if (list.Count == 0) list = Services.Models.Available.Select(m => new ScopedModel(m)).ToList();
        if (list.Count <= 1) return null;
        var i = list.FindIndex(s => s.Model.Key == Model?.Key);
        var next = list[((i < 0 && step < 0 ? 0 : i) + step + list.Count) % list.Count];
        await SetModelAsync(next.Model, next.Thinking, saveDefault, "cycle");
        return next.Model;
    }

    public ThinkingLevel? CycleThinking()
    {
        var levels = Model?.SupportedThinkingLevels ?? [];
        if (levels.Count <= 1) return null;
        return ThinkingLevel = levels[(levels.ToList().IndexOf(ThinkingLevel) + 1) % levels.Count];
    }

    /// <summary>Stores the selected model and level when they differ from what the session says.</summary>
    void RecordSelection()
    {
        var c = Store.Context();
        if (Model is { } m && (c.Provider != m.Provider || c.ModelId != m.Id)) Store.AppendModelChange(m.Provider, m.Id);
        if (c.ThinkingLevel != ThinkingLevel) Store.AppendThinkingChange(ThinkingLevel);
    }

    // ---- Tools ----

    void ReadToolSettings()
    {
        _toolOptions.ShellPath = Settings.Str("shellPath");
        _toolOptions.ReasoningLevel = () => ThinkingLevel.Wire();
        _toolOptions.CommandPrefix = Settings.Str("shellCommandPrefix");
        _toolOptions.ResizeImages = Settings.Bool("images.autoResize", true);
    }

    static bool Declarable(ToolDefinition t) => t.Exposure == ToolExposure.Direct;

    void RebuildTools()
    {
        lock (_lock)
        {
            _tools.Clear();
            void Add(ToolDefinition t, string source) { if (_selection.Allows(t.Name)) _tools[t.Name] = (t, source); }
            foreach (var t in BuiltInTools.Create(_toolOptions)) Add(t, "builtin");
            foreach (var t in _config.CustomTools) Add(t, "sdk");
            foreach (var (t, x) in Extensions.Tools) Add(t, x.Name);
        }
    }

    void SelectInitialTools()
    {
        lock (_lock)
        {
            _awaited.Clear();
            List<string> names;
            var system = Store.Branch().Select(e => e.Message).OfType<SystemMessage>().ToList();
            var changes = _selection.IsAllowList ? [] : _selection.Tools ?? [];
            if (_selection.IsAllowList)
            {
                names = _tools.Values.Where(t => _selection.Listed(t.Tool.Name) && Declarable(t.Tool)).Select(t => t.Tool.Name).ToList();
                foreach (var n in _selection.Tools ?? []) if (!n.Contains('*') && !_tools.ContainsKey(n)) _awaited.Add(n);
            }
            else
            {
                var added = _tools.Values.Where(t => t.Source != "builtin" && t.Tool.ActiveByDefault && Declarable(t.Tool)).Select(t => t.Tool.Name);
                if (system.Count > 0)
                {
                    // A resumed session keeps its tools; tools that did not exist then are added.
                    var seen = system.SelectMany(m => (m.ToolsAdded ?? []).Select(t => t.Name).Concat((m.ToolsRemoved ?? []).Select(t => t.Name))).ToHashSet();
                    names = Transcript.CurrentTools(Store.Context().Messages).Select(t => t.Name).Concat(added.Where(n => !seen.Contains(n))).ToList();
                }
                else names = Settings.ApplyToolList(_selection.NoBuiltIns ? [] : BuiltInTools.Defaults, Settings.List("defaultTools")).Concat(added).ToList();
                names = Settings.ApplyToolList(names, changes);
                foreach (var n in names) if (!_tools.ContainsKey(n)) _awaited.Add(n);
            }
            SetActiveCore(names);
        }
    }

    void SetActiveCore(IEnumerable<string> names)
    {
        var want = names.ToHashSet();
        // Keep the order of tools that stay, so that the declarations change as little as possible.
        _active = _active.Where(want.Contains).Concat(want.Where(n => !_active.Contains(n))).Where(n => _tools.TryGetValue(n, out var t) && t.Tool.Exposure is not (ToolExposure.Hidden or ToolExposure.Codemode)).ToList();
        _awaited.ExceptWith(_active);
    }

    /// <summary>Called when an extension registers or removes tools after startup.</summary>
    internal void RefreshTools()
    {
        lock (_lock)
        {
            // Also activates tools that were registered before with another exposure.
            bool Activates(ToolDefinition t) => Declarable(t) && (_selection.IsAllowList ? _selection.Listed(t.Name) : t.ActiveByDefault);
            var before = _tools.Values.Where(t => Activates(t.Tool)).Select(t => t.Tool.Name).ToHashSet();
            RebuildTools();
            var fresh = _tools.Values.Where(t => !before.Contains(t.Tool.Name) && Activates(t.Tool)).Select(t => t.Tool.Name);
            SetActiveCore(_active.Concat(fresh).Concat(_awaited).ToList());
        }
        Observe(new CapabilitiesChangedEvent());
    }

    public IReadOnlyList<string> ActiveTools { get { lock (_lock) return [.. _active]; } }
    public void SetActiveTools(IEnumerable<string> names) { lock (_lock) SetActiveCore(names.ToList()); Observe(new CapabilitiesChangedEvent()); }
    public IReadOnlyList<ToolInfo> AllTools { get { lock (_lock) return _tools.Values.Select(t => new ToolInfo(t.Tool, _active.Contains(t.Tool.Name), t.Source)).ToList(); } }
    public ToolDefinition? FindTool(string name) { lock (_lock) return _tools.TryGetValue(name, out var t) ? t.Tool : null; }

    static bool Reachable(ToolInfo t) => !t.Definition.ReachesTools && (t.Definition.Exposure is ToolExposure.Codemode or ToolExposure.Deferred || t.Definition.Exposure == ToolExposure.Direct && t.Active);
    ToolLoadout Loadout() { var all = AllTools; return new(all.Where(t => t.Active).ToList(), all.Where(Reachable).ToList()); }

    /// <summary>The tools to declare, after tools such as codemode changed how the others appear.</summary>
    (List<AgentTool> Tools, HashSet<string> Hidden) BuildLoadout()
    {
        var l = Loadout(); var hidden = new HashSet<string>(); var texts = new Dictionary<string, string>();
        foreach (var t in l.Declared)
            if (t.Definition.PrepareLoadout is { } prepare)
                try
                {
                    var c = prepare(l);
                    hidden.UnionWith(c.HiddenDeclarations ?? []);
                    foreach (var (k, v) in c.Descriptions ?? new Dictionary<string, string>()) texts[k] = v;
                }
                catch (Exception e) { Notice($"Tool {t.Definition.Name} failed to prepare the tool list: {e.Message}", NotifyLevel.Error, e); }
        // In transcript order, because the active list is.
        var by = l.Declared.ToDictionary(t => t.Definition.Name);
        return (ActiveTools.Where(by.ContainsKey).Select(n => (AgentTool)new HostTool(this, by[n].Definition, texts.GetValueOrDefault(n))).ToList(), hidden);
    }

    string? MissingTool(string name)
    {
        var l = Loadout();
        foreach (var t in l.Declared) if (t.Definition.DirectCallError?.Invoke(name, l) is { } e) return e;
        return null;
    }

    // ---- Nested calls ----

    sealed class CallScope { public NestedToolCalls Record { get; } = new(); public Usage? Usage; public int Bytes; }
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, CallScope> _scopes = [];

    /// <summary>Runs a tool for another tool, with the same validation and hooks as a call by the model.</summary>
    internal async Task<ToolResult> CallNestedAsync(string name, JsonObject args, ToolInvocation? parent, CancellationToken ct)
    {
        var parentId = parent?.CallId ?? "extension";
        var call = new ToolCall { Id = $"{parentId}/{Interlocked.Increment(ref _nestedIds)}", Name = name, Arguments = args };
        var scope = parent is null ? null : _scopes.GetOrAdd(parentId.Split('/')[0], _ => new());
        var record = new NestedToolCallRecord { Id = call.Id, Name = name, Status = "unfinished" };
        if (scope is not null)
            lock (scope)
            {
                var size = args.ToJsonString().Length;
                if (scope.Record.Calls.Count >= 256) scope.Record.Complete = false;
                else
                {
                    if (size > 8192 || scope.Bytes + size > 32768) scope.Record.Complete = false; else { record.Arguments = (JsonObject)args.DeepClone(); scope.Bytes += size; }
                    scope.Record.Calls.Add(record);
                }
            }
        var started = System.Diagnostics.Stopwatch.StartNew();
        await EmitAsync(new ToolExecutionStartEvent(call.Id, name, args));
        ToolResult result;
        try
        {
            var tools = AllTools.Where(Reachable).Select(t => (AgentTool)new HostTool(this, t.Definition)).ToList();
            var config = new AgentLoopConfig { Stream = (_, _, _) => throw new NotSupportedException(), BeforeTool = (c, a, t) => BeforeToolAsync(c, a, parentId, t), AfterTool = (c, a, r, t) => AfterToolAsync(c, a, r, parentId, t) };
            result = await AgentLoop.CallAsync(tools, call, p => Observe(new ToolExecutionUpdateEvent(call.Id, name, p)), config, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { result = ToolResult.Error(e.Message); }
        if (scope is not null)
            lock (scope)
            {
                record.Status = result.IsError ? "error" : "ok"; record.DurationMs = started.ElapsedMilliseconds;
                if (result.IsError) { var t = result.Content.PlainText(); record.Error = t.Length > 500 ? t[..500] : t; }
                if (result.Usage is { } u) (scope.Usage ??= new()).Add(u);
            }
        await EmitAsync(new ToolExecutionEndEvent(call.Id, name, result, result.IsError) { DurationMs = started.ElapsedMilliseconds });
        return result;
    }

    async Task<ToolGate> BeforeToolAsync(ToolCall call, JsonObject args, string? parent, CancellationToken ct)
    {
        var e = new ToolCallEvent(call.Id, call.Name, args) { ParentToolCallId = parent };
        await Extensions.EmitAsync(e);
        return new(e.Input, e.Blocked ? e.Reason ?? "Tool execution was blocked" : null);
    }

    async Task<ToolResult> AfterToolAsync(ToolCall call, JsonObject args, ToolResult result, string? parent, CancellationToken ct)
    {
        if (parent is null && _scopes.TryRemove(call.Id, out var scope))
            lock (scope) { result.NestedCalls ??= scope.Record; if (scope.Usage is { } u) result.Usage = new Usage().Add(result.Usage).Add(u); }
        if (!Extensions.HasHandlers<ToolResultEvent>()) return result;
        var e = new ToolResultEvent(call.Id, call.Name, args, result) { ParentToolCallId = parent };
        await Extensions.EmitAsync(e);
        return e.Result;
    }

    // ---- System prompt ----

    SystemPromptOptions PromptOptions()
    {
        var active = AllTools.Where(t => t.Active).Select(t => t.Definition).ToList();
        return new()
        {
            CustomPrompt = Resources.SystemPrompt, AppendPrompt = Resources.AppendSystemPrompt ?? "", SelectedTools = [.. ActiveTools], ContextFiles = [.. Resources.ContextFiles], Skills = [.. Resources.Skills.Select(s => s.Info)], Cwd = Cwd, Model = Model,
            ToolSnippets = active.Where(t => t.PromptSnippet is not null).ToDictionary(t => t.Name, t => Regex.Replace(t.PromptSnippet!, @"\s+", " ").Trim()), ToolGuidelines = active.ToDictionary(t => t.Name, t => t.PromptGuidelines),
        };
    }

    /// <summary>Updates tools and model of the context and returns the message that brings the prompt up to date, if one is needed.</summary>
    IReadOnlyList<Message> UpdatePrompt(AgentContext ctx, bool toolsEdited)
    {
        (ctx.Tools, var hidden) = BuildLoadout();
        ctx.HiddenTools = hidden;
        if (Model is not null) ctx.Model = Model;
        ctx.ThinkingLevel = ThinkingLevel;
        var o = _runPrompt ?? PromptOptions();
        var now = PromptOptions();
        if (!toolsEdited) o.SelectedTools = now.SelectedTools;
        foreach (var (k, v) in now.ToolSnippets) o.ToolSnippets.TryAdd(k, v);
        foreach (var (k, v) in now.ToolGuidelines) o.ToolGuidelines.TryAdd(k, v);
        o.Model = Model;
        var force = o.ForcePrompt; o.ForcePrompt = null;
        try { return SystemPrompt.Diff(ctx.Messages, SystemPrompt.Build(o, hidden)) is { } m ? [m] : []; }
        finally { o.ForcePrompt = force; }
    }

    // ---- Input ----

    public IReadOnlyList<CommandInfo> Commands =>
        [.. Extensions.Commands.Select(c => new CommandInfo(c.Key, c.Value.Definition.Description, "extension", c.Value.Extension.Factory.Path)),
         .. Resources.Prompts.Select(p => new CommandInfo(p.Name, p.Description, "prompt", p.FilePath)),
         .. Settings.Bool("enableSkillCommands", true) ? Resources.Skills.Select(s => new CommandInfo("skill:" + s.Name, s.Description, "skill", s.FilePath)) : []];

    static (string Name, string Args) SplitCommand(string text) { var i = text.IndexOfAny([' ', '\n']); return i < 0 ? (text[1..], "") : (text[1..i], text[(i + 1)..].Trim()); }

    public string Expand(string text)
    {
        if (!text.StartsWith('/')) return text;
        var (name, args) = SplitCommand(text);
        if (name.StartsWith("skill:") && Resources.Skills.FirstOrDefault(s => s.Name == name[6..]) is { } skill)
            try { return skill.Expand(args); } catch (Exception e) when (e is IOException or FormatException) { Notice(e.Message, NotifyLevel.Error); return text; }
        return Resources.Prompts.FirstOrDefault(p => p.Name == name) is { } t ? PromptTemplates.Substitute(t.Content, PromptTemplates.SplitArgs(args)) : text;
    }

    public enum Disposition { Handled, Queued, Started }

    public Task PromptAsync(string text, IReadOnlyList<ImageContent>? images = null, MessageDelivery whileStreaming = MessageDelivery.FollowUp, CancellationToken ct = default) =>
        SubmitAsync(text, images, whileStreaming, "extension", null, ct);

    /// <summary>Handles user input: commands, templates, then a new run or the queue. Completes when the work it started has settled.</summary>
    /// <param name="whileStreaming">Null fails instead of queueing.</param>
    /// <param name="accepted">Called once it is clear what happens with the input.</param>
    public async Task SubmitAsync(string text, IReadOnlyList<ImageContent>? images, MessageDelivery? whileStreaming, string source, Action<Disposition>? accepted = null, CancellationToken ct = default, bool expand = true)
    {
        ct.ThrowIfCancellationRequested();
        if (expand && text.StartsWith('/'))
        {
            var (name, args) = SplitCommand(text);
            if (Extensions.Commands.TryGetValue(name, out var command))
            {
                accepted?.Invoke(Disposition.Handled);
                try { await command.Definition.Handler(args, Extensions.CommandContext); }
                catch (OperationCanceledException) { }
                catch (Exception e) { Notice($"/{name}: {e.Message}", NotifyLevel.Error, e); }
                return;
            }
        }
        var input = new InputEvent(text, images ?? [], source);
        await Extensions.EmitAsync(input);
        if (input.Handled) { accepted?.Invoke(Disposition.Handled); return; }
        var message = await UserMessageAsync(expand ? Expand(input.Text) : input.Text, input.Images);

        Task? compaction;
        lock (_lock) compaction = _compacting && !_running ? _idle.Task : null;
        if (compaction is not null) await compaction;
        lock (_lock)
        {
            if (_running)
            {
                if (whileStreaming is null) throw new InvalidOperationException("The agent is already processing a prompt. Queue the message as steer or followUp instead.");
                if (whileStreaming == MessageDelivery.NextTurn) _nextTurn.Add(message); else (whileStreaming == MessageDelivery.Steer ? _steering : _followUps).Add((input.Text, message));
            }
            else { CheckModel(); Reserve(); goto start; }
        }
        accepted?.Invoke(Disposition.Queued);
        QueueChanged();
        return;
    start:
        accepted?.Invoke(Disposition.Started);
        using var link = ct.Register(() => _ = AbortAsync());
        await RunAsync(message, message);
    }

    void CheckModel()
    {
        if (Model is null) throw new InvalidOperationException("No model selected. Use /login to set up a provider, then /model.");
        if (!Services.Models.HasAuth(Model.Provider)) throw new InvalidOperationException($"No API key found for {Services.Models.ProviderName(Model.Provider)}. Use /login {Model.Provider}.");
    }

    async Task<UserMessage> UserMessageAsync(string text, IReadOnlyList<ImageContent> images)
    {
        if (images.Count == 0) return new(text);
        var ok = new List<ImageContent>(); var notes = new List<string>();
        foreach (var i in images)
        {
            var (img, note) = await Task.Run(() => Images.Prepare(Convert.FromBase64String(i.Data), i.MimeType, Settings.Bool("images.autoResize", true)));
            if (img is not null) ok.Add(img);
            if (note.Length > 0) notes.Add(note);
        }
        return new(notes.Count > 0 ? text + "\n\n" + string.Join('\n', notes) : text, ok);
    }

    /// <summary>Queues a message without starting a run. False when an extension consumed it.</summary>
    public async Task<bool> QueueAsync(string text, IReadOnlyList<ImageContent> images, MessageDelivery delivery, string source)
    {
        if (text.StartsWith('/') && Extensions.Commands.ContainsKey(SplitCommand(text).Name)) throw new InvalidOperationException("Extension commands cannot be queued. Send them as a prompt.");
        var input = new InputEvent(text, images, source);
        await Extensions.EmitAsync(input);
        if (input.Handled) return false;
        var m = await UserMessageAsync(Expand(input.Text), input.Images);
        lock (_lock) (delivery == MessageDelivery.Steer ? _steering : _followUps).Add((input.Text, m));
        QueueChanged();
        return true;
    }

    public void Steer(string text) => Queue(text, _steering);
    public void FollowUp(string text) => Queue(text, _followUps);
    void Queue(string text, List<(string?, Message)> queue) { lock (_lock) queue.Add((text, new UserMessage(Expand(text)))); QueueChanged(); }
    void QueueChanged() { lock (_lock) { var e = new QueueUpdateEvent(_steering.Select(q => q.Text).OfType<string>().ToList(), _followUps.Select(q => q.Text).OfType<string>().ToList()); Observe(e); } }

    /// <summary>Empties the queues and returns their texts, so that an editor can restore them.</summary>
    public (List<string> Steering, List<string> FollowUp) ClearQueue()
    {
        List<string> a, b;
        lock (_lock) { a = _steering.Select(q => q.Text).OfType<string>().ToList(); b = _followUps.Select(q => q.Text).OfType<string>().ToList(); _steering.Clear(); _followUps.Clear(); }
        QueueChanged();
        return (a, b);
    }

    IReadOnlyList<Message> Take(List<(string? Text, Message Message)> queue, bool steering)
    {
        List<Message> r;
        lock (_lock)
        {
            if (queue.Count == 0) return [];
            var n = Settings.OneAtATime(steering) ? 1 : queue.Count;
            r = queue.Take(n).Select(q => q.Message).ToList();
            queue.RemoveRange(0, n);
        }
        foreach (var m in r) m.Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        QueueChanged();
        return r;
    }

    internal void SendUserMessage(string text, MessageDelivery delivery, IReadOnlyList<ImageContent>? images, bool expand) =>
        _ = Task.Run(async () => { try { await SubmitAsync(text, images, delivery, "extension", expand: expand); } catch (Exception e) { Notice(e.Message, NotifyLevel.Error, e); } });

    static CustomMessage Custom(CustomMessageInput m) => new() { CustomType = m.CustomType, Content = [new TextContent(m.Content), .. m.Images ?? []], Display = m.Display, Details = m.Details?.DeepClone() };

    internal void SendCustomMessage(CustomMessageInput input, MessageDelivery delivery, bool triggerTurn)
    {
        var m = Custom(input);
        lock (_lock)
        {
            if (delivery == MessageDelivery.NextTurn) { _nextTurn.Add(m); return; }
            if (_running) { (delivery == MessageDelivery.FollowUp ? _followUps : _steering).Add((null, m)); return; }
            if (triggerTurn && !_compacting) { CheckModel(); Reserve(); }
        }
        if (!triggerTurn) { _ = Task.Run(() => AppendAsync(m)); return; }
        if (IsCompacting) { lock (_lock) _nextTurn.Add(m); return; }
        _ = Task.Run(async () => { try { await RunAsync(m, null); } catch (Exception e) { Notice(e.Message, NotifyLevel.Error, e); } });
    }

    async Task AppendAsync(Message m) { Store.AppendMessage(m); await EmitAsync(new MessageStartEvent(m)); await EmitAsync(new MessageEndEvent(m)); }

    internal void AppendCustomEntry(string type, JsonNode? data) { var id = Store.AppendCustom(type, data); Observe(new EntryAppendedEvent(Store.Find(id)!)); }

    // ---- Runs ----

    // Call with _lock held.
    void Reserve() { _running = true; _run = new(); _idle = new(TaskCreationOptions.RunContinuationsAsynchronously); }

    async Task RunAsync(Message first, UserMessage? prompt)
    {
        var ct = Signal;
        LastError = null; _overflowTried = false; _lastReply = null;
        try
        {
            await FlushHeldAsync();
            if (Store.Branch().Select(e => e.Message).OfType<AssistantMessage>().LastOrDefault() is { StopReason: not StopReason.Error }) await CompactIfNeededAsync(ct);
            var o = PromptOptions();
            var toolsBefore = o.SelectedTools.ToList();
            var start = new BeforeAgentStartEvent(prompt?.Content.PlainText(), prompt?.Content.OfType<ImageContent>().ToList() ?? [], o);
            await Extensions.EmitAsync(start);
            _runPrompt = o;
            var edited = !o.SelectedTools.SequenceEqual(toolsBefore) && !o.SelectedTools.SequenceEqual(ActiveTools);
            RecordSelection();
            var ctx = new AgentContext { Model = Model!, Messages = Store.Context().Messages };
            var prompts = new List<Message>(UpdatePrompt(ctx, edited)) { first };
            lock (_lock) { prompts.AddRange(_nextTurn); _nextTurn.Clear(); }
            prompts.AddRange(start.Messages.Select(Custom));

            var config = LoopConfig(edited);
            _attempt = 0;
            await AgentLoop.RunAsync(ctx, prompts, config, ct);
            while (!ct.IsCancellationRequested)
            {
                await FlushHeldAsync();
                var next = await AfterRunAsync(_attempt, ct);
                if (next is null)
                {
                    if (!Extensions.HasHandlers<AgentBeforeSettleEvent>()) { if (PendingCount == 0) break; }
                    else
                    {
                        var e = new AgentBeforeSettleEvent(Store.Context().Messages);
                        await EmitAsync(e);
                        foreach (var m in e.Append) await AppendAsync(Custom(m));
                        if (!e.Continue && PendingCount == 0 || ct.IsCancellationRequested) break;
                    }
                    _attempt = 0;
                }
                else _attempt = next.Value;
                ctx.Messages = Store.Context().Messages;
                var update = UpdatePrompt(ctx, edited).ToList();
                // Queued follow-ups become the prompt when the loop has nothing to continue from.
                if (ctx.Messages.LastOrDefault(m => m is not SystemMessage) is AssistantMessage { StopReason: not (StopReason.Error or StopReason.Aborted) } && Take(_steering, true) is var s)
                    update.AddRange(s.Count > 0 ? s : Take(_followUps, false));
                await AgentLoop.RunAsync(ctx, update, config, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { LastError = e.Message; Notice(e.Message, NotifyLevel.Error, e); }
        finally
        {
            var aborted = ct.IsCancellationRequested;
            _runPrompt = null; _scopes.Clear();
            await FlushHeldAsync();
            TaskCompletionSource idle;
            // Idle before the event, so that a handler can start the next run.
            lock (_lock) { _running = false; _run?.Dispose(); _run = null; idle = _idle; }
            _warmer.Settled();
            await EmitAsync(new AgentSettledEvent { Aborted = aborted });
            idle.TrySetResult();
        }
    }

    async Task FlushHeldAsync()
    {
        List<Message> held; lock (_lock) { held = [.. _held]; _held.Clear(); }
        foreach (var m in held) await AppendAsync(m);
    }

    /// <summary>Decides whether the run goes on: returns the retry attempt to continue with, or null.</summary>
    async Task<int?> AfterRunAsync(int attempt, CancellationToken ct)
    {
        if (_lastReply is not { } reply || Model is not { } model) return null;
        LastError = reply.StopReason == StopReason.Error ? reply.ErrorMessage ?? "Unknown error" : null;
        var same = reply.Provider == model.Provider && reply.Model == model.Id;
        if (same && Settings.Compaction(model).Enabled && (ModelFailures.IsOverflow(reply, model.ContextWindow) || reply.StopReason == StopReason.Length && reply.Usage.Output < 256 && reply.Usage.Output < model.MaxTokens / 2))
        {
            if (_overflowTried) { Notice("The context still does not fit after compacting it. Use /compact with instructions, or switch to a model with a larger context.", NotifyLevel.Error); return null; }
            _overflowTried = true;
            if (reply.StopReason == StopReason.Stop) { await CompactAsync(CompactionReason.Overflow, null, false, ct); return null; }
            // The failed answer must not be part of the retry.
            if (Store.Branch().LastOrDefault(e => ReferenceEquals(e.Message, reply)) is { } entry) Store.AppendContextEdit(entry.Id, null);
            return await CompactAsync(CompactionReason.Overflow, null, true, ct) is not null ? 0 : null;
        }
        var retry = Settings.Retry;
        if (ModelFailures.IsRetryable(reply) && retry.Enabled && attempt < retry.MaxRetries)
        {
            attempt++;
            if (await WaitRetryAsync(attempt, retry, reply.ErrorMessage!, false, ct)) return attempt;
            await EmitAsync(new RetryEndEvent(false, attempt, "Retry cancelled", false));
            return null;
        }
        if (attempt > 0) await EmitAsync(new RetryEndEvent(LastError is null, attempt, LastError, false));
        if (reply.StopReason is not (StopReason.Error or StopReason.Aborted)) await CompactIfNeededAsync(ct);
        return null;
    }

    async Task<bool> WaitRetryAsync(int attempt, RetrySettings r, string error, bool summary, CancellationToken ct)
    {
        await EmitAsync(new RetryStartEvent(attempt, r.MaxRetries, r.Delay(attempt), error, summary));
        using var c = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _retryDelay = c;
        try { await Task.Delay(r.Delay(attempt), c.Token); return true; } catch (OperationCanceledException) { return false; } finally { _retryDelay = null; }
    }
    public void AbortRetry() => _retryDelay?.Cancel();

    AgentLoopConfig LoopConfig(bool toolsEdited) => new()
    {
        Stream = StreamModel,
        Emit = OnLoopEventAsync,
        TransformContext = TransformAsync,
        TakeSteering = () => Take(_steering, true),
        TakeFollowUps = () => Take(_followUps, false),
        PrepareNextTurn = async (ctx, _, ct) =>
        {
            await FlushHeldAsync();
            if (await CompactIfNeededAsync(ct)) { }
            // The session is the truth: it has the messages that extensions appended or edited.
            ctx.Messages = Store.Context().Messages;
            return UpdatePrompt(ctx, toolsEdited);
        },
        FinishTurn = async t =>
        {
            var e = new TurnEndEvent(_turn, t.Message, t.ToolResults);
            await Extensions.EmitAsync(e);
            foreach (var m in e.Append) await AppendAsync(Custom(m));
            _turnEnd = e;
            return e.Continue switch { true => TurnDecision.Continue, false => TurnDecision.End, _ => TurnDecision.Schedule };
        },
        BeforeTool = (c, a, ct) => BeforeToolAsync(c, a, null, ct),
        AfterTool = (c, a, r, ct) => AfterToolAsync(c, a, r, null, ct),
        MissingToolError = MissingTool,
    };
    int _turn; TurnEndEvent? _turnEnd;

    async Task OnLoopEventAsync(AgentEvent e)
    {
        switch (e)
        {
            case AgentStarted: await EmitAsync(new AgentStartEvent()); break;
            case AgentEnded a: await EmitAsync(new AgentEndEvent(a.NewMessages) { WillRetry = _lastReply is { } last && ModelFailures.IsRetryable(last) && Settings.Retry is { Enabled: true } r && _attempt < r.MaxRetries }); break;
            case TurnStarted t: _turn = t.Index; await EmitAsync(new TurnStartEvent(t.Index)); break;
            // Extensions already had this event when they could still influence the run.
            case TurnEnded: if (_turnEnd is { } te) Observe(te); _turnEnd = null; break;
            case MessageStarted m: await EmitAsync(new MessageStartEvent(m.Message)); break;
            case MessageUpdated m: await EmitAsync(new MessageUpdateEvent(m.Message, m.Delta)); break;
            case MessageEnded m:
                var end = new MessageEndEvent(m.Message);
                await Extensions.EmitAsync(end);
                if (end.Message.Role == m.Message.Role) m.Message = end.Message; else end.Message = m.Message;
                Store.AppendMessage(m.Message);
                if (m.Message is AssistantMessage reply) _lastReply = reply;
                Observe(end);
                break;
            case ToolStarted t: await EmitAsync(new ToolExecutionStartEvent(t.Call.Id, t.Call.Name, t.Call.Arguments)); break;
            case ToolUpdated t: await EmitAsync(new ToolExecutionUpdateEvent(t.Call.Id, t.Call.Name, t.Partial)); break;
            case ToolEnded t: await EmitAsync(new ToolExecutionEndEvent(t.Call.Id, t.Call.Name, t.Result, t.Result.IsError)); break;
        }
    }

    async Task<IReadOnlyList<Message>> TransformAsync(IReadOnlyList<Message> messages, CancellationToken ct)
    {
        var list = messages.ToList();
        if (Extensions.HasHandlers<ContextEvent>()) { var e = new ContextEvent(list); await Extensions.EmitAsync(e); list = e.Messages; }
        var r = AppMessages.ToProvider(list);
        if (_runPrompt?.ForcePrompt is { } force)
        {
            var tools = Transcript.CurrentTools(r);
            r.RemoveAll(m => m is SystemMessage);
            r.Insert(0, new SystemMessage { Content = [new TextContent(force)], ToolsAdded = tools });
        }
        if (Settings.Bool("images.blockImages"))
            r = r.Select(m => m switch
            {
                UserMessage u when u.Content.Any(c => c is ImageContent) => new UserMessage { Content = Blocked(u.Content), Timestamp = u.Timestamp },
                ToolResultMessage t when t.Content.Any(c => c is ImageContent) => new ToolResultMessage { ToolCallId = t.ToolCallId, ToolName = t.ToolName, Content = Blocked(t.Content), IsError = t.IsError, Timestamp = t.Timestamp },
                _ => m,
            }).ToList();
        return r;
        static List<ContentBlock> Blocked(List<ContentBlock> c) => [.. c.Where(b => b is not ImageContent), new TextContent("[Image blocked by the images.blockImages setting]")];
    }

    StreamOptions Options(Model model, ThinkingLevel level) => new()
    {
        Reasoning = model.Clamp(level), ThinkingBudgets = Settings.ThinkingBudgets, SessionId = SessionId, IdleTimeout = Settings.IdleTimeout,
        CacheRetention = AppPaths.Env("CACHE_RETENTION") switch { "long" => CacheRetention.Long, "none" => CacheRetention.None, _ => CacheRetention.Short },
        MaxRetries = Settings.Int("retry.provider.maxRetries", 0), MaxRetryDelay = TimeSpan.FromMilliseconds(Settings.Int("retry.provider.maxRetryDelayMs", 60000)),
        OnPayload = !Extensions.HasHandlers<BeforeProviderRequestEvent>() ? null : async (p, m) => { var e = new BeforeProviderRequestEvent(m, p); await Extensions.EmitAsync(e); return e.Payload; },
        OnHeaders = !Extensions.HasHandlers<BeforeProviderHeadersEvent>() ? null : async (h, m) => await Extensions.EmitAsync(new BeforeProviderHeadersEvent(m, h)),
        OnResponse = !Extensions.HasHandlers<AfterProviderResponseEvent>() ? null : async (s, h, m) => await Extensions.EmitAsync(new AfterProviderResponseEvent(m, s, h)),
        OnProviderEvent = !Extensions.HasHandlers<ProviderStreamEvent>() ? null : async (n, m) => await Extensions.EmitAsync(new ProviderStreamEvent(m, n)),
    };

    AssistantStream StreamModel(AgentContext ctx, IReadOnlyList<Message> messages, CancellationToken ct)
    {
        if (ctx.Model.Api == VirtualApi)
            return AssistantStream.Defer(ctx.Model, async () => { var (m, l) = await RouteAsync(ctx.Model, messages); ctx.ThinkingLevel = m.Clamp(l); return Send(m, l); }, ct);
        return Send(ctx.Model, ctx.ThinkingLevel);
        AssistantStream Send(Model m, ThinkingLevel l) { var o = Options(m, l); _warmer.Started(m, messages, o); return Services.Models.Stream(m, messages, o, ct); }
    }

    /// <summary>The real model that the last request of a virtual model went to.</summary>
    public Model? RoutedModel { get; private set; }

    async Task<(Model, ThinkingLevel)> RouteAsync(Model model, IReadOnlyList<Message> messages)
    {
        var v = Extensions.VirtualModels.GetValueOrDefault(model.Key) ?? throw new ProviderException($"The extension that provides {model.Key} is not loaded");
        var state = Store.Branch().LastOrDefault(e => e.Type == "custom" && e["customType"] == VirtualState && e.Raw["data"].Get("model").Str() == model.Key)?.Raw["data"].Get("state");
        var r = await v.Route(new(messages, ThinkingLevel, state?.DeepClone()), Extensions.Context);
        if (r.Model.Api == VirtualApi) throw new ProviderException($"{model.Key} was routed to another virtual model");
        if (r.State is not null && !JsonNode.DeepEquals(r.State, state)) Store.AppendCustom(VirtualState, new JsonObject { ["model"] = model.Key, ["state"] = r.State.DeepClone() });
        RoutedModel = r.Model;
        return (r.Model, r.ThinkingLevel ?? ThinkingLevel);
    }

    public async Task AbortAsync()
    {
        Task idle;
        lock (_lock) { _run?.Cancel(); _compaction?.Cancel(); idle = _idle.Task; }
        await idle;
    }
    public Task WaitForIdleAsync(CancellationToken ct = default) { lock (_lock) return _idle.Task.WaitAsync(ct); }

    // ---- Compaction ----

    async Task<bool> CompactIfNeededAsync(CancellationToken ct)
    {
        if (Model is not { ContextWindow: > 0 } m || Settings.Compaction(m) is not { Enabled: true } s) return false;
        return Store.EstimateTokens() > m.ContextWindow - s.ReserveTokens && await CompactAsync(CompactionReason.Threshold, null, false, ct) is not null;
    }

    /// <summary>Compacts now. Stops a running turn first. Throws when it fails or there is nothing to compact.</summary>
    public async Task<CompactionResult> CompactAsync(string? instructions = null)
    {
        await AbortAsync();
        CheckModel();
        CancellationTokenSource c;
        TaskCompletionSource idle;
        lock (_lock) { if (_running || _compacting) throw new InvalidOperationException("The agent is busy"); _compacting = true; _idle = idle = new(TaskCreationOptions.RunContinuationsAsynchronously); _compaction = c = new(); }
        try { return await CompactAsync(CompactionReason.Manual, instructions, false, c.Token) ?? throw new InvalidOperationException("Nothing to compact"); }
        finally { lock (_lock) { _compacting = false; _compaction = null; } c.Dispose(); idle.TrySetResult(); }
    }

    async Task<CompactionResult?> CompactAsync(CompactionReason reason, string? instructions, bool willRetry, CancellationToken ct)
    {
        var plan = Compaction.Plan(Store, Settings.Compaction(Model).KeepRecentTokens);
        if (plan is null) return null;
        await EmitAsync(new CompactionStartEvent(reason));
        string? error; var aborted = false;
        try
        {
            var before = new SessionBeforeCompactEvent(reason, [.. plan.Summarize, .. plan.TurnPrefix], plan.PreviousSummary, plan.FirstKeptId, plan.TokensBefore, instructions, ct);
            await Extensions.EmitAsync(before);
            if (before.Cancel) throw new OperationCanceledException("Compaction cancelled");
            ct.ThrowIfCancellationRequested();
            var custom = before.Summary is not null;
            var (summary, usage, details) = custom ? (before.Summary!, before.Usage, before.Details) : await Compaction.RunAsync(plan, instructions, SummarizeAsync, ct);
            ct.ThrowIfCancellationRequested();
            var id = Store.AppendCompaction(summary, before.FirstKeptEntryId, plan.TokensBefore, usage, details, custom);
            var result = new CompactionResult(summary, before.FirstKeptEntryId, plan.TokensBefore, Store.EstimateTokens(), usage, details);
            await Extensions.EmitAsync(new SessionCompactEvent(reason, Store.Find(id)!.Raw));
            Observe(new CompactionEndEvent(reason, result, false, willRetry, null));
            return result;
        }
        catch (OperationCanceledException e) { error = e.Message; aborted = true; }
        catch (Exception e) { error = e.Message; }
        await Extensions.EmitAsync(new SessionCompactFailedEvent(reason, aborted ? null : error, aborted));
        Observe(new CompactionEndEvent(reason, null, aborted, false, aborted ? null : error));
        return reason == CompactionReason.Manual ? throw (aborted ? new OperationCanceledException("Compaction cancelled") : new InvalidOperationException(error)) : null;
    }

    async Task<(string, Usage)> SummarizeAsync(string system, string prompt, CancellationToken ct)
    {
        var model = Model!; var level = ThinkingLevel;
        var messages = Transcript.Of(system, null, new UserMessage(prompt));
        if (model.Api == VirtualApi) (model, level) = await RouteAsync(model, messages);
        var r = Settings.Retry;
        for (var attempt = 0; ; attempt++)
        {
            var reply = await Services.Models.Stream(model, messages, Options(model, level) with { CacheRetention = CacheRetention.None }, ct).Result;
            ct.ThrowIfCancellationRequested();
            if (reply.StopReason == StopReason.Length) throw new InvalidOperationException("The summary hit the output limit and is incomplete");
            if (reply.StopReason != StopReason.Error)
            {
                if (attempt > 0) await EmitAsync(new RetryEndEvent(true, attempt, null, true));
                return reply.Text.Length > 0 ? (reply.Text, reply.Usage) : throw new InvalidOperationException("The model returned no summary");
            }
            if (r.Enabled && attempt < r.MaxRetries && ModelFailures.IsRetryable(reply) && await WaitRetryAsync(attempt + 1, r, reply.ErrorMessage!, true, ct)) continue;
            if (attempt > 0) await EmitAsync(new RetryEndEvent(false, attempt, reply.ErrorMessage, true));
            throw new InvalidOperationException("Summarization failed: " + reply.ErrorMessage);
        }
    }

    public ContextUsage? GetContextUsage()
    {
        if ((Model?.Api == VirtualApi ? RoutedModel ?? Model : Model) is not { ContextWindow: > 0 } m) return null;
        var branch = Store.Branch();
        var c = branch.ToList().FindLastIndex(e => e.Type == "compaction");
        // Right after a compaction nothing has measured the new context yet.
        if (c >= 0 && !branch.Skip(c + 1).Any(e => e.Message is AssistantMessage { StopReason: not (StopReason.Error or StopReason.Aborted) })) return new(null, m.ContextWindow, null);
        var t = Store.EstimateTokens();
        return new(t, m.ContextWindow, 100.0 * t / m.ContextWindow);
    }

    // ---- Tree ----

    /// <summary>Continues the conversation at another entry. For a user message, its text comes back for editing and the position is before it.</summary>
    public async Task<TreeNavigation> NavigateTreeAsync(string targetId, bool summarize = false, string? instructions = null, string? label = null)
    {
        if (IsStreaming || IsCompacting) throw new InvalidOperationException("Wait until the agent has finished");
        var target = Store.Find(targetId) ?? throw new ArgumentException($"Entry {targetId} not found");
        var old = Store.LeafId;
        var edit = target.Message is UserMessage or CustomMessage;
        var leaf = edit ? target.ParentId : targetId;
        if (targetId == old && !edit) return new(true);
        var e = new SessionBeforeTreeEvent(targetId, old, summarize, instructions);
        CancellationTokenSource c; TaskCompletionSource idle;
        lock (_lock) { _compacting = true; _compaction = c = new(); _idle = idle = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        try
        {
            await Extensions.EmitAsync(e);
            if (e.Cancel) return new(false);
            var from = Store.Branch(old).ToList();
            var keep = leaf is null ? [] : Store.Branch(leaf).Select(x => x.Id).ToHashSet();
            var left = old is null ? [] : from.Where(x => !keep.Contains(x.Id)).ToList();
            (string Summary, Usage? Usage, JsonNode? Details)? s = null;
            if (summarize && e.Summary is not null) s = (e.Summary, null, null);
            else if (summarize && left.Count > 0)
            {
                CheckModel();
                if (await Compaction.SummarizeBranchAsync(left, Model!.ContextWindow - Settings.Int("branchSummary.reserveTokens", 16384), e.Instructions, SummarizeAsync, c.Token) is { } r) s = r;
            }
            var labelled = targetId;
            if (s is { } sum) labelled = Store.BranchWithSummary(leaf, old!, sum.Summary, sum.Usage, sum.Details, e.Summary is not null); else Store.MoveTo(leaf);
            if (label is not null) Store.SetLabel(labelled, label);
        }
        catch (OperationCanceledException) { return new(false); }
        finally { lock (_lock) { _compacting = false; _compaction = null; } c.Dispose(); idle.TrySetResult(); }
        SelectInitialTools();
        await EmitAsync(new SessionTreeEvent(old, Store.LeafId));
        return new(true, edit ? target.Message!.PreviewText() : null);
    }

    public IReadOnlyList<(string Id, string Text)> UserMessages => Store.Branch().Where(e => e.Message is UserMessage).Select(e => (e.Id, e.Message!.PreviewText())).Where(x => x.Item2.Length > 0).ToList();

    public SessionStats Stats()
    {
        int u = 0, a = 0, c = 0, r = 0, n = 0;
        foreach (var m in Store.Entries.Select(e => e.Message)) { if (m is null or SystemMessage) continue; n++; if (m is UserMessage) u++; else if (m is AssistantMessage x) { a++; c += x.ToolCalls.Count(); } else if (m is ToolResultMessage) r++; }
        return new(u, a, c, r, n, TotalUsage);
    }

    // ---- User commands ----

    /// <summary>Runs a <c>!</c> command of the user and adds it to the conversation.</summary>
    public async Task<BashExecutionMessage> ExecuteBashAsync(string command, bool exclude = false, Action<string>? onOutput = null)
    {
        var e = new UserBashEvent(command, exclude);
        await Extensions.EmitAsync(e);
        var m = new BashExecutionMessage { Command = e.Command, ExcludeFromContext = exclude ? true : null };
        if (e.Cancel) { m.Cancelled = true; return m; }
        if (e.Output is not null) (m.Output, m.ExitCode) = (e.Output, e.ExitCode);
        else
        {
            var output = new OutputBuffer("tausharp-bash"); var decoder = System.Text.Encoding.UTF8.GetDecoder();
            using var c = new CancellationTokenSource(); _bash = c;
            try
            {
                var powershell = OperatingSystem.IsWindows() && !ActiveTools.Contains("bash") && ActiveTools.Contains("powershell");
                var shell = powershell ? ShellRunner.PowerShell() : ShellRunner.Bash(Settings.Str("shellPath"));
                var text = powershell ? ShellRunner.PowerShellCommand(e.Command, shell) : Settings.Str("shellCommandPrefix") is { Length: > 0 } p ? p + "\n" + e.Command : e.Command;
                m.ExitCode = await ShellRunner.RunAsync(shell, text, Cwd, d =>
                {
                    output.Append(d);
                    var chars = new char[decoder.GetCharCount(d, 0, d.Length)]; decoder.GetChars(d, 0, d.Length, chars, 0);
                    var chunk = new string(chars); onOutput?.Invoke(chunk); Observe(new BashOutputEvent(chunk));
                }, ct: c.Token);
            }
            catch (OperationCanceledException) { m.Cancelled = true; }
            finally { _bash = null; output.Close(); }
            var (t, _) = output.Snapshot("");
            (m.Output, m.Truncated, m.FullOutputPath) = (t.Content, t.Truncated, output.File);
        }
        lock (_lock) if (_running) { _held.Add(m); return m; }
        await AppendAsync(m);
        return m;
    }
    public void AbortBash() => _bash?.Cancel();

    // ---- Lifetime ----

    /// <summary>Reads settings, resources and extensions again, keeping the conversation.</summary>
    public Task ReloadAsync() => ReloadAsync(null);
    /// <param name="loaded">Runs when the new extensions are loaded and before they start.</param>
    public async Task ReloadAsync(Action? loaded)
    {
        await AbortAsync();
        await EmitAsync(new SessionShutdownEvent(SessionShutdownReason.Reload));
        var active = ActiveTools;
        await Extensions.DisposeAsync();
        Settings.Reload();
        Services.Models.ReloadModelsJson();
        await Resources.ReloadAsync();
        Extensions = new(this, _config.Flags);
        await LoadExtensionsAsync();
        lock (_lock)
        {
            foreach (var n in active) if (!_tools.ContainsKey(n)) _awaited.Add(n);
            var configured = _selection.IsAllowList ? [] : Settings.List("defaultTools").Where(t => t.StartsWith('+')).Select(t => t[1..]);
            var added = _tools.Values.Where(t => t.Source != "builtin" && Declarable(t.Tool) && (_selection.IsAllowList ? _selection.Listed(t.Tool.Name) : t.Tool.ActiveByDefault)).Select(t => t.Tool.Name);
            SetActiveCore(active.Concat(added).Concat(configured).ToList());
        }
        if (Model is { } m) Model = Services.Models.Find(m.Provider, m.Id) ?? m;
        loaded?.Invoke();
        await StartAsync(SessionStartReason.Reload);
    }

    /// <summary>Starts an independent session for an extension.</summary>
    internal async Task<IAgentSession> CreateChildAsync(AgentSessionOptions o, string creator, CancellationToken ct)
    {
        var cwd = Path.GetFullPath(o.Cwd ?? Cwd);
        var dir = Store.Persisted && cwd == Cwd ? Store.Directory : SessionStore.DirectoryFor(cwd, Services.AgentDir);
        var store = o.SessionFile is { } f ? SessionStore.Open(f) : o.InMemory ? SessionStore.InMemory(cwd) : SessionStore.Create(cwd, dir);
        var settings = cwd == Cwd || Settings.GlobalFile is null ? Settings : new Settings(Services.AgentDir, cwd, new TrustStore(Services.AgentDir).Get(cwd) ?? false);
        var resources = cwd == Cwd ? Resources.Clone() : new ResourceLoader(Services, settings, cwd, new());
        if (cwd != Cwd) await resources.ReloadAsync();
        if (o.SystemPrompt is not null) resources.SystemPrompt = o.SystemPrompt;
        if (o.AppendSystemPrompt is not null) resources.AppendSystemPrompt = string.Join("\n\n", new[] { resources.AppendSystemPrompt, o.AppendSystemPrompt }.Where(x => !string.IsNullOrEmpty(x)));
        ct.ThrowIfCancellationRequested();
        var s = await CreateAsync(new()
        {
            Services = Services, Store = store, Settings = settings, Resources = resources, Model = o.Model ?? (o.SessionFile is null ? Model : null), ThinkingLevel = o.ThinkingLevel ?? (o.SessionFile is null ? ThinkingLevel : null),
            Tools = o.Tools is null ? new() : new(o.Tools.Concat(o.CustomTools.Select(t => t.Name)).ToList(), None: o.Tools.Count + o.CustomTools.Count == 0), CustomTools = o.CustomTools, IncludeExtension = o.IncludeExtension ?? (n => n != creator),
            Flags = o.Flags?.ToDictionary() ?? [],
        });
        s.UI = o.UI;
        if (o.Name is not null) s.Name = o.Name;
        await s.StartAsync(o.SessionFile is null ? SessionStartReason.New : SessionStartReason.Resume);
        return s;
    }

    public ValueTask DisposeAsync() => DisposeAsync(SessionShutdownReason.Quit);
    bool _disposed;
    public async ValueTask DisposeAsync(SessionShutdownReason reason)
    {
        lock (_lock) { if (_disposed) return; _disposed = true; }
        AbortBash();
        await AbortAsync();
        _warmer.Stop();
        // A model chosen after the last answer is still the one to go on with.
        if (Store.Entries.Any(e => e.Message is AssistantMessage)) RecordSelection();
        await EmitAsync(new SessionShutdownEvent(reason));
        await Extensions.DisposeAsync();
    }

    // ---- Cache warming ----

    readonly CacheWarmer _warmer;
    public string CacheWarmingStatus => _warmer.Status;

    /// <summary>
    /// Keeps the provider's prompt cache alive while a tool runs for long or the user thinks, by repeating the last request
    /// with one output token. Only when the expected savings exceed the cost.
    /// </summary>
    sealed class CacheWarmer(AgentSession s)
    {
        CancellationTokenSource? _stop; bool _idle; DateTime _started;
        public string Status { get; private set; } = "Inactive (waiting for first request)";

        public void Stop() { Interlocked.Exchange(ref _stop, null)?.Cancel(); }
        string Mode => s.Settings.Str("cacheWarming", "idle");

        public void Started(Model m, IReadOnlyList<Message> messages, StreamOptions o)
        {
            Stop();
            var ttl = (o.CacheRetention == CacheRetention.Long ? m.PromptCache?.Long : o.CacheRetention == CacheRetention.Short ? m.PromptCache?.Short : null) ?? 0;
            if (Mode == "off") { Status = "Inactive (cache warming disabled)"; return; }
            // Fixed thinking budgets need more than one output token, so such requests cannot be repeated cheaply.
            if (ttl <= 10 || o.Reasoning != ThinkingLevel.Off && m.Api == "anthropic-messages" && !m.Compat("forceAdaptiveThinking")) { Status = "Inactive (cache lifetime unavailable)"; return; }
            (_idle, _started) = (false, DateTime.UtcNow);
            var c = _stop = new();
            _ = LoopAsync(m, messages.ToList(), o with { MaxTokens = 1, MaxRetries = 0, OnPayload = null }, TimeSpan.FromSeconds(Math.Min(ttl * 0.9, ttl - 10)), c.Token);
        }

        public void Settled() { _idle = true; if (Mode == "streaming") { Stop(); Status = "Inactive (agent run settled)"; } }

        async Task LoopAsync(Model m, List<Message> messages, StreamOptions o, TimeSpan delay, CancellationToken ct)
        {
            try
            {
                while (true)
                {
                    Status = $"Scheduled for {DateTime.Now + delay:t}";
                    await Task.Delay(delay, ct);
                    if (DateTime.UtcNow - _started > TimeSpan.FromMinutes(_idle ? 30 : 60)) { Status = "Inactive (time limit reached)"; return; }
                    var last = s.Store.Branch().Select(e => e.Message).OfType<AssistantMessage>().LastOrDefault()?.Usage;
                    var tokens = last is null ? 0 : last.Input + last.CacheRead + last.CacheWrite;
                    double Price(Usage u) { m.ApplyCost(u); return u.Cost.Total; }
                    double hit = Price(new() { CacheRead = tokens }), miss = Price(m.Cost.CacheWrite > 0 ? new() { CacheWrite = tokens } : new() { Input = tokens }), cost = Price(new() { CacheRead = tokens, Output = 1 });
                    var savings = (_idle ? 0.15 : 1) * Math.Max(0, miss - hit) - cost;
                    var e = new CacheWarmingDecisionEvent(m, tokens, savings, savings >= 0.05);
                    await s.Extensions.EmitAsync(e);
                    if (!e.Warm) { Status = $"Stopped (expected savings ${savings:0.000})"; return; }
                    var r = await s.Services.Models.Stream(m, messages, o, ct).Result;
                    if (r.StopReason is not (StopReason.Error or StopReason.Aborted))
                    {
                        s.Store.AppendUsage("cache_warm", r.Provider, r.Model, r.Usage);
                        if (s.Settings.Bool("notices.cacheWarming")) s.Notice($"Cache warmed: ${r.Usage.Cost.Total:0.0000}", NotifyLevel.Info);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Status = $"Inactive ({e.Message})"; }
        }
    }
}
