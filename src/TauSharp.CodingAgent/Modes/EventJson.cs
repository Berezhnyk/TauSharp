using System.Text.Json.Nodes;
using TauSharp.Ai;
using TauSharp.Extensibility;

namespace TauSharp.CodingAgent;

/// <summary>Session events as records of the JSON and RPC modes. Streaming updates carry only what is new.</summary>
public static class EventJson
{
    static JsonObject O(string type, params (string Key, JsonNode? Value)[] fields)
    {
        var o = new JsonObject { ["type"] = type };
        foreach (var (k, v) in fields) if (v is not null) o[k] = v;
        return o;
    }
    static JsonNode? N<T>(T v) => Json.ToNode(v);
    static JsonArray Strings(IEnumerable<string> s) => [.. s.Select(x => (JsonNode?)JsonValue.Create(x))];
    public static JsonNode? Message(Message m) => N<Message>(m);
    // The live message can be ahead of its events, and clients append deltas to what they get here.
    static JsonNode? Started(Message m)
    {
        var n = Message(m);
        if (m is AssistantMessage && n is JsonObject o) { o["content"] = new JsonArray(); o["stopReason"] = "pending"; }
        return n;
    }
    static JsonArray Messages(IEnumerable<Message> m) => [.. m.Select(Message)];
    static string Reason(CompactionReason r) => r.ToString().ToLowerInvariant();

    public static JsonObject? Convert(ExtensionEvent e) => e switch
    {
        AgentStartEvent => O("agent_start"),
        AgentEndEvent x => O("agent_end", ("messages", Messages(x.Messages)), ("willRetry", x.WillRetry)),
        AgentSettledEvent x => O("agent_settled", ("aborted", x.Aborted)),
        TurnStartEvent => O("turn_start"),
        TurnEndEvent x => O("turn_end", ("message", Message(x.Message)), ("toolResults", Messages(x.ToolResults))),
        MessageStartEvent x => O("message_start", ("message", Started(x.Message))),
        MessageUpdateEvent x => Update(x),
        MessageEndEvent x => O("message_end", ("message", Message(x.Message))),
        ToolExecutionStartEvent x => O("tool_execution_start", ("toolCallId", x.ToolCallId), ("toolName", x.ToolName), ("args", x.Args.DeepClone())),
        ToolExecutionUpdateEvent x => O("tool_execution_update", ("toolCallId", x.ToolCallId), ("toolName", x.ToolName), ("partialResult", Result(x.Partial))),
        ToolExecutionEndEvent x => O("tool_execution_end", ("toolCallId", x.ToolCallId), ("toolName", x.ToolName), ("result", Result(x.Result)), ("isError", x.IsError), ("durationMs", x.DurationMs)),
        QueueUpdateEvent x => O("queue_update", ("steering", Strings(x.Steering)), ("followUp", Strings(x.FollowUp))),
        EntryAppendedEvent x => O("entry_appended", ("entry", x.Entry.Raw.DeepClone())),
        SessionInfoChangedEvent x => O("session_info_changed", ("name", x.Name)),
        ThinkingLevelSelectEvent x => O("thinking_level_changed", ("level", x.Level.Wire())),
        CompactionStartEvent x => O("compaction_start", ("reason", Reason(x.Reason))),
        CompactionEndEvent x => O("compaction_end", ("reason", Reason(x.Reason)), ("result", x.Result is null ? null : Compaction(x.Result)), ("aborted", x.Aborted), ("willRetry", x.WillRetry), ("errorMessage", x.Error)),
        RetryStartEvent x => O(x.Summarization ? "summarization_retry_scheduled" : "auto_retry_start", ("attempt", x.Attempt), ("maxAttempts", x.MaxAttempts), ("delayMs", (long)x.Delay.TotalMilliseconds), ("errorMessage", x.Error)),
        RetryEndEvent { Summarization: true } => O("summarization_retry_finished"),
        RetryEndEvent x => O("auto_retry_end", ("success", x.Success), ("attempt", x.Attempt), ("finalError", x.Error)),
        _ => null,
    };

    public static JsonNode? Compaction(CompactionResult r) => N(r);

    static JsonObject Result(TauSharp.Agent.ToolResult r) => O("", ("content", N(r.Content)), ("details", r.Details?.DeepClone())) is var o && o.Remove("type") ? o : o;

    static JsonObject Update(MessageUpdateEvent x)
    {
        var d = O(x.Delta.Type);
        switch (x.Delta)
        {
            case BlockStart s:
                d["contentIndex"] = s.ContentIndex;
                if (x.Message.Content.ElementAtOrDefault(s.ContentIndex) is ToolCall c) { d["id"] = c.Id; d["toolName"] = c.Name; }
                break;
            case BlockDelta s: d["contentIndex"] = s.ContentIndex; d["delta"] = s.Delta; break;
            case BlockEnd s:
                d["contentIndex"] = s.ContentIndex;
                if (s.Block is ToolCall t) d["toolCall"] = N<ContentBlock>(t); else d["content"] = s.Block switch { TextContent p => p.Text, ThinkingContent p => p.Thinking, _ => null };
                break;
        }
        return O("message_update", ("usage", N(x.Message.Usage)), ("assistantMessageEvent", d));
    }
}

/// <summary>Writes one JSON object per line. Safe to call from several threads.</summary>
public sealed class JsonLines(Stream output)
{
    readonly Lock _lock = new();
    public void Write(JsonNode record)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(record.ToJsonString(Json.Options) + "\n");
        lock (_lock) { output.Write(bytes); output.Flush(); }
    }
}
