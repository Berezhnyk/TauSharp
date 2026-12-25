using System.Reflection;
using System.Text.Json.Nodes;
using TauSharp.Agent;
using TauSharp.Ai;
using TauSharp.Extensibility;
using TauSharp.Mcp;
using TauSharp.Mcp.Tests;
using Helpers = TauSharp.Mcp.Tests.Extensions;

namespace TauSharp.Extensions.Mcp.Tests;

/// <summary>Implements an interface from a table of members; everything else throws.</summary>
public class Fake : DispatchProxy
{
    public Dictionary<string, Func<object?[], object?>> Members { get; } = [];
    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        Members.TryGetValue(method!.Name, out var member) ? member(args ?? []) : throw new NotImplementedException(method.Name);

    public static (T Object, Dictionary<string, Func<object?[], object?>> Members) Create<T>() where T : class
    {
        var proxy = Create<T, Fake>();
        return (proxy, ((Fake)(object)proxy).Members);
    }
}

/// <summary>A stand-in for the harness that drives the extension through the public API.</summary>
public sealed class Harness : IAsyncDisposable
{
    public Workspace Workspace { get; } = new();
    public Dictionary<string, ToolDefinition> Tools { get; } = [];
    public List<string> Active { get; private set; } = ["read"];
    public List<McpServerRegistration> Registered { get; } = [];
    public Dictionary<string, Task> Pending { get; } = [];
    public List<string> Notices { get; } = [];
    public Queue<string> Answers { get; } = new();
    public List<string> Menus { get; } = [];
    public bool HasUI { get; set; } = true;
    private readonly List<(Type Event, Delegate Handler)> handlers = [];
    private readonly IExtensionContext context;
    private readonly IExtensionCommandContext commandContext;
    private CommandDefinition command = null!;

    public Harness()
    {
        var (ui, uiMembers) = Fake.Create<IExtensionUI>();
        uiMembers["Notify"] = args =>
        {
            lock (Notices) Notices.Add((string)args[0]!);
            return null;
        };
        uiMembers["SelectAsync"] = args =>
        {
            Menus.Add($"{args[0]}\n{string.Join('\n', (IReadOnlyList<string>)args[1]!)}");
            return Task.FromResult(Answers.TryDequeue(out var answer) ? ((IReadOnlyList<string>)args[1]!).First(option => option.StartsWith(answer)) : null);
        };
        uiMembers["InputAsync"] = args => Task.Delay(-1, ((DialogOptions)args[2]!).Cancel).ContinueWith(_ => (string?)null);
        uiMembers["OpenUrl"] = args =>
        {
            _ = Task.Run(async () =>
            {
                using var browser = new HttpClient();
                await browser.GetStringAsync((string)args[0]!);
            });
            return true;
        };
        var (models, modelMembers) = Fake.Create<IModelView>();
        modelMembers["GetApiKeyAsync"] = _ => Task.FromResult<string?>("key");
        context = Context<IExtensionContext>();
        commandContext = Context<IExtensionCommandContext>();

        T Context<T>() where T : class
        {
            var (value, members) = Fake.Create<T>();
            members["get_Cwd"] = _ => Workspace.Cwd;
            members["get_AgentDir"] = _ => Workspace.App.AgentDir;
            members["get_IsProjectTrusted"] = _ => true;
            members["get_HasUI"] = _ => HasUI;
            members["get_UI"] = _ => ui;
            members["get_Models"] = _ => models;
            members["get_Signal"] = _ => CancellationToken.None;
            return value;
        }
    }

