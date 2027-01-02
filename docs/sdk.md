# .NET library

The packages of a [release](https://github.com/Berezhnyk/TauSharp/releases) let you run agents in your own program. `TauSharp.Hosting` brings everything:

```csharp
using TauSharp.CodingAgent;
using TauSharp.Hosting;

var cwd = Environment.CurrentDirectory;
await using var services = Host.CreateServices(); // settings, credentials, models and extensions of the user
await using var runtime = await AgentRuntime.CreateAsync(services, new() { Cwd = cwd }, SessionStore.InMemory(cwd));
await runtime.StartAsync();
await runtime.Session.PromptAsync("What does this project do?");
Console.WriteLine(runtime.Session.LastAssistantText);
```

A program that stays open can also run [jobs](factory.md): call `services.Start()` once.

`examples/sdk/Minimal` prints the answer while it arrives. `examples/sdk/CustomAgent` is an agent with only its own tools and prompt, and none of the user's configuration.

| Type | |
|---|---|
| `AgentServices` | Once per process: models, credentials, built-in extensions. Dispose it last, so that no agent keeps running |
| `RuntimeOptions` | Directory, tools, resources, trust |
| `SessionStore` | `InMemory`, `Create`, `Open`: where the conversation is |
| `AgentRuntime` | One conversation window: new, resume, fork, reload. `Subscribe` gets the [events](extensions.md#events). Set `UI` to answer dialogs of extensions. |
| `AgentSession` | `PromptAsync`, `Steer`, `FollowUp`, `AbortAsync`, `CompactAsync`, `SetModelAsync` |

A program that sets no `Trust` does not load the project's settings and extensions.

## Smaller parts

| Package | Use it alone for |
|---|---|
| `TauSharp.Ai` | Requests to all providers through one interface: `new ModelRegistry(credentials, providers: ...).Stream(model, messages)` |
| `TauSharp.Agent` | An agent loop with your own tools, without files, settings or extensions |
| `TauSharp.Tui` | Terminal interfaces |
| `TauSharp.Mcp` | An MCP client |

`FauxApi` in `TauSharp.Ai` is a scripted model for tests.
