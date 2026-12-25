using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace TauSharp.Mcp.Tests;

public sealed class StdioTests : IDisposable
{
    private readonly Workspace workspace = new();
    public void Dispose() => workspace.Dispose();

    [Theory]
    [InlineData("normal")]
    [InlineData("old")]
    public async Task Calls_tools_and_logs(string mode)
    {
        await using var server = workspace.Stdio(mode);
        await server.ConnectAsync();
        Assert.Equal(McpServerState.Connected, server.State);
        Assert.Contains(server.Tools, tool => tool.Name == "echo");
        Assert.Equal("Echoes things", McpNaming.Summary(null, server.Instructions));
        var result = await server.CallToolAsync("echo", new JsonObject { ["a"] = new JsonArray(1, null, "x") });
        Assert.Equal("""{"a":[1,null,"x"]}""", result.Text());
        // The notification may be handled after the result, and writing creates the file first.
        await Extensions.Until(() => new FileInfo(workspace.App.LogPath) is { Exists: true, Length: > 0 }, "log");
        using var log = new StreamReader(new FileStream(workspace.App.LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        Assert.EndsWith("[test] warning echo: called\n", await log.ReadToEndAsync());
    }

    [Fact]
    public async Task Passes_resolved_environment()
    {
        Environment.SetEnvironmentVariable("TAUSHARP_TEST_SOURCE", "from-env");
        await using var server = workspace.Stdio("normal", """, "env": { "TARGET": "${TAUSHARP_TEST_SOURCE}" }""");
        Assert.Equal("from-env", (await server.CallToolAsync("env", new JsonObject { ["name"] = "TARGET" })).Text());
    }

    [Fact]
    public async Task Progress_restarts_the_timeout()
    {
        await using var server = workspace.Stdio("normal", """, "timeout": 1""");
        var progress = new List<double>();
        var result = await server.CallToolAsync("slow", [], value => progress.Add(value.Progress));
        Assert.Equal("done", result.Text());
        // The last notification races with the result.
        Assert.Equal([1, 2, 3], progress.Take(3));
        await Assert.ThrowsAsync<TimeoutException>(() => server.CallToolAsync("slow", new JsonObject { ["quiet"] = true }));
    }

    [Fact]
    public async Task Follows_tool_changes()
    {
        await using var server = workspace.Stdio("normal");
        await server.CallToolAsync("grow", []);
        await Extensions.Until(() => server.Tools.Any(tool => tool.Name == "grown"), "new tool");
        Assert.DoesNotContain(server.Tools, tool => tool.Name == "echo");
    }

    [Fact]
    public async Task Reconnects_after_the_server_died()
    {
        await using var server = workspace.Stdio("normal");
        await Assert.ThrowsAnyAsync<Exception>(() => server.CallToolAsync("die", []));
        await Extensions.Until(() => server.State == McpServerState.Disconnected, "disconnect");
        Assert.Contains("out of memory", server.Error);
        Assert.Equal("{}", (await server.CallToolAsync("echo", [])).Text());
        Assert.Equal(McpServerState.Connected, server.State);
    }

    [Fact]
    public async Task Speaks_the_stateless_revision_when_initialize_is_rejected()
    {
        await using var server = workspace.Stdio("stateless");
        await server.ConnectAsync();
        Assert.Equal("{}", (await server.CallToolAsync("echo", [])).Text());
        await Extensions.Until(() => server.Tools.Any(tool => tool.Name == "late"), "tool announced on the subscription");
    }

    [Fact]
    public async Task Reports_why_a_server_failed()
    {
        await using var crashed = workspace.Stdio("crash");
        await Assert.ThrowsAsync<McpException>(() => crashed.ConnectAsync());
        Assert.Equal(McpServerState.Failed, crashed.State);
        Assert.Matches(@"^the server closed the connection( \(exit code 3\))?\nmissing API key$", crashed.Error);

        await using var missing = workspace.Connect("""{ "command": "tausharp-no-such-program" }""");
        await Assert.ThrowsAsync<McpException>(() => missing.ConnectAsync());
        // On Windows, commands start through cmd.exe, which reports the missing program itself.
        Assert.Contains(OperatingSystem.IsWindows() ? "not recognized" : "No such file", missing.Error);

        await using var silent = workspace.Stdio("ignore-initialize", """, "timeout": 1""");
        await Assert.ThrowsAsync<McpException>(() => silent.ConnectAsync());
        Assert.Contains("timed out", silent.Error);
    }

    [Fact]
    public async Task Reports_a_server_that_stopped_reading()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs a POSIX shell.");
        // The first message finds nobody who reads it, as when a server fails right at its start.
        await using var deaf = workspace.Connect("""{ "command": "sh", "args": ["-c", "exec 0<&-; echo missing API key >&2; sleep 3"] }""");
        await Assert.ThrowsAsync<McpException>(() => deaf.ConnectAsync());
        Assert.StartsWith("the server closed the connection", deaf.Error);
    }

    [Fact]
    public async Task Shares_one_connection_attempt_and_closes_while_connecting()
    {
        var starts = Path.Combine(workspace.Root, "starts");
        await using (var server = workspace.Stdio("normal", "", "--startup-file", starts))
        {
            await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => server.CallToolAsync("echo", [])));
        }
        Assert.Single(File.ReadAllLines(starts));

        var hanging = workspace.Stdio("ignore-initialize");
        var connecting = hanging.ConnectAsync();
        await Task.Delay(300);
        await hanging.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        Assert.Equal(McpServerState.Closed, hanging.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => hanging.ConnectAsync());
    }
}