    public async Task StartAsync()
    {
        var (api, members) = Fake.Create<IExtensionApi>();
        members["On"] = args =>
        {
            handlers.Add((args[0]!.GetType().GetGenericArguments()[0], (Delegate)args[0]!));
            return null;
        };
        members["RegisterTool"] = args =>
        {
            var tool = (ToolDefinition)args[0]!;
            lock (Tools) Tools[tool.Name] = tool;
            return null;
        };
        members["GetAllTools"] = _ =>
        {
            lock (Tools) return (IReadOnlyList<ToolInfo>)[.. Tools.Values.Select(tool => new ToolInfo(tool, Active.Contains(tool.Name), "test"))];
        };
        members["GetActiveTools"] = _ => (IReadOnlyList<string>)[.. Active];
        members["SetActiveTools"] = args =>
        {
            Active = [.. (IEnumerable<string>)args[0]!];
            return null;
        };
        members["RegisterPendingNamespace"] = args =>
        {
            Pending[((ToolNamespace)args[0]!).Name] = (Task)args[1]!;
            return null;
        };
        members["GetPendingNamespaces"] = _ => (IReadOnlyList<PendingNamespace>)[];
        members["GetMcpServers"] = _ => (IReadOnlyList<McpServerRegistration>)[.. Registered];
        members["RegisterCommand"] = args =>
        {
            command = (CommandDefinition)args[1]!;
            return null;
        };
        foreach (var name in new[] { "codemode", "tool_search" })
            Tools[name] = new ToolDefinition { Name = name, Description = name, ReachesTools = true, Execute = (_, _, _) => Task.FromResult(new ToolResult()) };
        await new McpExtension().InitializeAsync(api);
        await RaiseAsync(new SessionStartEvent(SessionStartReason.Startup));
    }

    public async Task RaiseAsync<T>(T raised) where T : ExtensionEvent
    {
        foreach (var (_, handler) in handlers.Where(entry => entry.Event == typeof(T)).ToArray()) await ((Func<T, IExtensionContext, Task>)handler)(raised, context);
    }

    public async Task<string?> PromptAsync()
    {
        var options = new SystemPromptOptions();
        await RaiseAsync(new BeforeAgentStartEvent("hi", [], options));
        return options.Sections.GetValueOrDefault("mcp_servers");
    }

    /// <summary>Calls a tool the way the agent does, hooks first.</summary>
    public async Task<ToolResult> CallAsync(string name, string arguments = "{}", Action<ToolResult>? onUpdate = null)
    {
        var input = (JsonObject)JsonNode.Parse(arguments)!;
        await RaiseAsync(new ToolCallEvent("1", name, input));
        return await Tools[name].Execute(new ToolInvocation("1", input, onUpdate ?? (_ => { })), context, CancellationToken.None);
    }

    public Task CommandAsync(string arguments, params string[] answers)
    {
        foreach (var answer in answers) Answers.Enqueue(answer);
        return command.Handler(arguments, commandContext);
    }

    public async Task<IReadOnlyList<string>> CompleteAsync(string prefix) => [.. (await command.Complete!(prefix, CancellationToken.None)).Select(item => item.Value)];

    public async Task ConnectedAsync()
    {
        foreach (var pending in Pending.Values.ToArray()) await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public static string Server(string mode, string extra = "") => $$"""{ "command": {{Workspace.TestServer}}, "args": ["{{mode}}"] {{extra}} }""";

    public async ValueTask DisposeAsync()
    {
        await RaiseAsync(new SessionShutdownEvent(SessionShutdownReason.Quit));
        Workspace.Dispose();
    }
}

public sealed class SessionTests
{
    private static string Text(ToolResult result) => string.Join('\n', result.Content.OfType<TextContent>().Select(content => content.Text));

    [Fact]
    public async Task Registers_calls_and_withdraws_tools()
    {
        await using var harness = new Harness();
        harness.Workspace.Global($$"""{ "mcpServers": { "my-srv": {{Harness.Server("normal", """, "toolExposure": { "env": "direct", "die": "hidden" }""")}} } }""");
        await harness.StartAsync();
        var section = await harness.PromptAsync();
        Assert.Contains("- mcp__my_srv (codemode): Echoes things", section);
        Assert.Equal(["read", "codemode"], harness.Active);
        Assert.Equal(ToolExposure.Deferred, harness.Tools["mcp__my_srv__echo"].Exposure);
        Assert.Equal(ToolExposure.Direct, harness.Tools["mcp__my_srv__env"].Exposure);
        Assert.Equal(ToolExposure.Hidden, harness.Tools["mcp__my_srv__die"].Exposure);
        Assert.Equal(["my-srv"], harness.Tools["mcp__my_srv__echo"].Namespace!.Aliases);

        var result = await harness.CallAsync("mcp__my_srv__echo", """{ "a": 1 }""");
        Assert.Equal("""{"a":1}""", Text(result));
        Assert.Equal("""{"a":1}""", (string?)result.StructuredContent!["content"]![0]!["text"]);
        Assert.True((await harness.CallAsync("mcp__my_srv__fail")).IsError);
        var updates = new List<string>();
        await harness.CallAsync("mcp__my_srv__slow", onUpdate: update => updates.Add(Text(update)));
        Assert.Equal("Progress 1/4", updates[0]);

        await harness.CallAsync("mcp__my_srv__grow");
        await Helpers.Until(() => harness.Tools["mcp__my_srv__echo"].Exposure == ToolExposure.Hidden, "withdrawn tool");
        Assert.Equal(ToolExposure.Deferred, harness.Tools["mcp__my_srv__grown"].Exposure);
        Assert.Contains("no longer available", (await Assert.ThrowsAsync<InvalidOperationException>(() => harness.CallAsync("mcp__my_srv__echo"))).Message);
    }

