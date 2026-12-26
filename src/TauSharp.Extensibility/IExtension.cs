using System.Text.Json.Nodes;
using TauSharp.Agent;
using TauSharp.Ai;
using TauSharp.Tui;

namespace TauSharp.Extensibility;

/// <summary>
/// Entry point of an extension. One instance is created per session runtime, so <c>/reload</c>, <c>/new</c> and <c>/resume</c>
/// create a new one. Register handlers, tools and commands here; open long-lived resources in <see cref="SessionStartEvent"/>
/// and close them in <see cref="SessionShutdownEvent"/>, because initialization also runs for commands that never start a session.
/// </summary>
public interface IExtension
{
    Task InitializeAsync(IExtensionApi tau);
}

/// <summary>Optional. Adds <c>tausharp &lt;name&gt; ...</c> shell subcommands, which run without a session.</summary>
public interface ICliCommandProvider
{
    IEnumerable<CliCommand> GetCliCommands();
}

/// <param name="Run">Gets the arguments after the command name and returns the exit code.</param>
public sealed record CliCommand(string Name, string Description, Func<IReadOnlyList<string>, ICliContext, CancellationToken, Task<int>> Run);

public interface ICliContext
{
    string Cwd { get; }
    string AgentDir { get; }
    /// <summary>Project config directory, <c>&lt;cwd&gt;/.tausharp</c>.</summary>
    string ProjectConfigDir { get; }
    bool IsProjectTrusted { get; }
    bool IsInteractive { get; }
    ICredentialStore Credentials { get; }
    /// <summary>The key or access token of a model provider, refreshed if needed. Null when none is configured.</summary>
    Task<string?> GetApiKeyAsync(string provider, CancellationToken ct = default);
    TextWriter Out { get; }
    TextWriter Error { get; }
}

public sealed record CommandCompletion(string Value, string? Label = null, string? Description = null);

public sealed class CommandDefinition
{
    public string? Description { get; init; }
    public string? ArgumentHint { get; init; }
    public required Func<string, IExtensionCommandContext, Task> Handler { get; init; }
    /// <summary>Completions for the text typed after the command name.</summary>
    public Func<string, CancellationToken, Task<IReadOnlyList<CommandCompletion>>>? Complete { get; init; }
}

public sealed record CommandInfo(string Name, string? Description, string Source, string? Path = null);

public enum MessageDelivery { Steer, FollowUp, NextTurn }

public enum FlagType { Boolean, String }

/// <param name="Extension">Name of the extension that registered the server.</param>
public sealed record McpServerRegistration(string Name, JsonObject Config, string? Extension = null);

/// <param name="Ready">Completes when the tools are registered, or fails with the reason.</param>
public sealed record PendingNamespace(ToolNamespace Namespace, Task Ready);

public sealed record ExecResult(string Stdout, string Stderr, int ExitCode, bool Killed);

/// <summary>What an extension can register and do. Available from <see cref="IExtension.InitializeAsync"/> on.</summary>
public interface IExtensionApi
{
    string ExtensionName { get; }

    /// <summary>Subscribes to an event. Handlers run in load order, then registration order, and are awaited. Disposing removes the handler.</summary>
    IDisposable On<TEvent>(Func<TEvent, IExtensionContext, Task> handler) where TEvent : ExtensionEvent;

    // Tools
    void RegisterTool(ToolDefinition tool);
    void UnregisterTool(string name);
    IReadOnlyList<ToolInfo> GetAllTools();
    IReadOnlyList<string> GetActiveTools();
    void SetActiveTools(IEnumerable<string> names);
    /// <summary>Runs another tool with validation and hooks, as a nested call of <paramref name="parent"/>.</summary>
    Task<ToolResult> CallToolAsync(string name, JsonObject arguments, ToolInvocation? parent, CancellationToken ct);

    // Commands, shortcuts, flags
    void RegisterCommand(string name, CommandDefinition command);
    IReadOnlyList<CommandInfo> GetCommands();
    void RegisterShortcut(string key, string description, Func<IExtensionContext, Task> handler);
    void RegisterFlag(string name, FlagType type, string description, object? defaultValue = null);
    object? GetFlag(string name);
    /// <summary>Adds a page for this extension to the settings. An extension has one page, so another call replaces it.</summary>
    void RegisterSettings(SettingsPage page);

