using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using TauSharp.Agent;
using TauSharp.Ai;
using TauSharp.Extensibility;
using TauSharp.Tui;

namespace TauSharp.CodingAgent;

public sealed record RegisteredCommand(string Name, CommandDefinition Definition, LoadedExtension Extension);
public sealed record RegisteredShortcut(string Key, string Description, Func<IExtensionContext, Task> Handler, LoadedExtension Extension);
public sealed record RegisteredFlag(string Name, FlagType Type, string Description, object? Default, LoadedExtension Extension);

/// <summary>An extension's page in the settings, with what it needs to read its fields.</summary>
/// <param name="Extension">Name of the extension. Another one with the same name gets a number, as with commands.</param>
public sealed record RegisteredSettings(string Extension, SettingsPage Page, ISettingsContext Context)
{
    /// <summary>The fields with their current values. Runs code of the extension, so it may throw, and must stay off the thread that draws.</summary>
    public IReadOnlyList<SettingsField> Read() => Page.Fields(Context);
}

/// <summary>One extension instance and everything it registered.</summary>
public sealed class LoadedExtension(ExtensionFactory factory)
{
    public ExtensionFactory Factory => factory;
    public string Name => factory.Name;
    internal Dictionary<Type, List<Func<ExtensionEvent, IExtensionContext, Task>>> Handlers { get; } = [];
    public OrderedDictionary<string, ToolDefinition> Tools { get; } = [];
    public OrderedDictionary<string, RegisteredCommand> Commands { get; } = [];
    public SettingsPage? Settings { get; internal set; }
    public Dictionary<string, Func<CustomMessageView, ITheme, IComponent?>> MessageRenderers { get; } = [];
    public Dictionary<string, Func<JsonNode?, ITheme, IComponent?>> EntryRenderers { get; } = [];
    public List<Func<string, ToolRenderer?>> ToolRenderers { get; } = [];
    public List<Func<string, string>> MarkdownTransformers { get; } = [];
}

/// <summary>Creates the extensions of one session, dispatches events to them and implements their API.</summary>
public sealed class ExtensionHost : IAsyncDisposable
{
    readonly Lock _lock = new();
    readonly List<LoadedExtension> _extensions = [];
    readonly EventBus _bus;
    readonly OrderedDictionary<string, McpServerRegistration> _mcp = [];
    readonly List<PendingNamespace> _pending = [];
    readonly List<string> _providers = [];
    bool _closed, _ready;

    public ExtensionHost(AgentSession session, IReadOnlyDictionary<string, object?> flags)
    {
        Session = session; FlagValues = flags;
        _bus = new(e => Report("events", e));
        Context = new HostContext(session); CommandContext = new CommandContext(session);
    }

    public AgentSession Session { get; }
    public IExtensionContext Context { get; }
    public IExtensionCommandContext CommandContext { get; }
    public IReadOnlyDictionary<string, object?> FlagValues { get; }
    public IReadOnlyList<LoadedExtension> Extensions { get { lock (_lock) return _extensions.ToList(); } }
    public List<Diagnostic> Errors { get; } = [];
    public Dictionary<string, RegisteredFlag> Flags { get; } = [];
    public OrderedDictionary<string, RegisteredShortcut> Shortcuts { get; } = [];
    public Dictionary<string, VirtualModel> VirtualModels { get; } = [];
    public IReadOnlyList<McpServerRegistration> McpServers { get { lock (_lock) return _mcp.Values.ToList(); } }
    /// <summary>True when an MCP client is loaded.</summary>
    public bool HandlesMcp => HasHandlers<McpServersChangeEvent>();

    public async Task LoadAsync(IEnumerable<ExtensionFactory> factories)
    {
        foreach (var f in factories)
        {
            var e = new LoadedExtension(f);
            try { await f.Create().InitializeAsync(new Api(this, e)); lock (_lock) _extensions.Add(e); }
            catch (Exception x) { Errors.Add(new("Failed to load extension: " + x.Message, f.Path ?? f.Display, true)); }
        }
        _ready = true;
        if (McpServers.Count > 0) await EmitAsync(new McpServersChangeEvent(McpServers));
    }

    void Report(string what, Exception e, LoadedExtension? x = null) => Session.Notice($"Extension {x?.Name} failed in {what}: {e.Message}".Replace("  ", " "), NotifyLevel.Error, e);

