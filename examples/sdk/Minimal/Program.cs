// Runs one prompt with the user's settings, credentials, tools and extensions, and prints the answer as it arrives.
// Usage: dotnet run --project examples/sdk/Minimal -- "What does this project do?"
using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Extensibility;
using TauSharp.Hosting;

await using var services = Host.CreateServices();
await using var runtime = await AgentRuntime.CreateAsync(services, new() { Cwd = Environment.CurrentDirectory }, SessionStore.InMemory(Environment.CurrentDirectory));
if (runtime.Session.Model is null) { Console.Error.WriteLine("Sign in first: tausharp auth login <provider>"); return 1; }

runtime.Subscribe(e =>
{
    if (e is MessageUpdateEvent { Delta: BlockDelta { Type: "text_delta" } d }) Console.Write(d.Delta);
    else if (e is ToolExecutionStartEvent t) Console.WriteLine($"\n[{t.ToolName} {t.Args.ToJsonString()}]");
});
await runtime.StartAsync();
await runtime.Session.PromptAsync(args.Length > 0 ? string.Join(' ', args) : "What does this project do?");
await runtime.Session.WaitForIdleAsync();
Console.WriteLine();
if (runtime.Session.LastError is { } error) { Console.Error.WriteLine(error); return 1; }
return 0;