    // Rendering
    void RegisterMessageRenderer(string customType, Func<CustomMessageView, ITheme, IComponent?> render);
    void RegisterEntryRenderer(string customType, Func<JsonNode?, ITheme, IComponent?> render);
    /// <summary>Draws tool calls of any extension or built-in tool. Return null for tools that you do not draw. The last registered renderer that returns one wins.</summary>
    void RegisterToolRenderer(Func<string, ToolRenderer?> resolve);
    /// <summary>Rewrites assistant markdown for display only.</summary>
    void RegisterMarkdownTransformer(Func<string, string> transform);

    // Models
    /// <summary>Adds a provider, or overrides fields of an existing one. Uses the format of a <c>models.json</c> provider entry.</summary>
    void RegisterProvider(string name, JsonObject config);
    void RegisterProvider(ProviderDefinition provider);
    void UnregisterProvider(string name);
    void RegisterChatApi(IChatApi api);
    void RegisterImageApi(IImageApi api);
    void RegisterClassifierApi(IClassifierApi api);
    /// <summary>Adds a model that picks a real model for every request.</summary>
    void RegisterVirtualModel(VirtualModel model);
    Task<bool> SetModelAsync(Model model);
    ThinkingLevel ThinkingLevel { get; set; }

    // Session
    void SendMessage(CustomMessageInput message, MessageDelivery delivery = MessageDelivery.Steer, bool triggerTurn = false);
    void SendUserMessage(string text, MessageDelivery delivery = MessageDelivery.Steer, IReadOnlyList<ImageContent>? images = null, bool expandPromptTemplates = false);
    /// <summary>Stores extension state in the session file. It never reaches the model.</summary>
    void AppendEntry(string customType, JsonNode? data = null);
    void AppendUsage(string kind, string provider, string model, Usage usage);
    string? SessionName { get; set; }
    void SetLabel(string entryId, string? label);

    // MCP. The registry lives in the core; an MCP client extension handles McpServersChangeEvent and connects the servers.
    void RegisterMcpServer(string name, JsonObject config);
    void UnregisterMcpServer(string name);
    IReadOnlyList<McpServerRegistration> GetMcpServers();
    /// <summary>Announces tools that will appear once <paramref name="ready"/> completes, so that tool search and codemode can wait for them.</summary>
    void RegisterPendingNamespace(ToolNamespace ns, Task ready);
    IReadOnlyList<PendingNamespace> GetPendingNamespaces();

    // Host
    /// <summary>
    /// Starts another agent session in this process, for example a worker. It runs without user interface and independently of
    /// the current session; dispose it when done. Its own extensions get dialogs answered with their defaults.
    /// </summary>
    Task<IAgentSession> CreateAgentSessionAsync(AgentSessionOptions options, CancellationToken ct = default);
    Task<ExecResult> ExecAsync(string command, IEnumerable<string> args, string? cwd = null, TimeSpan? timeout = null, CancellationToken ct = default);
    /// <summary>Effective settings, including keys the host does not know.</summary>
    JsonObject GetSettings();
    /// <summary>Messages between extensions.</summary>
    IEventBus Events { get; }
}

public interface IEventBus
{
    IDisposable On(string channel, Func<object?, Task> handler);
    Task EmitAsync(string channel, object? data = null);
}

public enum RunMode { Interactive, Print, Json, Rpc }

/// <summary>Read access to the session file.</summary>
public interface ISessionView
{
    string SessionId { get; }
    string? SessionFile { get; }
    string? LeafId { get; }
    /// <summary>All entries in file order, as their JSON form.</summary>
    IReadOnlyList<JsonObject> GetEntries();
    /// <summary>Entries from the root to the current leaf.</summary>
    IReadOnlyList<JsonObject> GetBranch();
}

/// <summary>A session that finds an entry without turning all of them into JSON.</summary>
public interface ISessionEntryLookup
{
    JsonObject? LastEntryOf(string customType);
}

