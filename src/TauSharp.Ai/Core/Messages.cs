using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace TauSharp.Ai;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(TextContent), "text")]
[JsonDerivedType(typeof(ThinkingContent), "thinking")]
[JsonDerivedType(typeof(ImageContent), "image")]
[JsonDerivedType(typeof(ToolCall), "toolCall")]
public abstract class ContentBlock;

/// <summary>
/// Text that arrives in many small pieces. Joining them only when someone reads the text keeps long answers from being copied
/// once per piece. One thread may append while others read.
/// </summary>
sealed class GrowingText
{
    string _value = "";
    StringBuilder? _pending;

    public string Value
    {
        get
        {
            if (Volatile.Read(ref _pending) is not { } b) return _value;
            lock (b) return b.Length == _value.Length ? _value : _value = b.ToString();
        }
        set { _pending = null; _value = value; }
    }

    public void Append(string delta)
    {
        var b = _pending ?? new StringBuilder(_value);
        lock (b) b.Append(delta);
        Volatile.Write(ref _pending, b);
    }

    /// <summary>Drops the buffer once nothing more will come.</summary>
    public void Finish() { var v = Value; _value = v; Volatile.Write(ref _pending, null); }
}

public sealed class TextContent : ContentBlock
{
    public TextContent() { }
    public TextContent(string text) => Text = text;
    readonly GrowingText _text = new();
    public string Text { get => _text.Value; set => _text.Value = value; }
    internal void Append(string delta) => _text.Append(delta);
    internal void Finish() => _text.Finish();
    /// <summary>Provider replay data, such as an OpenAI Responses message id.</summary>
    public string? TextSignature { get; set; }
}

public sealed class ThinkingContent : ContentBlock
{
    readonly GrowingText _text = new();
    public string Thinking { get => _text.Value; set => _text.Value = value; }
    internal void Append(string delta) => _text.Append(delta);
    internal void Finish() => _text.Finish();
    /// <summary>Opaque reasoning replay data; only valid for the model that produced it.</summary>
    public string? ThinkingSignature { get; set; }
    public bool? Redacted { get; set; }
}

public sealed class ImageContent : ContentBlock
{
    public ImageContent() { }
    public ImageContent(string data, string mimeType) { Data = data; MimeType = mimeType; }
    /// <summary>Base64-encoded image bytes.</summary>
    public string Data { get; set; } = "";
    public string MimeType { get; set; } = "";
}

public sealed class ToolCall : ContentBlock
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public JsonObject Arguments { get; set; } = [];
    public string? ThoughtSignature { get; set; }
    /// <summary>Set when the model's arguments were not a valid JSON object; validation then fails with this text.</summary>
    public string? ArgumentsError { get; set; }
}

public sealed class UsageCost
{
    public double Input { get; set; }
    public double Output { get; set; }
    public double CacheRead { get; set; }
    public double CacheWrite { get; set; }
    public double Total { get; set; }
    public bool? TotalFromProvider { get; set; }
}

public sealed class Usage
{
    public long Input { get; set; }
    public long Output { get; set; }
    public long CacheRead { get; set; }
    public long CacheWrite { get; set; }
    public long? CacheWrite1h { get; set; }
    public long? Reasoning { get; set; }
    public long TotalTokens { get; set; }
    public UsageCost Cost { get; set; } = new();
    /// <summary>In a sum: tokens of answers that no price is known for, so the cost leaves them out.</summary>
    [JsonIgnore] public long UnpricedTokens { get; set; }
    /// <summary>In a sum: part of the cost was calculated from list prices, because the provider did not report it.</summary>
    [JsonIgnore] public bool HasEstimates { get; set; }

    [JsonIgnore] public long ContextTokens => TotalTokens > 0 ? TotalTokens : Input + Output + CacheRead + CacheWrite;

    public Usage Add(Usage? o)
    {
        if (o is null) return this;
        Input += o.Input; Output += o.Output; CacheRead += o.CacheRead; CacheWrite += o.CacheWrite; TotalTokens += o.TotalTokens;
        if (o.Reasoning is { } r) Reasoning = (Reasoning ?? 0) + r;
        if (o.CacheWrite1h is { } c) CacheWrite1h = (CacheWrite1h ?? 0) + c;
        Cost.Input += o.Cost.Input; Cost.Output += o.Cost.Output; Cost.CacheRead += o.Cost.CacheRead;
        Cost.CacheWrite += o.Cost.CacheWrite; Cost.Total += o.Cost.Total;
        return this;
    }
}

public enum StopReason { Pending, Stop, Length, ToolUse, Error, Aborted, Deferred }

