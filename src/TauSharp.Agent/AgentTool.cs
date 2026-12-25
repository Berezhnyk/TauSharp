using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using TauSharp.Ai;

namespace TauSharp.Agent;

public sealed class ToolResult
{
    [JsonConverter(typeof(ContentListConverter))] public List<ContentBlock> Content { get; set; } = [];
    /// <summary>Details for rendering and logs. Not sent to the model.</summary>
    public JsonNode? Details { get; set; }
    /// <summary>Machine-readable result for programmatic callers such as codemode. Not sent to the model.</summary>
    public JsonNode? StructuredContent { get; set; }
    public Usage? Usage { get; set; }
    public NestedToolCalls? NestedCalls { get; set; }
    /// <summary>Report a failure without throwing, keeping details and structured content.</summary>
    public bool IsError { get; set; }
    /// <summary>Asks the agent to stop after this batch; honored when every result in the batch sets it.</summary>
    public bool Terminate { get; set; }

    public static ToolResult Text(string text, JsonNode? details = null) => new() { Content = [new TextContent(text)], Details = details };
    public static ToolResult Error(string text, JsonNode? details = null) => new() { Content = [new TextContent(text)], Details = details, IsError = true };
}

public sealed record ToolInvocation(string CallId, JsonObject Arguments, Action<ToolResult> OnUpdate);

public enum ToolExecutionMode { Parallel, Sequential }

/// <summary>An executable tool. Throwing from <see cref="ExecuteAsync"/> reports the exception message to the model as an error result.</summary>
public abstract class AgentTool : Tool
{
    /// <summary>Human-readable label.</summary>
    [JsonIgnore] public virtual string Label { get => field ?? Name; set; }
    /// <summary>JSON Schema of <see cref="ToolResult.StructuredContent"/>.</summary>
    [JsonIgnore] public JsonObject? OutputSchema { get; set; }
    [JsonIgnore] public ToolExecutionMode? ExecutionMode { get; set; }
    /// <summary>Repairs raw arguments before schema validation.</summary>
    public virtual JsonObject PrepareArguments(JsonObject args) => args;
    public abstract Task<ToolResult> ExecuteAsync(ToolInvocation call, CancellationToken ct);
}