public static class SessionViewExtensions
{
    /// <summary>The newest entry in the file that an extension stored under <paramref name="customType"/>. Much cheaper than <see cref="ISessionView.GetEntries"/> in a long session.</summary>
    public static JsonObject? LastEntryOf(this ISessionView session, string customType) => session is ISessionEntryLookup lookup ? lookup.LastEntryOf(customType)
        : session.GetEntries().LastOrDefault(e => e["customType"] is JsonValue v && v.TryGetValue(out string? type) && type == customType);
}

public interface IModelView
{
    /// <summary>Every known model: chat, image and classifier. Filter on <see cref="Model.Type"/>.</summary>
    IReadOnlyList<Model> All { get; }
    /// <summary>Models of all types whose provider has credentials.</summary>
    IReadOnlyList<Model> Available { get; }
    /// <summary>Reloads live model lists. Returns errors by provider.</summary>
    Task<IReadOnlyDictionary<string, string>> RefreshAsync(IEnumerable<string>? providers = null, CancellationToken ct = default);
    Model? Find(string provider, string id);
    /// <summary>The key or access token for a provider, refreshed if needed. Null when none is configured.</summary>
    Task<string?> GetApiKeyAsync(string provider, CancellationToken ct = default);
    AssistantStream Stream(Model model, IReadOnlyList<Message> messages, StreamOptions? options = null, CancellationToken ct = default);
    Task<ImageResult> GenerateImagesAsync(Model model, ImageRequest request, CancellationToken ct = default);
    /// <param name="images">Judged together with the state. Only for models that take images.</param>
    Task<JsonObject> ClassifyAsync(Model model, JsonObject state, JsonObject questions, IReadOnlyList<ImageContent>? images = null, CancellationToken ct = default);
}

public sealed record ContextUsage(long? Tokens, int ContextWindow, double? Percent);

public interface IExtensionContext
{
    string Cwd { get; }
    string AgentDir { get; }
    RunMode Mode { get; }
    /// <summary>False in print and JSON mode, where dialogs return their default at once.</summary>
    bool HasUI { get; }
    bool IsProjectTrusted { get; }
    IExtensionUI UI { get; }
    ISessionView Session { get; }
    IModelView Models { get; }
    ICredentialStore Credentials { get; }
    Model? Model { get; }
    /// <summary>Cancelled when the running turn is aborted.</summary>
    CancellationToken Signal { get; }
    bool IsIdle { get; }
    bool HasPendingMessages { get; }
    string SystemPrompt { get; }
    ContextUsage? GetContextUsage();
    void Abort();
    void Shutdown();
    /// <summary>Starts a compaction without waiting for it.</summary>
    void Compact(string? instructions = null);
}

/// <summary>Command handlers may also replace the session. After that, this context and its API object must not be used again.</summary>
public interface IExtensionCommandContext : IExtensionContext
{
    Task WaitForIdleAsync();
    Task<bool> NewSessionAsync();
    Task<bool> ForkAsync(string entryId);
    Task<bool> NavigateTreeAsync(string targetId, bool summarize = false, string? instructions = null);
    Task<bool> SwitchSessionAsync(string sessionPath);
    Task ReloadAsync();
}

public enum NotifyLevel { Info, Warning, Error }
public enum WidgetPlacement { AboveEditor, BelowEditor }

public sealed record DialogOptions(TimeSpan? Timeout = null, CancellationToken Cancel = default);

/// <summary>User interaction. Works in the terminal and, for everything except components, over RPC.</summary>
public interface IExtensionUI
{
    Task<string?> SelectAsync(string title, IReadOnlyList<string> options, DialogOptions? dialog = null);
    Task<bool> ConfirmAsync(string title, string message, DialogOptions? dialog = null);
    Task<string?> InputAsync(string title, string? placeholder = null, DialogOptions? dialog = null, bool secret = false);
    /// <summary>Multi-line editor.</summary>
    Task<string?> EditorAsync(string title, string? prefill = null, DialogOptions? dialog = null);
    void Notify(string message, NotifyLevel level = NotifyLevel.Info);
    /// <summary>Footer status under a key; null clears it.</summary>
    void SetStatus(string key, string? text);
    void SetWidget(string key, IReadOnlyList<string>? lines, WidgetPlacement placement = WidgetPlacement.AboveEditor);
    void SetTitle(string title);
    void SetWorkingMessage(string? message);
    string EditorText { get; set; }
    /// <summary>Opens a URL in the user's browser. Returns false when that is not possible.</summary>
    bool OpenUrl(string url);