    // ---- Events ----

    public bool HasHandlers<T>() where T : ExtensionEvent { lock (_lock) return _extensions.Any(e => e.Handlers.ContainsKey(typeof(T))); }

    public async Task EmitAsync(ExtensionEvent e)
    {
        List<(LoadedExtension, Func<ExtensionEvent, IExtensionContext, Task>)>? list = null;
        lock (_lock) foreach (var x in _extensions) if (x.Handlers.TryGetValue(e.GetType(), out var hs)) foreach (var h in hs) (list ??= []).Add((x, h));
        if (list is null) return;
        foreach (var (x, h) in list)
        {
            try { await h(e, Context); }
            catch (Exception error) when (e is ToolCallEvent t)
            {
                // A broken permission check must not let the call through.
                t.Block($"Extension {x.Name} failed while checking the call: {error.Message}");
            }
            catch (Exception error) when (error is not OperationCanceledException || !Session.Signal.IsCancellationRequested) { Report(e.GetType().Name, error, x); }
            catch (OperationCanceledException) { }
            if (e is CancellableEvent { Cancel: true } or ToolCallEvent { Blocked: true } or InputEvent { Handled: true } or ProjectTrustEvent { Trusted: not null }) break;
        }
    }

    // ---- Lookups ----

    /// <summary>Tools of all extensions; the last registration of a name wins.</summary>
    public IReadOnlyList<(ToolDefinition Tool, LoadedExtension Extension)> Tools
    {
        get
        {
            var r = new OrderedDictionary<string, (ToolDefinition, LoadedExtension)>();
            lock (_lock) foreach (var x in _extensions) foreach (var t in x.Tools.Values) r[t.Name] = (t, x);
            return r.Values.ToList();
        }
    }

    /// <summary>Commands by invocation name. Later duplicates get a number, such as <c>name:2</c>.</summary>
    public IReadOnlyDictionary<string, RegisteredCommand> Commands
    {
        get
        {
            var r = new OrderedDictionary<string, RegisteredCommand>();
            lock (_lock) foreach (var x in _extensions) foreach (var c in x.Commands.Values) { var n = c.Name; for (var i = 2; !r.TryAdd(n, c); i++) n = $"{c.Name}:{i}"; }
            return r;
        }
    }

    /// <summary>The settings pages of all extensions by title.</summary>
    public IReadOnlyList<RegisteredSettings> SettingsPages
    {
        get
        {
            var context = new SettingsContext(Session.Services.AgentDir, Session.Services.Models.Credentials, Session.ModelView);
            var r = new Dictionary<string, RegisteredSettings>();
            lock (_lock) foreach (var x in _extensions) if (x.Settings is { } page) { var n = x.Name; for (var i = 2; !r.TryAdd(n, new(n, page, context)); i++) n = $"{x.Name}:{i}"; }
            return [.. r.Values.OrderBy(s => s.Page.Title, StringComparer.CurrentCultureIgnoreCase)];
        }
    }
    sealed record SettingsContext(string AgentDir, ICredentialStore Credentials, IModelView Models) : ISettingsContext;

    T? Last<T>(Func<LoadedExtension, T?> pick) where T : class { lock (_lock) return _extensions.AsEnumerable().Reverse().Select(pick).FirstOrDefault(x => x is not null); }
    public Func<CustomMessageView, ITheme, IComponent?>? MessageRenderer(string type) => Last(x => x.MessageRenderers.GetValueOrDefault(type));
    public Func<JsonNode?, ITheme, IComponent?>? EntryRenderer(string type) => Last(x => x.EntryRenderers.GetValueOrDefault(type));
    public ToolRenderer? ToolRenderer(string tool) => Last(x => x.ToolRenderers.AsEnumerable().Reverse().Select(r => { try { return r(tool); } catch (Exception e) { Report("a tool renderer", e, x); return null; } }).FirstOrDefault(r => r is not null));
    public string TransformMarkdown(string text)
    {
        foreach (var x in Extensions) foreach (var t in x.MarkdownTransformers) try { text = t(text); } catch (Exception e) { Report("a markdown transformer", e, x); }
        return text;
    }

