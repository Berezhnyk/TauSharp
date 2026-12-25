using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace TauSharp.Mcp.Tests;

public sealed class ContentTests
{
    private static CallToolResult Result(string json) => JsonSerializer.Deserialize<CallToolResult>(json, McpJsonUtilities.DefaultOptions)!;

    [Fact]
    public void Names_tools()
    {
        Assert.Equal("mcp__my_server__get_x_y", McpNaming.ToolName("my-server", "get-x.y"));
        var hashed = McpNaming.ToolName("s", "a-b", _ => true);
        Assert.Matches("^mcp__s__a_b_[0-9a-f]{8}$", hashed);
        Assert.Equal(64, McpNaming.ToolName("s", new string('x', 100)).Length);
        Assert.Equal("Search docs", McpNaming.Summary(null, "Usage rules:\n\nSearch docs\nmore"));
        Assert.Equal("Mine", McpNaming.Summary("Mine", "Theirs"));
        Assert.Equal("", McpNaming.Summary(null, null));
    }

    [Fact]
    public void Checks_and_normalizes_schemas()
    {
        Assert.True(McpSchemas.IsDeclarable(JsonNode.Parse("""{ "properties": { "a": { "enum": [{ "properties": { "$x": 1 } }] } } }""")));
        Assert.False(McpSchemas.IsDeclarable(JsonNode.Parse("""{ "anyOf": [{ "properties": { "$vectorSearch": {} } }] }""")));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{ "type": "object", "properties": {} }"""), McpSchemas.NormalizeInput([])));
        var schema = McpSchemas.Result(JsonNode.Parse("""{ "properties": { "$ref": { "$ref": "#/$defs/a" } }, "default": { "$ref": "#/x" } }"""));
        var structured = schema["properties"]!["structuredContent"]!;
        Assert.Equal("#/properties/structuredContent/$defs/a", (string?)structured["properties"]!["$ref"]!["$ref"]);
        Assert.Equal("#/x", (string?)structured["default"]!["$ref"]);
    }

    [Fact]
    public async Task Converts_blocks()
    {
        var saved = new List<(byte[] Data, string Extension)>();
        var converted = await McpContent.ConvertAsync("srv", "tool", Result("""
            { "content": [
              { "type": "text", "text": "hi" },
              { "type": "image", "data": "AAEC", "mimeType": "image/png" },
              { "type": "resource_link", "uri": "file:///a.txt", "name": "a", "mimeType": "text/plain", "size": 2048 },
              { "type": "resource", "resource": { "uri": "x://b", "text": "inline" } },
              { "type": "resource", "resource": { "uri": "x://h/c.pdf", "mimeType": "application/pdf", "blob": "AAEC" } },
              { "type": "resource", "resource": { "uri": "x://d", "mimeType": "application/json", "blob": "e30=" } },
              { "type": "resource", "resource": { "uri": "x://e", "mimeType": "image/gif", "blob": "AAEC" } }
            ], "_meta": { "x": 1 }, "structuredContent": { "n": 1 } }
            """), readableResources: true, (data, extension) =>
            {
                saved.Add((data.ToArray(), extension));
                return Task.FromResult("/tmp/saved");
            });
        Assert.Equal([
            new McpText("hi"),
            new McpImage("AAEC", "image/png"),
            new McpText("[Resource file:///a.txt \"a\" (text/plain, 2.0KB). Read it with read_mcp_resource (server \"srv\")]"),
            new McpText("inline"),
            new McpText("[Binary resource x://h/c.pdf (application/pdf, 3B) saved to /tmp/saved]"),
            new McpText("{}"),
            new McpImage("AAEC", "image/gif"),
        ], converted.Content);
        Assert.Equal(".pdf", Assert.Single(saved).Extension);
        Assert.Null(converted.Structured["_meta"]);
        Assert.Equal(1, (int)converted.Structured["structuredContent"]!["n"]!);
    }

    [Fact]
    public async Task Uses_structured_content_and_reports_silent_errors()
    {
        var structured = await McpContent.ConvertAsync("s", "t", Result("""{ "content": [], "structuredContent": { "a": "é" } }"""), false);
        Assert.Equal("{\n  \"a\": \"é\"\n}", Assert.IsType<McpText>(Assert.Single(structured.Content)).Text);
        var error = await McpContent.ConvertAsync("s", "t", Result("""{ "content": [], "isError": true }"""), false);
        Assert.True(error.IsError);
        Assert.Equal("MCP tool s/t returned an error", Assert.IsType<McpText>(Assert.Single(error.Content)).Text);
    }

    [Fact]
    public async Task Cuts_the_middle_of_long_text()
    {
        var text = "start" + new string('é', 30_000) + "end\n";
        string? full = null;
        var (content, path) = await McpContent.LimitAsync([new McpText(text), new McpImage("AA==", "image/png")], (data, _) =>
        {
            full = Encoding.UTF8.GetString(data.Span);
            return Task.FromResult("/tmp/full.txt");
        });
        Assert.Equal(text, full);
        Assert.Equal("/tmp/full.txt", path);
        var limited = Assert.IsType<McpText>(content[0]).Text;
        Assert.InRange(Encoding.UTF8.GetByteCount(limited), 20_000, 21_000);
        Assert.DoesNotContain('\uFFFD', limited);
        Assert.Contains("chars truncated", limited);
        Assert.Contains("Total output lines: 1\n", limited);
        Assert.IsType<McpImage>(content[1]);
    }

    [Fact]
    public void Formats_log_lines()
    {
        var time = new DateTimeOffset(2026, 1, 2, 3, 4, 5, 6, TimeSpan.Zero);
        Assert.Equal("2026-01-02T03:04:05.006Z [s] error db: a\n    b\n", McpServerLog.Format("s", JsonNode.Parse("""{ "level": "error", "logger": "db", "data": "a\nb" }"""), time));
        Assert.Equal("2026-01-02T03:04:05.006Z [s] info {\"k\":1}\n", McpServerLog.Format("s", JsonNode.Parse("""{ "data": { "k": 1 } }"""), time));
    }
}
