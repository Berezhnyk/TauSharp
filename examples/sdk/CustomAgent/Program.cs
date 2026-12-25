// An agent of its own: only the tools given here, its own system prompt, and none of the user's extensions or settings files.
// A scripted model answers, so that it runs without an account. Replace the registration with a real provider to use one.
using System.Text.Json.Nodes;
using TauSharp.Agent;
using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Extensibility;

var agentDir = Directory.CreateTempSubdirectory("custom-agent-").FullName;
try
{
    var model = new FauxApi().Call("weather", new() { ["city"] = "Berlin" }).Reply("It is sunny in Berlin.");
    var models = new ModelRegistry(new MemoryCredentialStore(), providers: []);
    models.Register(model); models.Register(FauxApi.Provider());

    var services = new AgentServices
    {
        AgentDir = agentDir, Models = models, Loader = new(Path.Combine(agentDir, "cache")),
        BuiltIns = [new("weather", () => new Weather())],
    };
    var options = new RuntimeOptions { Cwd = agentDir, Tools = new(["weather"]), Resources = new() { SystemPrompt = "You answer questions about the weather.", NoContextFiles = true } };
    await using var runtime = await AgentRuntime.CreateAsync(services, options, SessionStore.InMemory(agentDir));
    runtime.Subscribe(e => { if (e is ToolExecutionEndEvent t) Console.WriteLine($"{t.ToolName}: {t.Result.Content.PlainText()}"); });
    await runtime.StartAsync();
    await runtime.Session.PromptAsync("How is the weather in Berlin?");
    await runtime.Session.WaitForIdleAsync();
    Console.WriteLine(runtime.Session.LastAssistantText);
}
finally { Directory.Delete(agentDir, true); }

class Weather : IExtension
{
    public Task InitializeAsync(IExtensionApi tau)
    {
        tau.RegisterTool(new()
        {
            Name = "weather", Description = "Current weather of a city", Parameters = S.Object(("city", S.String(), true)),
            Execute = (call, ctx, ct) => Task.FromResult(ToolResult.Text("sunny, 24 °C")),
        });
        return Task.CompletedTask;
    }
}