    [Fact]
    public async Task Reports_problems_once_and_shows_status()
    {
        await using var harness = new Harness { HasUI = false };
        harness.Workspace.Global($$"""{ "mcpServers": { "bad": {}, "broken": {{Harness.Server("crash")}}, "off": { "command": "x", "enabled": false } } }""");
        await harness.StartAsync();
        await Helpers.Until(() => harness.Notices.Count > 0, "report");
        Assert.Contains("config: ", harness.Notices[0]);
        Assert.Contains("broken: failed", harness.Notices[0]);
        Assert.Contains("closed the connection", (await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Pending["mcp__broken"])).Message);
        await harness.CommandAsync("");
        Assert.Contains("missing API key", harness.Notices[^1]);
        Assert.Contains("off: disabled", harness.Notices[^1]);
        await harness.CommandAsync("nonsense");
        Assert.StartsWith("Usage:", harness.Notices[^1]);
        await harness.CommandAsync("reconnect broken");
        Assert.Contains("\"broken\" failed", harness.Notices[^1]);
    }

    [Fact]
    public async Task Manages_servers_from_the_menu()
    {
        await using var harness = new Harness();
        harness.Workspace.Global($$"""{ "mcpServers": { "srv": {{Harness.Server("normal")}} } }""");
        await harness.StartAsync();
        await harness.ConnectedAsync();
        await harness.CommandAsync("", "srv", "Exposure", "direct", "Disable in this project");
        Assert.Equal(McpExposure.Direct, harness.Workspace.Load(trusted: false).Servers[0].Config.Exposure);
        Assert.False(harness.Workspace.Load().Servers[0].Config.Enabled);
        Assert.Equal(ToolExposure.Hidden, harness.Tools["mcp__srv__echo"].Exposure);
        Assert.Contains("is disabled", (await Assert.ThrowsAsync<InvalidOperationException>(() => harness.CallAsync("mcp__srv__echo"))).Message);
        Assert.Null(await harness.PromptAsync());

        await harness.CommandAsync("", "srv", "Enable");
        Assert.True(harness.Workspace.Load().Servers[0].Config.Enabled);
        Assert.Equal(ToolExposure.Direct, harness.Tools["mcp__srv__echo"].Exposure);
        Assert.Equal("{}", Text(await harness.CallAsync("mcp__srv__echo")));
        Assert.Equal(["login ", "logout ", "reconnect "], await harness.CompleteAsync(""));
        Assert.Equal(["reconnect srv"], await harness.CompleteAsync("reconnect s"));
    }

    [Fact]
    public async Task Follows_servers_of_other_extensions()
    {
        await using var harness = new Harness();
        harness.Workspace.Global($$"""{ "mcpServers": { "mine": {{Harness.Server("normal")}} } }""");
        harness.Registered.Add(new("mine", (JsonObject)JsonNode.Parse(Harness.Server("crash"))!, "other-extension"));
        await harness.StartAsync();
        harness.Registered.Add(new("theirs", (JsonObject)JsonNode.Parse(Harness.Server("normal"))!));
        await harness.RaiseAsync(new McpServersChangeEvent(harness.Registered));
        Assert.Equal("{}", Text(await harness.CallAsync("mcp__theirs__echo")));
        harness.HasUI = false;
        await harness.CommandAsync("");
        Assert.Contains("overridden: \"mine\"", harness.Notices[^1]);
        Assert.Contains("other-extension", harness.Notices[^1]);
        harness.Registered.Clear();
        await harness.RaiseAsync(new McpServersChangeEvent([]));
        Assert.Equal(ToolExposure.Hidden, harness.Tools["mcp__theirs__echo"].Exposure);
        Assert.Equal("{}", Text(await harness.CallAsync("mcp__mine__echo")));
    }