/// <summary>Base of every transcript message. Applications add their own roles through <see cref="MessageConverter.Register{T}"/>.</summary>
public abstract class Message
{
    [JsonPropertyOrder(-10)] public abstract string Role { get; }
    /// <summary>Unix time in milliseconds.</summary>
    public long Timestamp { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public sealed class UnknownMessage(string role, JsonObject raw) : Message
{
    public override string Role => role;
    [JsonIgnore] public JsonObject Raw => raw;
}

public sealed class ToolReference { public string Name { get; set; } = ""; }

/// <summary>
/// Prompt and tool declarations at one point of the transcript. The first one is the system prompt; later ones
/// patch named sections and the tool set. Replaying all of them yields the current state.
/// </summary>
public sealed class SystemMessage : Message
{
    public override string Role => "system";
    [JsonConverter(typeof(ContentListConverter))] public List<ContentBlock> Content { get; set; } = [];
    /// <summary>Named prompt sections in order; a null value removes a section.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public OrderedDictionary<string, string?>? Sections { get; set; }
    public List<Tool>? ToolsAdded { get; set; }
    public List<ToolReference>? ToolsRemoved { get; set; }

    [JsonIgnore]
    public string Text => string.Join("\n\n", new[] { Content.PlainText() }.Concat(Sections is null ? [] : Sections.Values.AsEnumerable()).Where(s => !string.IsNullOrEmpty(s)));
}

public sealed class UserMessage : Message
{
    public UserMessage() { }
    public UserMessage(string text, IEnumerable<ImageContent>? images = null)
    {
        Content.Add(new TextContent(text));
        if (images is not null) Content.AddRange(images);
    }
    public override string Role => "user";
    [JsonConverter(typeof(ContentListConverter))] public List<ContentBlock> Content { get; set; } = [];
}

public sealed class AssistantMessage : Message
{
    public override string Role => "assistant";
    [JsonConverter(typeof(ContentListConverter))] public List<ContentBlock> Content { get; set; } = [];
    public string Api { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public string? ResponseModel { get; set; }
    public string? ResponseId { get; set; }
    public ThinkingLevel? ThinkingLevel { get; set; }
    public Usage Usage { get; set; } = new();
    public StopReason StopReason { get; set; } = StopReason.Pending;
    public string? ErrorMessage { get; set; }
    public string? RawStopReason { get; set; }
    public long? DurationMs { get; set; }

    [JsonIgnore] public IEnumerable<ToolCall> ToolCalls => Content.OfType<ToolCall>();
    [JsonIgnore] public string Text => Content.PlainText();
}

/// <summary>A call one tool made to another, for example from a codemode script.</summary>
public sealed class NestedToolCallRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public JsonObject? Arguments { get; set; }
    public string Status { get; set; } = "ok";
    public long? DurationMs { get; set; }
    public string? Error { get; set; }
}

public sealed class NestedToolCalls
{
    public List<NestedToolCallRecord> Calls { get; set; } = [];
    public bool Complete { get; set; } = true;
}

public sealed class ToolResultMessage : Message
{
    public override string Role => "toolResult";
    public string ToolCallId { get; set; } = "";
    public string ToolName { get; set; } = "";
    [JsonConverter(typeof(ContentListConverter))] public List<ContentBlock> Content { get; set; } = [];
    /// <summary>Structured details for rendering and logs. Not sent to the model.</summary>
    public JsonNode? Details { get; set; }
    public Usage? Usage { get; set; }
    public NestedToolCalls? NestedCalls { get; set; }
    public bool IsError { get; set; }
    public long? DurationMs { get; set; }
}

/// <summary>A tool declaration. <see cref="Parameters"/> is a JSON Schema object.</summary>
public class Tool
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public JsonObject Parameters { get; set; } = new() { ["type"] = "object", ["properties"] = new JsonObject() };
    /// <summary>Optional provider-side constrained sampling, for example <c>{"type":"json_schema","strict":"prefer"}</c>.</summary>
    public JsonNode? ConstrainedSampling { get; set; }

    public Tool Declaration() => new() { Name = Name, Description = Description, Parameters = Parameters, ConstrainedSampling = ConstrainedSampling };
    [JsonIgnore] internal string Fingerprint => Name + "\0" + Description + "\0" + Parameters.ToJsonString() + "\0" + ConstrainedSampling?.ToJsonString();
}

public static class ContentExtensions
{
    public static string PlainText(this IEnumerable<ContentBlock> blocks, string separator = "\n") =>
        string.Join(separator, blocks.OfType<TextContent>().Select(t => t.Text));
}
