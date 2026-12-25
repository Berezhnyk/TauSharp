using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TauSharp.Mcp;

/// <summary>JSON Schemas of MCP tools in the shape model APIs and scripts need.</summary>
public static partial class McpSchemas
{
    /// <summary>The input schema as an object schema with <c>type</c> and <c>properties</c>, which servers may omit.</summary>
    public static JsonObject NormalizeInput(JsonObject schema)
    {
        var normalized = (JsonObject)schema.DeepClone();
        if (normalized["type"] is null) normalized["type"] = "object";
        if (normalized["properties"] is null) normalized["properties"] = new JsonObject();
        return normalized;
    }

    /// <summary>
    /// Whether providers accept every property name in the schema. One tool with another name, such as
    /// <c>$vectorSearch</c>, would make them reject the whole request.
    /// </summary>
    public static bool IsDeclarable(JsonNode? schema) => schema switch
    {
        JsonArray array => array.All(IsDeclarable),
        JsonObject map => map.All(item => item switch
        {
            { Key: "properties", Value: JsonObject properties } => properties.All(property => PropertyName().IsMatch(property.Key) && IsDeclarable(property.Value)),
            { Key: "const" or "enum" or "default" or "examples" } => true,
            _ => IsDeclarable(item.Value),
        }),
        _ => true,
    };

    /// <summary>
    /// Schema of the whole call result that scripts receive, with the tool's own output schema as
    /// <c>structuredContent</c>.
    /// </summary>
    public static JsonObject Result(JsonNode? structuredContent) => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["content"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["title"] = "McpContent",
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["type"] = new JsonObject { ["enum"] = new JsonArray("text", "image", "audio", "resource_link", "resource") },
                        ["text"] = new JsonObject { ["type"] = "string" },
                        ["data"] = new JsonObject { ["type"] = "string" },
                        ["mimeType"] = new JsonObject { ["type"] = "string" },
                    },
                    ["required"] = new JsonArray("type"),
                    ["additionalProperties"] = true,
                },
            },
            ["structuredContent"] = structuredContent is null ? new JsonObject() : Relocate(structuredContent, "#/properties/structuredContent"),
            ["isError"] = new JsonObject { ["type"] = "boolean" },
        },
        ["required"] = new JsonArray("content"),
        ["additionalProperties"] = true,
    };

    /// <summary>A copy of a schema whose local references resolve when it is placed at <paramref name="pointer"/>.</summary>
    private static JsonNode? Relocate(JsonNode? schema, string pointer)
    {
        if (schema is JsonArray array) return new JsonArray([.. array.Select(item => Relocate(item, pointer))]);
        if (schema is not JsonObject map) return schema?.DeepClone();
        var relocated = new JsonObject();
        foreach (var (key, value) in map)
        {
            relocated[key] = key switch
            {
                "$ref" when value is JsonValue reference && reference.TryGetValue<string>(out var target) && (target == "#" || target.StartsWith("#/", StringComparison.Ordinal)) => pointer + target[1..],
                "const" or "enum" or "default" or "examples" => value?.DeepClone(),
                "properties" or "patternProperties" or "dependentSchemas" or "dependencies" or "$defs" or "definitions" when value is JsonObject named =>
                    new JsonObject(named.Select(item => KeyValuePair.Create(item.Key, Relocate(item.Value, pointer)))),
                _ => Relocate(value, pointer),
            };
        }
        return relocated;
    }

    [GeneratedRegex(@"^[a-zA-Z0-9_.-]{1,64}\z")]
    private static partial Regex PropertyName();
}
