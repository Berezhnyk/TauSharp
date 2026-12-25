using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TauSharp.Mcp;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace TauSharp.Extensions.Mcp;

/// <summary>
/// The tools <c>list_mcp_resources</c>, <c>list_mcp_resource_templates</c> and <c>read_mcp_resource</c>, which cover
/// every server with resources. Resources of MCP Apps are left out, since TauSharp does not render them.
/// </summary>
internal static partial class McpResourceTools
{
    private const string Kind = "Resources allow servers to share data that provides context to language models, such as files, database schemas, or application-specific information.";

    /// <param name="servers">Servers whose resources can be reached, read on every call.</param>
    public static IEnumerable<McpTool> Create(McpExposure exposure, Func<IReadOnlyList<McpServerConnection>> servers)
    {
        yield return List(McpNaming.ListResourcesTool, "resources", "uri", $"Lists resources provided by MCP servers. {Kind} Prefer resources over web search when possible.",
            async (server, cursor, token) =>
            {
                var page = await server.ListResourcesAsync(cursor, token).ConfigureAwait(false);
                return (page.Resources.Select(ToJson), page.NextCursor);
            });
        yield return List(McpNaming.ListResourceTemplatesTool, "resourceTemplates", "uriTemplate", $"Lists resource templates provided by MCP servers: resources that take parameters. {Kind} Prefer resource templates over web search when possible.",
            async (server, cursor, token) =>
            {
                var page = await server.ListResourceTemplatesAsync(cursor, token).ConfigureAwait(false);
                return (page.ResourceTemplates.Select(ToJson), page.NextCursor);
            });
        yield return new McpTool
        {
            Name = McpNaming.ReadResourceTool,
            Label = McpNaming.ReadResourceTool,
            Description = "Read a specific resource from an MCP server given the server name and resource URI.",
            Parameters = Schema("""
                { "type": "object", "properties": {
                    "server": { "type": "string", "description": "MCP server name exactly as configured. Must match the 'server' field returned by list_mcp_resources." },
                    "uri": { "type": "string", "description": "Resource URI to read. Must be one of the URIs returned by list_mcp_resources." }
                  }, "required": ["server", "uri"], "additionalProperties": false }
                """),
            OutputSchema = Schema("""
                { "type": "object", "properties": { "server": { "type": "string" }, "uri": { "type": "string" }, "contents": { "type": "array", "items": {
                    "type": "object", "properties": { "uri": { "type": "string" }, "mimeType": { "type": "string" }, "text": { "type": "string" }, "blob": { "type": "string", "description": "base64" } }, "required": ["uri"] } } },
                  "required": ["server", "uri", "contents"] }
                """),
            Exposure = exposure,
            Annotations = new McpToolAnnotations(true, null, null, null),
            ExecuteAsync = async (arguments, _, token) =>
            {
                var server = Find(Argument(arguments, "server") ?? throw new ArgumentException("server must be provided"));
                var uri = Argument(arguments, "uri") ?? throw new ArgumentException("uri must be provided");
                var result = await McpContent.ConvertResourceAsync(server.Name, uri, await server.ReadResourceAsync(uri, token).ConfigureAwait(false)).ConfigureAwait(false);
                return new McpToolResult(result.Content, result.Structured, false, server.Name, McpNaming.ReadResourceTool, result.FullOutputPath);
            },
        };

        McpTool List(string name, string key, string id, string description, Func<McpServerConnection, string?, CancellationToken, Task<(IEnumerable<JsonObject> Items, string? Next)>> page) => new()
        {
            Name = name,
            Label = name,
            Description = description,
            Parameters = Schema("""
                { "type": "object", "properties": {
                    "server": { "type": "string", "description": "MCP server name. Omit to list every server with resources." },
                    "cursor": { "type": "string", "description": "Opaque cursor from a previous call with the same server; omit for the first page." }
                  }, "additionalProperties": false }
                """),
            OutputSchema = Schema($$"""
                { "type": "object", "properties": { "server": { "type": "string" }, "nextCursor": { "type": "string" },
                    "{{key}}": { "type": "array", "items": { "type": "object", "properties": { "server": { "type": "string" }, "{{id}}": { "type": "string" }, "name": { "type": "string" }, "title": { "type": "string" }, "description": { "type": "string" }, "mimeType": { "type": "string" } }, "required": ["server", "{{id}}", "name"] } },
                    "errors": { "type": "array", "description": "Servers that could not be listed", "items": { "type": "object", "properties": { "server": { "type": "string" }, "error": { "type": "string" } }, "required": ["server", "error"] } } },
                  "required": ["{{key}}"] }
                """),
            Exposure = exposure,
            Annotations = new McpToolAnnotations(true, null, null, null),
            ExecuteAsync = async (arguments, _, token) =>
            {
                var serverName = Argument(arguments, "server");
                var cursor = Argument(arguments, "cursor");
                var payload = new JsonObject();
                if (serverName is not null)
                {
                    var server = Find(serverName);
                    var (items, next) = await page(server, cursor, token).ConfigureAwait(false);
                    payload["server"] = server.Name;
                    payload[key] = Listed(server, items);
                    if (next is not null) payload["nextCursor"] = next;
                }
                else
                {
                    if (cursor is not null) throw new ArgumentException("cursor can only be used when a server is specified");
                    var listings = await Task.WhenAll(servers().OrderBy(server => server.Name, StringComparer.Ordinal).Select(server => ListAllAsync(server, page, token))).ConfigureAwait(false);
                    payload[key] = new JsonArray([.. listings.SelectMany(listing => listing.Items)]);
                    var errors = listings.Where(listing => listing.Error is not null).Select(listing => (JsonNode)new JsonObject { ["server"] = listing.Server, ["error"] = listing.Error }).ToArray();
                    if (errors.Length > 0) payload["errors"] = new JsonArray(errors);
                }
                var (content, path) = await McpContent.LimitAsync([new McpText(payload.ToJsonString(McpContent.Readable))], McpContent.SaveToTempFile).ConfigureAwait(false);
                return new McpToolResult(content, payload, false, serverName ?? "", name, path);
            },
        };

        McpServerConnection Find(string name)
        {
            var available = servers();
            return available.FirstOrDefault(server => server.Name == name) ?? throw new ArgumentException(
                $"MCP server \"{name}\" has no resources{(available.Count > 0 ? $". Servers with resources: {string.Join(", ", available.Select(server => server.Name))}" : "")}");
        }
    }

