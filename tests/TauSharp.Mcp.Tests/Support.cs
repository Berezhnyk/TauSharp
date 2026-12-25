using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace TauSharp.Mcp.Tests;

/// <summary>A temporary agent directory and project.</summary>
public sealed class Workspace : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("tausharp-mcp-test-").FullName;
    public McpApp App { get; }
    public string Cwd { get; }
    public McpCredentialStore Credentials { get; }

    public Workspace()
    {
        App = new McpApp(Path.Combine(Root, "agent"));
        Cwd = Path.Combine(Root, "project");
        Directory.CreateDirectory(App.AgentDir);
        Directory.CreateDirectory(Path.Combine(Cwd, ".tausharp"));
        Credentials = new McpCredentialStore(App.CredentialsPath);
    }

    /// <summary>Path of the stdio server's executable, as a JSON string: Windows paths contain backslashes.</summary>
    public static string TestServer { get; } = JsonValue.Create(Path.Combine(AppContext.BaseDirectory, "TestServer")).ToJsonString();

    public void Global(string json) => File.WriteAllText(App.GlobalConfigPath, json);
    public void Project(string json) => File.WriteAllText(App.ProjectConfigPath(Cwd), json);
    public LoadedMcpConfig Load(bool trusted = true) => McpConfigFile.Load(App, Cwd, trusted);

    public McpServerConnection Connect(string json, string name = "test", Func<string, CancellationToken, Task<string?>>? providerToken = null) => new(
        new McpServerEntry(name, McpServerConfig.Parse(name, JsonNode.Parse(json)), App.GlobalConfigPath, McpScope.Global),
        new McpConnectionOptions { App = App, Cwd = Cwd, Credentials = Credentials, Log = new McpServerLog(App.LogPath), ProviderToken = providerToken });

    public McpServerConnection Stdio(string mode, string extra = "", params string[] more) => Connect(
        $$"""{ "command": {{TestServer}}, "args": {{new JsonArray([.. more.Prepend(mode).Select(arg => (JsonNode)arg)]).ToJsonString()}} {{extra}} }""");

    public void Dispose() => Directory.Delete(Root, recursive: true);
}

public static class Extensions
{
    public static string Text(this CallToolResult result) => string.Join('\n', result.Content.OfType<TextContentBlock>().Select(block => block.Text));

    public static async Task Until(Func<bool> condition, string what)
    {
        for (var wait = 0; wait < 200; wait++)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail($"Timed out waiting: {what}");
    }
}