    // Terminal only; no-ops elsewhere.
    ITheme Theme { get; }
    /// <summary>Shows a component in place of the editor until it calls <c>done</c>.</summary>
    Task<T?> CustomAsync<T>(Func<ITheme, Action<T?>, IFocusable> factory, bool overlay = false);
    void SetWidget(string key, Func<ITheme, IComponent> factory, WidgetPlacement placement = WidgetPlacement.AboveEditor);
    void SetFooter(Func<ITheme, IComponent>? factory);
    void SetHeader(Func<ITheme, IComponent>? factory);
    void RequestRender();
    /// <summary>The parts of the terminal application that extensions can change. Null outside of it, such as in the desktop app and over RPC.</summary>
    ITerminalUI? Terminal => null;
}

/// <summary>Deeper changes to the terminal application. They last until the session is replaced or reloaded, so make them in <see cref="SessionStartEvent"/>.</summary>
public interface ITerminalUI
{
    TuiBase Tui { get; }
    /// <summary>Sees every key before the focused component. Return true to keep it from going further.</summary>
    IDisposable OnKey(Func<KeyEvent, bool> handler);
    /// <summary>Shows a component above the application until it calls <c>done</c>.</summary>
    Task<T?> OverlayAsync<T>(Func<ITheme, Action<T?>, IFocusable> factory, OverlayOptions options, Action<OverlayHandle>? opened = null);
    /// <summary>Wraps what completes the prompt. Pass on to the given provider what is not yours.</summary>
    void AddAutocompleteProvider(Func<IAutocompleteProvider, IAutocompleteProvider> wrap);
    /// <summary>Creates the prompt editor. Null is the standard one. Wrap the current value to build on another extension's editor.</summary>
    Func<PromptEditorContext, PromptEditor>? EditorFactory { get; set; }
    /// <summary>Inserts text at the cursor as a paste, so that long text is folded.</summary>
    void PasteToEditor(string text);
    /// <summary>Null restores the standard animation; no frames hide it.</summary>
    void SetWorkingIndicator(LoaderIndicator? indicator);
    void SetWorkingVisible(bool visible);
    /// <summary>What stands for hidden thinking. Null restores the standard text.</summary>
    void SetHiddenThinkingLabel(string? label);
    IReadOnlyList<string> Themes { get; }
    /// <summary>Changes the theme until the program ends. False when there is none with this name.</summary>
    bool SetTheme(string name);
    bool ToolsExpanded { get; set; }
}

/// <param name="AppKey">Handles the keys of the application, such as escape to stop the agent.</param>
public sealed record PromptEditorContext(TuiBase Tui, EditorTheme EditorTheme, EditorOptions Options, ITheme Theme, Func<KeyEvent, bool> AppKey);

/// <summary>The editor of the prompt. Derive from it for other ways of editing, and call the base for keys that you do not handle.</summary>
public class PromptEditor(PromptEditorContext context) : Editor(context.Tui, context.EditorTheme, context.Options)
{
    public override bool HandleKey(KeyEvent key) => context.AppKey(key) || base.HandleKey(key);
}

/// <summary>Named colors of the active theme, such as <c>accent</c>, <c>muted</c>, <c>error</c>.</summary>
public interface ITheme
{
    string Name { get; }
    bool IsDark { get; }
    string Fg(string color, string text);
    string Bg(string color, string text);
    string Bold(string text);
    string Italic(string text);
}

public sealed record CustomMessageInput(string CustomType, string Content, bool Display = true, JsonNode? Details = null, IReadOnlyList<ImageContent>? Images = null);
public sealed record CustomMessageView(string CustomType, IReadOnlyList<ContentBlock> Content, JsonNode? Details, bool Expanded);