    public ValueTask DisposeAsync()
    {
        lock (_lock) { _closed = true; _extensions.Clear(); }
        foreach (var p in _providers) Session.Services.Models.Unregister(p, this);
        _bus.Clear();
        return ValueTask.CompletedTask;
    }

    // ---- API ----

    sealed class Subscription(Action remove) : IDisposable { Action? _remove = remove; public void Dispose() => Interlocked.Exchange(ref _remove, null)?.Invoke(); }

    sealed class EventBus(Action<Exception> report) : IEventBus
    {
        readonly ConcurrentDictionary<string, List<Func<object?, Task>>> _channels = [];
        public IDisposable On(string channel, Func<object?, Task> handler)
        {
            var l = _channels.GetOrAdd(channel, _ => []);
            lock (l) l.Add(handler);
            return new Subscription(() => { lock (l) l.Remove(handler); });
        }
        public async Task EmitAsync(string channel, object? data)
        {
            if (!_channels.TryGetValue(channel, out var l)) return;
            List<Func<object?, Task>> now; lock (l) now = [.. l];
            foreach (var h in now) try { await h(data); } catch (Exception e) { report(e); }
        }
        public void Clear() => _channels.Clear();
    }

    sealed class Api(ExtensionHost host, LoadedExtension x) : IExtensionApi
    {
        AgentSession S => host._closed ? throw new InvalidOperationException("This extension instance is no longer active, because the session was replaced or reloaded") : host.Session;
        ModelRegistry Models => S.Services.Models;

        public string ExtensionName => x.Name;
        public IDisposable On<TEvent>(Func<TEvent, IExtensionContext, Task> handler) where TEvent : ExtensionEvent
        {
            Func<ExtensionEvent, IExtensionContext, Task> h = (e, c) => handler((TEvent)e, c);
            lock (host._lock) { if (!x.Handlers.TryGetValue(typeof(TEvent), out var l)) x.Handlers[typeof(TEvent)] = l = []; l.Add(h); }
            return new Subscription(() => { lock (host._lock) if (x.Handlers.TryGetValue(typeof(TEvent), out var l)) { l.Remove(h); if (l.Count == 0) x.Handlers.Remove(typeof(TEvent)); } });
        }

        public void RegisterTool(ToolDefinition tool) { var s = S; lock (host._lock) { x.Tools.Remove(tool.Name); x.Tools[tool.Name] = tool; } if (host._ready) s.RefreshTools(); }
        public void UnregisterTool(string name) { var s = S; lock (host._lock) x.Tools.Remove(name); if (host._ready) s.RefreshTools(); }
        public IReadOnlyList<ToolInfo> GetAllTools() => S.AllTools;
        public IReadOnlyList<string> GetActiveTools() => S.ActiveTools;
        public void SetActiveTools(IEnumerable<string> names) => S.SetActiveTools(names);
        public Task<ToolResult> CallToolAsync(string name, JsonObject arguments, ToolInvocation? parent, CancellationToken ct) => S.CallNestedAsync(name, arguments, parent, ct);

        public void RegisterCommand(string name, CommandDefinition command) { _ = S; lock (host._lock) x.Commands[name] = new(name, command, x); }
        public IReadOnlyList<CommandInfo> GetCommands() => S.Commands;
        public void RegisterShortcut(string key, string description, Func<IExtensionContext, Task> handler) { lock (host._lock) host.Shortcuts[key.ToLowerInvariant()] = new(key.ToLowerInvariant(), description, handler, x); }
        public void RegisterFlag(string name, FlagType type, string description, object? defaultValue) { lock (host._lock) host.Flags[name] = new(name, type, description, defaultValue, x); }
        public object? GetFlag(string name) => host.FlagValues.TryGetValue(name, out var v) ? v : host.Flags.GetValueOrDefault(name)?.Default;

        public void RegisterSettings(SettingsPage page) { _ = S; lock (host._lock) x.Settings = page; }

        public void RegisterMessageRenderer(string customType, Func<CustomMessageView, ITheme, IComponent?> render) => x.MessageRenderers[customType] = render;
        public void RegisterToolRenderer(Func<string, ToolRenderer?> resolve) => x.ToolRenderers.Add(resolve);
        public void RegisterEntryRenderer(string customType, Func<JsonNode?, ITheme, IComponent?> render) => x.EntryRenderers[customType] = render;
        public void RegisterMarkdownTransformer(Func<string, string> transform) => x.MarkdownTransformers.Add(transform);

