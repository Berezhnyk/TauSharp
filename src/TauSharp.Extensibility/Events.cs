using System.Text.Json.Nodes;
using TauSharp.Agent;
using TauSharp.Ai;

namespace TauSharp.Extensibility;

/// <summary>
/// Base of all events. Observe the read-only properties; change behavior by setting the writable ones. Later handlers see
/// earlier changes. An exception in a handler is reported and skipped, except in <see cref="ToolCallEvent"/>, where it blocks the call.
/// </summary>
public abstract class ExtensionEvent;

/// <summary>Set <see cref="Cancel"/> to stop the operation.</summary>
public abstract class CancellableEvent : ExtensionEvent { public bool Cancel { get; set; } }

// ---- Startup and session ----

/// <summary><c>project_trust</c>: decide whether to trust a project. Only user-level extensions get it.</summary>
public sealed class ProjectTrustEvent(string cwd) : ExtensionEvent { public string Cwd => cwd; public bool? Trusted { get; set; } public bool Remember { get; set; } }

public enum SessionStartReason { Startup, Reload, New, Resume, Fork }
/// <summary><c>session_start</c></summary>
public sealed class SessionStartEvent(SessionStartReason reason, string? previousSessionFile = null) : ExtensionEvent { public SessionStartReason Reason => reason; public string? PreviousSessionFile => previousSessionFile; }

public enum SessionShutdownReason { Quit, Reload, New, Resume, Fork }
/// <summary><c>session_shutdown</c></summary>
public sealed class SessionShutdownEvent(SessionShutdownReason reason) : ExtensionEvent { public SessionShutdownReason Reason => reason; }

/// <summary><c>resources_discover</c>: add skill, prompt and theme paths.</summary>
public sealed class ResourcesDiscoverEvent(string cwd, bool isReload) : ExtensionEvent
{
    public string Cwd => cwd; public bool IsReload => isReload;
    public List<string> SkillPaths { get; } = []; public List<string> PromptPaths { get; } = []; public List<string> ThemePaths { get; } = [];
}

/// <summary><c>session_before_switch</c>: before <c>/new</c> (no target) or <c>/resume</c>.</summary>
public sealed class SessionBeforeSwitchEvent(string? targetSessionFile) : CancellableEvent { public string? TargetSessionFile => targetSessionFile; }
/// <summary><c>session_before_fork</c></summary>
public sealed class SessionBeforeForkEvent(string? entryId, bool isClone) : CancellableEvent { public string? EntryId => entryId; public bool IsClone => isClone; }
/// <summary><c>session_info_changed</c></summary>
public sealed class SessionInfoChangedEvent(string? name) : ExtensionEvent { public string? Name => name; }

public enum CompactionReason { Manual, Threshold, Overflow }
/// <summary><c>session_before_compact</c>: cancel, or set <see cref="Summary"/> to replace the generated one.</summary>
public sealed class SessionBeforeCompactEvent(CompactionReason reason, IReadOnlyList<Message> messagesToSummarize, string? previousSummary, string firstKeptEntryId, long tokensBefore, string? instructions, CancellationToken signal) : CancellableEvent
{
    public CompactionReason Reason => reason; public IReadOnlyList<Message> MessagesToSummarize => messagesToSummarize; public string? PreviousSummary => previousSummary;
    public string FirstKeptEntryId { get; set; } = firstKeptEntryId; public long TokensBefore => tokensBefore; public string? Instructions => instructions; public CancellationToken Signal => signal;
    public string? Summary { get; set; } public JsonNode? Details { get; set; } public Usage? Usage { get; set; }
}
/// <summary><c>session_compact</c></summary>
public sealed class SessionCompactEvent(CompactionReason reason, JsonObject entry) : ExtensionEvent { public CompactionReason Reason => reason; public JsonObject Entry => entry; }
/// <summary><c>session_compact_failed</c></summary>
public sealed class SessionCompactFailedEvent(CompactionReason reason, string? error, bool aborted) : ExtensionEvent { public CompactionReason Reason => reason; public string? Error => error; public bool Aborted => aborted; }

/// <summary><c>session_before_tree</c>: cancel navigation or supply the branch summary.</summary>
public sealed class SessionBeforeTreeEvent(string targetId, string? oldLeafId, bool wantsSummary, string? instructions) : CancellableEvent
{ public string TargetId => targetId; public string? OldLeafId => oldLeafId; public bool WantsSummary => wantsSummary; public string? Instructions { get; set; } = instructions; public string? Summary { get; set; } }
/// <summary><c>session_tree</c></summary>
public sealed class SessionTreeEvent(string? oldLeafId, string? newLeafId) : ExtensionEvent { public string? OldLeafId => oldLeafId; public string? NewLeafId => newLeafId; }