    private static async Task<(string Server, JsonNode[] Items, string? Error)> ListAllAsync(
        McpServerConnection server, Func<McpServerConnection, string?, CancellationToken, Task<(IEnumerable<JsonObject> Items, string? Next)>> page, CancellationToken cancellationToken)
    {
        var all = new List<JsonNode>();
        try
        {
            var seen = new HashSet<string>();
            string? cursor = null;
            do
            {
                var (items, next) = await page(server, cursor, cancellationToken).ConfigureAwait(false);
                all.AddRange(Listed(server, items).Select(item => item!.DeepClone()));
                cursor = next;
            }
            // A server that repeats a cursor would never end.
            while (cursor is not null && seen.Add(cursor));
            return (server.Name, [.. all], null);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            return (server.Name, [], error.Message);
        }
    }

    private static JsonArray Listed(McpServerConnection server, IEnumerable<JsonObject> items) => new([.. items.Where(item => !IsApp(item)).Select(item =>
    {
        var listed = new JsonObject { ["server"] = server.Name };
        foreach (var (key, value) in item)
            if (key is not ("_meta" or "icons")) listed[key] = value?.DeepClone();
        return (JsonNode)listed;
    })]);

    private static bool IsApp(JsonObject item) => ((string?)item["uri"] ?? (string?)item["uriTemplate"] ?? "").StartsWith("ui://", StringComparison.Ordinal)
        || AppProfile().IsMatch((string?)item["mimeType"] ?? "");

    private static JsonObject ToJson<T>(T item) => (JsonObject)JsonSerializer.SerializeToNode(item, McpJsonUtilities.DefaultOptions)!;
    private static JsonObject Schema(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static string? Argument(JsonObject arguments, string key) => arguments[key] switch
    {
        null => null,
        JsonValue value when value.TryGetValue<string>(out var text) => text.Trim() is { Length: > 0 } trimmed ? trimmed : null,
        _ => throw new ArgumentException($"{key} must be a string"),
    };

    [GeneratedRegex(@";\s*profile\s*=\s*""?mcp-app""?", RegexOptions.IgnoreCase)]
    private static partial Regex AppProfile();
}