        void Track(string id) { lock (host._lock) if (!host._providers.Contains(id)) host._providers.Add(id); }
        public void RegisterProvider(string name, JsonObject config) { Models.Register(name, config, host); Track(name); }
        public void RegisterProvider(ProviderDefinition provider) { Models.Register(provider, host); Track(provider.Id); }
        public void UnregisterProvider(string name) => Models.Unregister(name, host);
        public void RegisterChatApi(IChatApi api) => Models.Register(api);
        public void RegisterImageApi(IImageApi api) => Models.Register(api);
        public void RegisterClassifierApi(IClassifierApi api) => Models.Register(api);
        public void RegisterVirtualModel(VirtualModel m)
        {
            host.VirtualModels[$"{m.Provider}/{m.Id}"] = m;
            var known = Models.GetProvider(m.Provider) is not null;
            var others = host.VirtualModels.Values.Where(v => v.Provider == m.Provider).Select(v => (JsonNode)new JsonObject
            {
                ["id"] = v.Id, ["name"] = v.Name, ["api"] = AgentSession.VirtualApi, ["contextWindow"] = v.ContextWindow, ["maxTokens"] = v.MaxTokens, ["reasoning"] = true,
                ["thinkingLevelMap"] = new JsonObject { ["xhigh"] = "xhigh", ["max"] = "max" }, ["input"] = new JsonArray("text", "image"),
            });
            var config = new JsonObject { ["models"] = new JsonArray([.. others]) };
            if (!known) { config["apiKey"] = "none"; config["baseUrl"] = "http://virtual.invalid"; }
            RegisterProvider(m.Provider, config);
        }
        public async Task<bool> SetModelAsync(Model model) { if (!Models.HasAuth(model.Provider)) return false; await S.SetModelAsync(model); return true; }
        public ThinkingLevel ThinkingLevel { get => S.ThinkingLevel; set => S.ThinkingLevel = value; }

        public void SendMessage(CustomMessageInput message, MessageDelivery delivery, bool triggerTurn) => S.SendCustomMessage(message, delivery, triggerTurn);
        public void SendUserMessage(string text, MessageDelivery delivery, IReadOnlyList<ImageContent>? images, bool expand) => S.SendUserMessage(text, delivery, images, expand);
        public void AppendEntry(string customType, JsonNode? data) => S.AppendCustomEntry(customType, data);
        public void AppendUsage(string kind, string provider, string model, Usage usage) => S.Store.AppendUsage(kind, provider, model, usage);
        public string? SessionName { get => S.Name; set => S.Name = value; }
        public void SetLabel(string entryId, string? label) => S.Store.SetLabel(entryId, label);

        public void RegisterMcpServer(string name, JsonObject config) { lock (host._lock) host._mcp[name] = new(name, (JsonObject)config.DeepClone(), x.Name); McpChanged(); }
        public void UnregisterMcpServer(string name) { lock (host._lock) if (!host._mcp.Remove(name)) return; McpChanged(); }
        void McpChanged() { if (host._ready) _ = Task.Run(() => host.EmitAsync(new McpServersChangeEvent(host.McpServers))); }
        public IReadOnlyList<McpServerRegistration> GetMcpServers() => host.McpServers;
        public void RegisterPendingNamespace(ToolNamespace ns, Task ready)
        {
            var p = new PendingNamespace(ns, ready);
            lock (host._lock) host._pending.Add(p);
            ready.ContinueWith(_ => { lock (host._lock) host._pending.Remove(p); }, TaskScheduler.Default);
        }
        public IReadOnlyList<PendingNamespace> GetPendingNamespaces() { lock (host._lock) return host._pending.ToList(); }

        public async Task<IAgentSession> CreateAgentSessionAsync(AgentSessionOptions o, CancellationToken ct) => await S.CreateChildAsync(o, x.Name, ct);
        public Task<ExecResult> ExecAsync(string command, IEnumerable<string> args, string? cwd, TimeSpan? timeout, CancellationToken ct) => Exec.RunAsync(command, args, cwd ?? S.Cwd, timeout, ct);
        public JsonObject GetSettings() => S.Settings.Snapshot();
        public IEventBus Events => host._bus;
    }
}