/// <summary>Routes each request to a real model. <paramref name="Route"/> gets the messages about to be sent.</summary>
public sealed record VirtualModel(string Provider, string Id, string Name, Func<VirtualModelRequest, IExtensionContext, Task<VirtualModelRoute>> Route, int ContextWindow = 200000, int MaxTokens = 32000);
public sealed record VirtualModelRequest(IReadOnlyList<Message> Messages, ThinkingLevel ThinkingLevel, JsonNode? State);
/// <param name="State">Saved in the session and passed to the next request.</param>
public sealed record VirtualModelRoute(Model Model, ThinkingLevel? ThinkingLevel = null, JsonNode? State = null);

/// <summary>Settings of a session created by an extension. Everything left out follows the current session.</summary>
public sealed class AgentSessionOptions
{
    public string? Cwd { get; init; }
    /// <summary>Resumes this session file. Null starts a new session.</summary>
    public string? SessionFile { get; init; }
    /// <summary>Keeps the session in memory only.</summary>
    public bool InMemory { get; init; }
    public string? Name { get; init; }
    public Model? Model { get; init; }
    public ThinkingLevel? ThinkingLevel { get; init; }
    /// <summary>Names of the active tools. Null uses the defaults.</summary>
    public IReadOnlyList<string>? Tools { get; init; }
    /// <summary>Tools that only this session has.</summary>
    public IReadOnlyList<ToolDefinition> CustomTools { get; init; } = [];
    public string? SystemPrompt { get; init; }
    public string? AppendSystemPrompt { get; init; }
    /// <summary>Decides by name which extensions load. Null loads all except the one that creates the session, so that it does not start itself again.</summary>
    public Func<string, bool>? IncludeExtension { get; init; }
    /// <summary>Handles dialogs of this session. Null answers them with their defaults.</summary>
    public IExtensionUI? UI { get; init; }
    /// <summary>Values that the extensions of this session get from <see cref="IExtensionApi.GetFlag"/>.</summary>
    public IReadOnlyDictionary<string, object?>? Flags { get; init; }
}

/// <summary>Channels of <see cref="IExtensionApi.Events"/> that the bundled extensions use.</summary>
public static class EventChannels
{
    /// <summary>
    /// Sent by an extension before it starts a session that works for the user of this conversation, such as a project thread.
    /// The data is an <c>IDictionary&lt;string, object?&gt;</c> for <see cref="AgentSessionOptions.Flags"/>, to which other extensions add what the user has allowed here.
    /// </summary>
    public const string SessionFlags = "session-flags";
}

/// <summary>An agent session driven by code. All members are safe to call from any thread.</summary>
public interface IAgentSession : IAsyncDisposable
{
    string SessionId { get; }
    string? SessionFile { get; }
    string Cwd { get; }
    string? Name { get; set; }
    Model? Model { get; }
    Task SetModelAsync(Model model);
    ThinkingLevel ThinkingLevel { get; set; }
    /// <summary>True from a prompt until the agent has settled, retries and compaction included.</summary>
    bool IsStreaming { get; }
    IReadOnlyList<Message> Messages { get; }

    /// <summary>
    /// Sends a prompt and completes when the agent has settled. While it is already running, <paramref name="whileStreaming"/>
    /// decides how the text is queued; the task then completes once it is queued. Throws when no model is configured.
    /// </summary>
    Task PromptAsync(string text, IReadOnlyList<ImageContent>? images = null, MessageDelivery whileStreaming = MessageDelivery.FollowUp, CancellationToken ct = default);
    /// <summary>Queues text that is delivered before the next model request of the running turn.</summary>
    void Steer(string text);
    /// <summary>Queues text that is delivered when the agent would otherwise stop.</summary>
    void FollowUp(string text);
    /// <summary>Stops the current work and waits until the agent is idle.</summary>
    Task AbortAsync();
    Task WaitForIdleAsync(CancellationToken ct = default);

    /// <summary>Observes the session's events: the same types that extensions get, in order. Handlers must be quick.</summary>
    IDisposable Subscribe(Action<ExtensionEvent> handler);
    string? LastAssistantText { get; }
    /// <summary>Error of the last run, or null when it succeeded.</summary>
    string? LastError { get; }
    /// <summary>Tokens and cost of the whole session, subordinate requests included.</summary>
    Usage TotalUsage { get; }
    ContextUsage? GetContextUsage();
}
