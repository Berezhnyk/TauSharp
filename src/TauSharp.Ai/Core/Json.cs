using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace TauSharp.Ai;

/// <summary>Shared JSON settings. The wire format (camelCase, <c>type</c>/<c>role</c> discriminators) matches pi's session files.</summary>
public static class Json
{
    public static readonly JsonSerializerOptions Options = Create(false);
    public static readonly JsonSerializerOptions Indented = Create(true);

    static JsonSerializerOptions Create(bool indented)
    {
        var o = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            AllowOutOfOrderMetadataProperties = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            WriteIndented = indented,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
        };
        o.Converters.Add(new MessageConverter());
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return o;
    }

    public static string Write<T>(T value, bool indented = false) => JsonSerializer.Serialize(value, indented ? Indented : Options);
    public static T? Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
    public static JsonNode? ToNode<T>(T value) => JsonSerializer.SerializeToNode(value, Options);
    public static T? FromNode<T>(JsonNode? node) => node is null ? default : node.Deserialize<T>(Options);

    /// <summary>Parses text that may contain comments and trailing commas (settings, models.json).</summary>
    public static JsonObject? ParseObject(string text) =>
        JsonNode.Parse(text, null, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;

    public static string? Str(this JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
    public static bool? Bool(this JsonNode? node) => node?.GetValueKind() switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
    public static double? Num(this JsonNode? node)
    {
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return null;
        return double.TryParse(v.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
    }
    public static int? Int(this JsonNode? node) => node.Num() is { } d ? (int)Math.Clamp(d, int.MinValue, int.MaxValue) : null;
    public static long Long(this JsonNode? node) => (long)(node.Num() ?? 0);

    /// <summary>Property lookup that tolerates null and non-object nodes.</summary>
    public static JsonNode? Get(this JsonNode? node, string name) => node is JsonObject o && o.TryGetPropertyValue(name, out var v) ? v : null;

    /// <summary>Recursively merges <paramref name="over"/> on top of <paramref name="target"/>; arrays and scalars are replaced.</summary>
    public static JsonObject Merge(JsonObject target, JsonObject? over)
    {
        if (over is null) return target;
        foreach (var (k, v) in over)
        {
            if (v is JsonObject vo && target[k] is JsonObject to) Merge(to, vo);
            else target[k] = v?.DeepClone();
        }
        return target;
    }
}

/// <summary>Dispatches messages by <c>role</c>. Applications register their own message types.</summary>
public sealed class MessageConverter : JsonConverter<Message>
{
    static readonly Dictionary<string, Type> Roles = new()
    {
        ["system"] = typeof(SystemMessage), ["user"] = typeof(UserMessage),
        ["assistant"] = typeof(AssistantMessage), ["toolResult"] = typeof(ToolResultMessage),
    };

    public static void Register<T>(string role) where T : Message { lock (Roles) Roles[role] = typeof(T); }

    public override bool CanConvert(Type t) => t == typeof(Message);

    public override Message Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var role = Role(reader) ?? "";
        Type? type; lock (Roles) Roles.TryGetValue(role, out type);
        return type is null ? new UnknownMessage(role, JsonNode.Parse(ref reader)!.AsObject()) : (Message)JsonSerializer.Deserialize(ref reader, type, options)!;
    }

    // Works on a copy of the reader, so the message itself is still to be read.
    static string? Role(Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject) return null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var found = reader.ValueTextEquals("role"u8);
            reader.Read();
            if (found) return reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            reader.Skip();
        }
        return null;
    }

    public override void Write(Utf8JsonWriter writer, Message value, JsonSerializerOptions options)
    {
        if (value is UnknownMessage u) u.Raw.WriteTo(writer, options);
        else JsonSerializer.Serialize(writer, value, value.GetType(), options);
    }
}

/// <summary>Accepts a plain string or an array of blocks; always writes an array.</summary>
public sealed class ContentListConverter : JsonConverter<List<ContentBlock>>
{
    public override bool HandleNull => true;
    public override List<ContentBlock> Read(ref Utf8JsonReader reader, Type t, JsonSerializerOptions o)
    {
        if (reader.TokenType == JsonTokenType.Null) return [];
        if (reader.TokenType == JsonTokenType.String) return reader.GetString() is { Length: > 0 } s ? [new TextContent(s)] : [];
        var list = new List<ContentBlock>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            if (JsonSerializer.Deserialize<ContentBlock>(ref reader, o) is { } b) list.Add(b);
        return list;
    }
    public override void Write(Utf8JsonWriter w, List<ContentBlock> v, JsonSerializerOptions o)
    {
        w.WriteStartArray();
        foreach (var b in v) JsonSerializer.Serialize(w, b, o);
        w.WriteEndArray();
    }
}