public static class Exec
{
    /// <summary>Runs a program without a shell and collects its output.</summary>
    public static async Task<ExecResult> RunAsync(string command, IEnumerable<string> args, string cwd, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var file = OperatingSystem.IsWindows() && !Path.IsPathRooted(command) ? ShellRunner.FindOnPath(command) ?? command : command;
        var psi = new ProcessStartInfo(file) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start " + command);
        p.StandardInput.Close();
        var o = p.StandardOutput.ReadToEndAsync(CancellationToken.None); var e = p.StandardError.ReadToEndAsync(CancellationToken.None);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout is { } t) stop.CancelAfter(t);
        var killed = false;
        try { await p.WaitForExitAsync(stop.Token); }
        catch (OperationCanceledException) { killed = true; try { p.Kill(true); } catch (InvalidOperationException) { } await p.WaitForExitAsync(CancellationToken.None); }
        ct.ThrowIfCancellationRequested();
        return new(await o, await e, killed ? -1 : p.ExitCode, killed);
    }
}

class HostContext(AgentSession s) : IExtensionContext
{
    protected AgentSession Session => s;
    public string Cwd => s.Cwd;
    public string AgentDir => s.Services.AgentDir;
    public RunMode Mode => s.Mode;
    public bool HasUI => s.UI is not null;
    public bool IsProjectTrusted => s.Settings.ProjectTrusted;
    public IExtensionUI UI => s.UIProxy;
    ISessionView IExtensionContext.Session => s.Store;
    public IModelView Models => s.ModelView;
    public ICredentialStore Credentials => s.Services.Models.Credentials;
    public Model? Model => s.Model;
    public CancellationToken Signal => s.Signal;
    public bool IsIdle => !s.IsStreaming;
    public bool HasPendingMessages => s.PendingCount > 0;
    public string SystemPrompt => s.SystemPromptText;
    public ContextUsage? GetContextUsage() => s.GetContextUsage();
    public void Abort() => _ = s.AbortAsync();
    public void Shutdown() => s.Actions?.Shutdown();
    public void Compact(string? instructions) => _ = Task.Run(async () => { try { await s.CompactAsync(instructions); } catch (Exception e) { s.Notice("Compaction failed: " + e.Message, NotifyLevel.Error); } });
}

/// <summary>What only the owner of the session can do, because it replaces the session or ends the program.</summary>
public interface ISessionActions
{
    Task<bool> NewSessionAsync();
    Task<bool> ForkAsync(string entryId);
    Task<bool> SwitchSessionAsync(string path);
    Task ReloadAsync();
    void Shutdown();
}

sealed class CommandContext(AgentSession s) : HostContext(s), IExtensionCommandContext
{
    ISessionActions Actions => Session.Actions ?? throw new InvalidOperationException("Not available in a session that was started by an extension");
    public Task WaitForIdleAsync() => Session.WaitForIdleAsync();
    public Task<bool> NewSessionAsync() => Actions.NewSessionAsync();
    public Task<bool> ForkAsync(string entryId) => Actions.ForkAsync(entryId);
    public async Task<bool> NavigateTreeAsync(string targetId, bool summarize, string? instructions) => (await Session.NavigateTreeAsync(targetId, summarize, instructions)).Done;
    public Task<bool> SwitchSessionAsync(string sessionPath) => Actions.SwitchSessionAsync(sessionPath);
    public Task ReloadAsync() => Actions.ReloadAsync();
}

