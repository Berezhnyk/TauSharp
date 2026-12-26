using System.Text.Json.Nodes;

namespace TauSharp.Mcp.Tests;

public sealed class ConfigTests : IDisposable
{
    private readonly Workspace workspace = new();
    public void Dispose() => workspace.Dispose();

    [Fact]
    public void Loads_stdio_and_http_servers()
    {
        workspace.Global("""{ "mcpServers": { "files": { "command": "npx", "args": ["-y", "pkg"], "timeout": 1.5 }, "docs": { "url": "https://example.com/mcp", "toolExposure": { "get_*": "direct", "get_x": "hidden" }, "exposure": "codemode-deferred" } } }""");
        var loaded = workspace.Load();
        Assert.Empty(loaded.Errors);
        var files = Assert.IsType<McpStdioServerConfig>(loaded.Servers[0].Config);
        Assert.Equal("npx -y pkg", files.Transport);
        Assert.Equal(TimeSpan.FromSeconds(1.5), files.Timeout);
        var docs = Assert.IsType<McpHttpServerConfig>(loaded.Servers[1].Config);
        Assert.Equal([McpExposure.Direct, McpExposure.Hidden, McpExposure.Codemode], new[] { "get_a", "get_x", "other" }.Select(docs.ExposureOf));
    }

    [Theory]
    [InlineData("""{ }""", "needs either")]
    [InlineData("""{ "type": "sse", "url": "https://x.dev" }""", "legacy SSE")]
    [InlineData("""{ "url": "ftp://x.dev" }""", "http or https")]
    [InlineData("""{ "url": 3 }""", "url must be a string")]
    [InlineData("""{ "command": "a", "args": [1] }""", "args must be")]
    [InlineData("""{ "command": "a", "enabled": "no" }""", "enabled must be")]
    [InlineData("""{ "command": "a", "timeout": 0 }""", "timeout must be")]
    [InlineData("""{ "command": "a", "exposure": "all" }""", "exposure must be")]
    [InlineData("""{ "command": "a", "protocol": "2025-11-25" }""", "protocol must be")]
    [InlineData("""{ "url": "http://x.dev", "auth": { "provider": "p" } }""", "auth requires an https URL")]
    [InlineData("""{ "url": "https://x.dev", "oauth": { "callbackUrl": "https://x.dev/cb" } }""", "oauth.callbackUrl must be")]
    [InlineData("""{ "url": "https://x.dev", "oauth": { "callbackUrl": "http://localhost:1/cb", "callbackPort": 2 } }""", "different ports")]
    [InlineData("""{ "url": "https://x.dev", "oauth": { "clientRegistration": "cimd" } }""", "not supported")]
    [InlineData("""{ "url": "https://x.dev", "oauth": { "authServerMetadataUrl": "http://x.dev/a" } }""", "must be an https URL")]
    public void Reports_invalid_entries_and_keeps_the_others(string entry, string expected)
    {
        workspace.Global($$"""{ "mcpServers": { "bad": {{entry}}, "good": { "command": "x" } } }""");
        var loaded = workspace.Load();
        Assert.Contains(expected, Assert.Single(loaded.Errors));
        Assert.Equal("good", Assert.Single(loaded.Servers).Name);
    }

    [Theory]
    [InlineData("{ nope")]
    [InlineData("[]")]
    [InlineData("""{ "mcpServers": [] }""")]
    [InlineData("""{ "mcpServers": { "a": { "command": "x" }, "a": { "command": "y" } } }""")]
    [InlineData("""{ "mcpServers": { "a b": { "command": "x" } } }""")]
    public void Reports_unusable_files(string json)
    {
        workspace.Global(json);
        var loaded = workspace.Load();
        Assert.StartsWith(workspace.App.GlobalConfigPath, Assert.Single(loaded.Errors));
        Assert.Empty(loaded.Servers);
    }