/// <summary><c>mcp_servers_change</c>: extensions registered or removed MCP servers. Handling it marks an extension as the MCP client.</summary>
public sealed class McpServersChangeEvent(IReadOnlyList<McpServerRegistration> servers) : ExtensionEvent { public IReadOnlyList<McpServerRegistration> Servers => servers; }

// ---- Agent ----

/// <summary><c>input</c>: rewrite <see cref="Text"/>, or set <see cref="Handled"/> to consume it.</summary>
public sealed class InputEvent(string text, IReadOnlyList<ImageContent> images, string source) : ExtensionEvent
{ public string Text { get; set; } = text; public IReadOnlyList<ImageContent> Images { get; set; } = images; /** <summary>interactive, rpc or extension</summary> */ public string Source => source; public bool Handled { get; set; } }

/// <summary><c>before_agent_start</c>: change the prompt for this run or inject messages.</summary>
public sealed class BeforeAgentStartEvent(string? prompt, IReadOnlyList<ImageContent> images, SystemPromptOptions systemPrompt) : ExtensionEvent
{
    /// <summary>The user's prompt; null when a custom message starts the run.</summary>
    public string? Prompt => prompt; public IReadOnlyList<ImageContent> Images => images;
    /// <summary>Mutable prompt parts. Use <see cref="SystemPromptOptions.Sections"/> to add named sections.</summary>
    public SystemPromptOptions SystemPrompt => systemPrompt;
    public List<CustomMessageInput> Messages { get; } = [];
}

/// <summary>Everything the system prompt is built from.</summary>
public sealed class SystemPromptOptions
{
    /// <summary>Replaces the default introduction, rules and tool list.</summary>
    public string? CustomPrompt { get; set; }
    /// <summary>Replaces the complete prompt.</summary>
    public string? ForcePrompt { get; set; }
    public string AppendPrompt { get; set; } = "";
    public List<string> SelectedTools { get; set; } = [];
    public Dictionary<string, string> ToolSnippets { get; set; } = [];
    public Dictionary<string, IReadOnlyList<string>> ToolGuidelines { get; set; } = [];
    public List<string> Guidelines { get; set; } = [];
    /// <summary>Extra sections by tag name (lowercase letters, digits, <c>_</c>, <c>-</c>), each rendered as <c>&lt;name&gt;…&lt;/name&gt;</c>.</summary>
    public OrderedDictionary<string, string> Sections { get; set; } = [];
    public List<ContextFile> ContextFiles { get; set; } = [];
    public List<SkillInfo> Skills { get; set; } = [];
    public string Cwd { get; set; } = "";
    public Model? Model { get; set; }
}
public sealed record ContextFile(string Path, string Content);
public sealed record SkillInfo(string Name, string Description, string FilePath, bool DisableModelInvocation = false);

/// <summary><c>agent_start</c></summary>
public sealed class AgentStartEvent : ExtensionEvent;
/// <summary><c>agent_end</c>. More runs can follow; see <see cref="AgentSettledEvent"/>.</summary>
public sealed class AgentEndEvent(IReadOnlyList<Message> messages) : ExtensionEvent { public IReadOnlyList<Message> Messages => messages; /** <summary>The failed answer will be tried again.</summary> */ public bool WillRetry { get; init; } }
/// <summary><c>agent_before_settle</c>: set <see cref="Continue"/> to run another turn.</summary>
public sealed class AgentBeforeSettleEvent(IReadOnlyList<Message> messages) : ExtensionEvent { public IReadOnlyList<Message> Messages => messages; public bool Continue { get; set; } public List<CustomMessageInput> Append { get; } = []; }
/// <summary><c>agent_settled</c>: no retry, compaction or queued message is left.</summary>
public sealed class AgentSettledEvent : ExtensionEvent { /** <summary>The user stopped the run.</summary> */ public bool Aborted { get; init; } }
/// <summary><c>turn_start</c></summary>
public sealed class TurnStartEvent(int index) : ExtensionEvent { public int Index => index; }
/// <summary><c>turn_end</c>: append messages, or force another turn or the end of the run.</summary>
public sealed class TurnEndEvent(int index, AssistantMessage message, IReadOnlyList<ToolResultMessage> toolResults) : ExtensionEvent
{ public int Index => index; public AssistantMessage Message => message; public IReadOnlyList<ToolResultMessage> ToolResults => toolResults; /** <summary>true continues, false ends, null keeps the normal schedule.</summary> */ public bool? Continue { get; set; } public List<CustomMessageInput> Append { get; } = []; }
/// <summary><c>message_start</c></summary>
public sealed class MessageStartEvent(Message message) : ExtensionEvent { public Message Message => message; }
/// <summary><c>message_update</c>. Fires for every delta, so keep handlers fast.</summary>
public sealed class MessageUpdateEvent(AssistantMessage message, AssistantEvent delta) : ExtensionEvent { public AssistantMessage Message => message; public AssistantEvent Delta => delta; }
/// <summary><c>message_end</c>: may replace the message with one of the same role.</summary>
public sealed class MessageEndEvent(Message message) : ExtensionEvent { public Message Message { get; set; } = message; }