    [Fact]
    public async Task Signs_in_and_reads_resources()
    {
        await using var server = await HttpServer.StartAsync();
        server.RequireAuth = true;
        await using var harness = new Harness();
        harness.Workspace.Global($$"""{ "mcpServers": { "web": { "url": "{{server.Url}}", "exposure": "deferred" } } }""");
        await harness.StartAsync();
        await Helpers.Until(() => harness.Notices.Any(notice => notice.Contains("web: needs sign-in")), "report");
        Assert.False(harness.Tools.ContainsKey("list_mcp_resources"));
        await harness.CommandAsync("login");
        Assert.Equal("Signed in to MCP server \"web\" (1 tools).", harness.Notices[^1]);
        Assert.Contains("tool_search", harness.Active);
        Assert.Contains("\"uri\":\"x://a\"", Text(await harness.CallAsync("list_mcp_resources")));
        Assert.Contains("has no resources", (await Assert.ThrowsAsync<ArgumentException>(() => harness.CallAsync("read_mcp_resource", """{ "server": "x", "uri": "y" }"""))).Message);
        await harness.CommandAsync("logout web");
        Assert.Equal(ToolExposure.Deferred, harness.Tools["mcp__web__whoami"].Exposure);

        // A sign-in by another process is picked up on the next turn.
        var output = new StringWriter();
        var cli = new McpCli(new McpCliOptions { App = harness.Workspace.App, Cwd = harness.Workspace.Cwd, Output = output, Error = output, ReadLine = null, OpenUrl = url => _ = new HttpClient().GetStringAsync(url) });
        Assert.Equal(0, await cli.RunAsync(["login", "web"]));
        await harness.RaiseAsync(new TurnStartEvent(0));
        Assert.StartsWith("Bearer ", Text(await harness.CallAsync("mcp__web__whoami")));
    }

    [Fact]
    public void Keeps_the_prompt_section_bounded()
    {
        var config = McpServerConfig.Parse("a", JsonNode.Parse($$"""{ "command": "x", "description": "{{new string('d', 400)}}" }"""));
        var section = McpPrompt.Render(Enumerable.Range(0, 300).Select(index => (config, $"server-{index:000}", (string?)null)))!;
        Assert.InRange(section.Length, 3_500, 4_096);
        Assert.Contains("more servers; find their tools with api()", section);
        Assert.Contains(new string('d', 249) + "…", McpPrompt.Render([(config, "one", null)]));
    }

    [Fact]
    public async Task Shell_commands_edit_and_check_servers()
    {
        using var workspace = new Workspace();
        async Task<(int Code, string Output)> Run(params string[] arguments)
        {
            var output = new StringWriter();
            return (await new McpCli(new McpCliOptions { App = workspace.App, Cwd = workspace.Cwd, Output = output, Error = output, ReadLine = null }).RunAsync(arguments), output.ToString());
        }
        var program = Path.Combine(AppContext.BaseDirectory, "TestServer");
        Assert.Equal(0, (await Run("add", "one", "--env", "A=b=c", "--exposure", "direct", "--", program, "normal", "--url", "-l")).Code);
        var one = Assert.IsType<McpStdioServerConfig>(workspace.Load().Servers[0].Config);
        Assert.Equal(["normal", "--url", "-l"], one.Args);
        Assert.Equal("b=c", one.Env["A"]);
        var (code, listing) = await Run("list");
        Assert.Equal(0, code);
        Assert.Contains("one: connected, 6 tools (direct, global)", listing);

        Assert.Equal(0, (await Run("add", "two", "--url", "https://x.dev/mcp", "--bearer-token-env-var", "TOKEN")).Code);
        Assert.Equal("Bearer ${TOKEN}", ((McpHttpServerConfig)workspace.Load().Servers[1].Config).Headers["Authorization"]);
        Assert.Equal(1, (await Run("login", "two")).Code);
        Assert.Contains("only applies to", (await Run("add", "x", "--url", "https://x.dev", "--env", "A=b")).Output);
        Assert.Contains("Unknown option", (await Run("list", "--nope")).Output);
        Assert.Equal(0, (await Run("remove", "two")).Code);
        Assert.Equal(1, (await Run("remove", "two")).Code);
        Assert.Contains("trust it", (await Run("add", "-l", "p", "cmd")).Output);
        var json = JsonNode.Parse((await Run("list", "--json")).Output)!;
        Assert.Equal("connected", (string?)json["servers"]![0]!["state"]);
    }
}