    [Fact]
    public void Project_overrides_replaces_and_needs_trust()
    {
        workspace.Global("""{ "mcpServers": { "a": { "command": "x", "env": { "K": "v" } }, "b": { "command": "x" }, "my-c": { "command": "x" } } }""");
        workspace.Project("""{ "autoEnableCodemode": false, "mcpServers": { "a": { "enabled": false }, "b": { "command": "y" }, "my_c": { "command": "z" }, "d": { "enabled": true }, "e": { "url": "https://x.dev", "auth": { "provider": "p" } } } }""");
        var loaded = workspace.Load();
        var a = loaded.Servers.Single(server => server.Name == "a");
        Assert.False(a.Config.Enabled);
        Assert.Equal("v", ((McpStdioServerConfig)a.Config).Env["K"]);
        Assert.Equal(workspace.App.ProjectConfigPath(workspace.Cwd), a.Override);
        Assert.Equal("y", loaded.Servers.Single(server => server.Name == "b").Config.Transport);
        Assert.False(loaded.AutoEnableCodemode);
        Assert.Collection(loaded.Errors,
            error => Assert.Contains("\"my_c\" conflicts with \"my-c\"", error),
            error => Assert.Contains("\"d\" needs", error),
            error => Assert.Contains("auth is only allowed", error));

        var untrusted = workspace.Load(trusted: false);
        Assert.Empty(untrusted.Errors);
        Assert.Null(untrusted.ProjectConfig);
        Assert.True(untrusted.Servers.All(server => server.Config.Enabled));
    }

    [Fact]
    public void Edits_keep_other_content_and_indentation()
    {
        workspace.Global("{\n\t\"other\": \"é <b>\",\n\t\"mcpServers\": {\n\t\t\"a\": { \"command\": \"x\", \"custom\": 1 }\n\t}\n}\n");
        var path = workspace.App.GlobalConfigPath;
        McpConfigFile.Update(path, "a", new McpServerPatch(Enabled: false, Exposure: McpExposure.Direct));
        var text = File.ReadAllText(path);
        Assert.Contains("\t\"other\": \"é <b>\"", text);
        Assert.Contains("\"custom\": 1", text);
        Assert.False(workspace.Load().Servers[0].Config.Enabled);
        McpConfigFile.Update(path, "a", new McpServerPatch(Enabled: true, Exposure: McpExposure.Codemode));
        Assert.DoesNotContain("enabled", File.ReadAllText(path));

        var project = workspace.App.ProjectConfigPath(workspace.Cwd);
        McpConfigFile.Update(project, "a", new McpServerPatch(Enabled: true), asOverride: true);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{ "mcpServers": { "a": { "enabled": true } } }"""), JsonNode.Parse(File.ReadAllText(project))));

        McpConfigFile.Update(path, "a", new McpServerPatch(ToolExposure: [new("x", McpExposure.Hidden), new("y*", McpExposure.Direct)]));
        Assert.Equal((McpExposure.Hidden, McpExposure.Direct), (workspace.Load(trusted: false).Servers[0].Config.ExposureOf("x"), workspace.Load(trusted: false).Servers[0].Config.ExposureOf("yes")));
        McpConfigFile.Update(path, "a", new McpServerPatch(ToolExposure: []));
        Assert.DoesNotContain("toolExposure", File.ReadAllText(path));

        Assert.False(McpConfigFile.Add(path, "b", McpServerConfig.Parse("b", JsonNode.Parse("""{ "url": "https://x.dev" }"""))));
        McpConfigFile.Replace(path, "a", "c", McpServerConfig.Parse("c", JsonNode.Parse("""{ "command": "y" }""")));
        Assert.Equal(["c", "b"], workspace.Load(trusted: false).Servers.Select(server => server.Name));
        Assert.Throws<McpConfigException>(() => McpConfigFile.Replace(path, "c", "b", McpServerConfig.Parse("b", JsonNode.Parse("""{ "command": "y" }"""))));
        Assert.Throws<McpConfigException>(() => McpConfigFile.Replace(path, "a", "d", McpServerConfig.Parse("d", JsonNode.Parse("""{ "command": "y" }"""))));
        Assert.True(McpConfigFile.Remove(path, "b"));
        Assert.False(McpConfigFile.Remove(path, "b"));
    }

    [Fact]
    public async Task Resolves_variables_and_commands()
    {
        Environment.SetEnvironmentVariable("TAUSHARP_TEST_TOKEN", "secret");
        Assert.Equal("Bearer secret-secret $5 ${not-a-name}", await ConfigValue.ResolveAsync("Bearer ${TAUSHARP_TEST_TOKEN}-$TAUSHARP_TEST_TOKEN $$5 ${not-a-name}", "x"));
        Assert.Equal("hello", await ConfigValue.ResolveAsync("!echo hello", "x"));
        Assert.Contains("TAUSHARP_TEST_UNSET", (await Assert.ThrowsAsync<McpConfigException>(() => ConfigValue.ResolveAsync("$TAUSHARP_TEST_UNSET", "x"))).Message);
        await Assert.ThrowsAsync<McpConfigException>(() => ConfigValue.ResolveAsync("!exit 1", "x"));
    }
}