// ---- Model requests ----

/// <summary><c>context</c>: change the messages sent to the model. The session is not modified.</summary>
public sealed class ContextEvent(List<Message> messages) : ExtensionEvent { public List<Message> Messages { get; set; } = messages; }
/// <summary><c>before_provider_headers</c>: a null value removes a header.</summary>
public sealed class BeforeProviderHeadersEvent(Model model, Dictionary<string, string?> headers) : ExtensionEvent { public Model Model => model; public Dictionary<string, string?> Headers => headers; }
/// <summary><c>before_provider_request</c></summary>
public sealed class BeforeProviderRequestEvent(Model model, JsonObject payload) : ExtensionEvent { public Model Model => model; public JsonObject Payload { get; set; } = payload; }
/// <summary><c>after_provider_response</c></summary>
public sealed class AfterProviderResponseEvent(Model model, int status, IReadOnlyDictionary<string, string> headers) : ExtensionEvent { public Model Model => model; public int Status => status; public IReadOnlyDictionary<string, string> Headers => headers; }
/// <summary><c>provider_stream_event</c>: raw provider events, read-only.</summary>
public sealed class ProviderStreamEvent(Model model, JsonNode data) : ExtensionEvent { public Model Model => model; public JsonNode Data => data; }
/// <summary><c>model_select</c></summary>
public sealed class ModelSelectEvent(Model model, Model? previous, string source) : ExtensionEvent { public Model Model => model; public Model? Previous => previous; /** <summary>set, cycle or restore</summary> */ public string Source => source; }
/// <summary><c>thinking_level_select</c></summary>
public sealed class ThinkingLevelSelectEvent(ThinkingLevel level, ThinkingLevel previous) : ExtensionEvent { public ThinkingLevel Level => level; public ThinkingLevel Previous => previous; }
/// <summary><c>cache_warming_decision</c>: set <see cref="Warm"/> to override the decision.</summary>
public sealed class CacheWarmingDecisionEvent(Model model, long cachedTokens, double estimatedSavings, bool warm) : ExtensionEvent { public Model Model => model; public long CachedTokens => cachedTokens; public double EstimatedSavings => estimatedSavings; public bool Warm { get; set; } = warm; }

// ---- Tools ----

/// <summary><c>tool_call</c>: after validation, before execution. Edit <see cref="Input"/> or block the call.</summary>
public sealed class ToolCallEvent(string toolCallId, string toolName, JsonObject input) : ExtensionEvent
{
    public string ToolCallId => toolCallId; public string ToolName => toolName; public JsonObject Input { get; set; } = input;
    /// <summary>Set when another tool made this call.</summary>
    public string? ParentToolCallId { get; init; }
    public bool Blocked { get; private set; } public string? Reason { get; private set; }
    public void Block(string? reason = null) { Blocked = true; Reason = reason; }
}
/// <summary><c>tool_result</c>: may change the result before the model sees it.</summary>
public sealed class ToolResultEvent(string toolCallId, string toolName, JsonObject input, ToolResult result) : ExtensionEvent
{ public string ToolCallId => toolCallId; public string ToolName => toolName; public JsonObject Input => input; public ToolResult Result { get; set; } = result; public string? ParentToolCallId { get; init; } }
/// <summary><c>tool_execution_start</c></summary>
public sealed class ToolExecutionStartEvent(string id, string name, JsonObject args) : ExtensionEvent { public string ToolCallId => id; public string ToolName => name; public JsonObject Args => args; }
/// <summary><c>tool_execution_update</c></summary>
public sealed class ToolExecutionUpdateEvent(string id, string name, ToolResult partial) : ExtensionEvent { public string ToolCallId => id; public string ToolName => name; public ToolResult Partial => partial; }
/// <summary><c>tool_execution_end</c></summary>
public sealed class ToolExecutionEndEvent(string id, string name, ToolResult result, bool isError) : ExtensionEvent { public string ToolCallId => id; public string ToolName => name; public ToolResult Result => result; public bool IsError => isError; /** <summary>How long the tool ran, when known.</summary> */ public long? DurationMs { get; init; } }
/// <summary><c>user_bash</c>: a <c>!</c> command. Rewrite it, or set <see cref="Output"/> to handle it.</summary>
public sealed class UserBashEvent(string command, bool excludeFromContext) : CancellableEvent { public string Command { get; set; } = command; public bool ExcludeFromContext => excludeFromContext; public string? Output { get; set; } public int ExitCode { get; set; } }

/// <summary><c>ui_prompt_start</c> and <c>ui_prompt_end</c>: a dialog waits for the user.</summary>
public sealed class UiPromptEvent(string title, bool open) : ExtensionEvent { public string Title => title; public bool Open => open; }