sealed class RegistryView(ModelRegistry r, Func<CancellationToken> signal) : IModelView
{
    public IReadOnlyList<Model> All => r.AllTypes;
    public IReadOnlyList<Model> Available => r.AvailableTypes;
    public Task<IReadOnlyDictionary<string, string>> RefreshAsync(IEnumerable<string>? providers, CancellationToken ct) => r.RefreshAsync(providers, ct);
    public Model? Find(string provider, string id) => r.GetModels(provider).FirstOrDefault(m => m.Id == id);
    public async Task<string?> GetApiKeyAsync(string provider, CancellationToken ct) => (await r.ResolveAuthAsync(provider, ct))?.ApiKey;
    CancellationToken Or(CancellationToken ct) => ct.CanBeCanceled ? ct : signal();
    public AssistantStream Stream(Model model, IReadOnlyList<Message> messages, StreamOptions? options, CancellationToken ct) => r.Stream(model, AppMessages.ToProvider(messages), options, Or(ct));
    public Task<ImageResult> GenerateImagesAsync(Model model, ImageRequest request, CancellationToken ct) => r.GenerateImagesAsync(model, request, null, Or(ct));
    public Task<JsonObject> ClassifyAsync(Model model, JsonObject state, JsonObject questions, IReadOnlyList<ImageContent>? images, CancellationToken ct) =>
        images is { Count: > 0 } && !model.Input.Contains("image") ? throw new ArgumentException($"{model.Key} does not take images") : r.ClassifyAsync(model, state, questions, new() { ClassifierImages = images ?? [] }, Or(ct));
}

/// <summary>Forwards to the user interface of the session, if it has one, and announces dialogs to extensions.</summary>
sealed class UIProxy(AgentSession s) : IExtensionUI
{
    static readonly TauSharp.CodingAgent.Theme Plain = TauSharp.CodingAgent.Theme.Parse(PlainJson());
    static string PlainJson() { var o = new JsonObject { ["name"] = "plain", ["appearance"] = "dark", ["colors"] = new JsonObject(TauSharp.CodingAgent.Theme.Dark.Colors.Keys.Select(k => KeyValuePair.Create(k, (JsonNode?)""))) }; return o.ToJsonString(); }
    IExtensionUI? U => s.UI;

    async Task<T> Dialog<T>(string title, T fallback, DialogOptions? d, Func<IExtensionUI, Task<T>> show)
    {
        if (U is not { } ui || d?.Cancel.IsCancellationRequested == true) return fallback;
        await s.EmitAsync(new UiPromptEvent(title, true));
        try { return await show(ui); }
        catch (OperationCanceledException) { return fallback; }
        finally { await s.EmitAsync(new UiPromptEvent(title, false)); }
    }
    public Task<string?> SelectAsync(string title, IReadOnlyList<string> options, DialogOptions? d) => Dialog<string?>(title, null, d, u => u.SelectAsync(title, options, d));
    public Task<bool> ConfirmAsync(string title, string message, DialogOptions? d) => Dialog(title, false, d, u => u.ConfirmAsync(title, message, d));
    public Task<string?> InputAsync(string title, string? placeholder, DialogOptions? d, bool secret) => Dialog<string?>(title, null, d, u => u.InputAsync(title, placeholder, d, secret));
    public Task<string?> EditorAsync(string title, string? prefill, DialogOptions? d) => Dialog<string?>(title, null, d, u => u.EditorAsync(title, prefill, d));
    public Task<T?> CustomAsync<T>(Func<ITheme, Action<T?>, IFocusable> factory, bool overlay) => Dialog("", default(T), null, u => u.CustomAsync(factory, overlay));
    public void Notify(string message, NotifyLevel level) { if (U is { } u) { s.Logger?.Notice(message, level); u.Notify(message, level); } else if (level != NotifyLevel.Info) s.Notice(message, level); }
    public void SetStatus(string key, string? text) => U?.SetStatus(key, text);
    public void SetWidget(string key, IReadOnlyList<string>? lines, WidgetPlacement p) => U?.SetWidget(key, lines, p);
    public void SetWidget(string key, Func<ITheme, IComponent> factory, WidgetPlacement p) => U?.SetWidget(key, factory, p);
    public void SetTitle(string title) => U?.SetTitle(title);
    public void SetWorkingMessage(string? message) => U?.SetWorkingMessage(message);
    public string EditorText { get => U?.EditorText ?? ""; set { if (U is { } u) u.EditorText = value; } }
    public bool OpenUrl(string url) => U?.OpenUrl(url) ?? false;
    public ITheme Theme => U?.Theme ?? Plain;
    public void SetFooter(Func<ITheme, IComponent>? f) => U?.SetFooter(f);
    public void SetHeader(Func<ITheme, IComponent>? f) => U?.SetHeader(f);
    public void RequestRender() => U?.RequestRender();
    public ITerminalUI? Terminal => U?.Terminal;
}
