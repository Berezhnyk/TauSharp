# Extensions

An extension is a C# class. It can add tools and commands, react to and change everything the agent does, add model providers, and draw in the terminal. The built-in MCP, codemode, llama.cpp and projects support are extensions that use only what is described here.

```csharp
public class Hello : IExtension
{
    public Task InitializeAsync(IExtensionApi tau)
    {
        tau.RegisterTool(new()
        {
            Name = "hello", Description = "Greets someone by name",
            Parameters = S.Object(("name", S.String("Who to greet"), true)),
            Execute = (call, ctx, ct) => Task.FromResult(ToolResult.Text($"Hello, {call.Arguments["name"]}!")),
        });
        tau.On<ToolCallEvent>((e, ctx) => { if (e.ToolName == "bash") ctx.UI.Notify("Running a command"); return Task.CompletedTask; });
        return Task.CompletedTask;
    }
}
```

Save it as `~/.tausharp/agent/extensions/hello.cs` and type `/reload`. No project, compiler or .NET installation is needed. There are more [examples](#examples) below.

## Where extensions are

| Place | |
|---|---|
| `~/.tausharp/agent/extensions/` | Yours |
| `.tausharp/extensions/` | The project's, after [trust](security.md#project-trust) |
| `tausharp -e <path or package>` | For one run |
| The setting `extensions`, and [packages](packages.md) | |

An extension is one of these:

- A `.cs` file. It is compiled when first used. The usual namespaces and `TauSharp.Agent`, `TauSharp.Ai`, `TauSharp.Extensibility` and `TauSharp.Tui` are already imported.
- A directory with `.cs` files, which are compiled together.
- A `.dll`, or a directory with a `.dll` of the same name and its dependencies. Use this when you need NuGet packages. The project refers to `TauSharp.Extensibility`; see [Packages](packages.md#make-one).

Every public class that implements `IExtension` and has a constructor without parameters is loaded. Extensions run in your process with your permissions. An exception in a handler is shown and does not stop the agent.

## Life cycle

A new object is created for each session: at the start and after `/new`, `/resume`, `/fork` and `/reload`. `InitializeAsync` registers things. Start timers, connections and processes in `SessionStartEvent` and end them in `SessionShutdownEvent`, because `InitializeAsync` also runs for commands such as `--list-models`.

To keep state, use `tau.AppendEntry("my-type", data)` and read it from `ctx.Session.GetBranch()` in `SessionStartEvent` and `SessionTreeEvent`. It then follows the conversation when the user goes back in the tree. `ctx.Session.LastEntryOf("my-type")` finds the newest entry in the whole file instead, and is much faster in a long conversation. `todo.cs` keeps its state in the `Details` of tool results in the same way.

## Tools

`ToolDefinition` has these properties besides the ones above:

| Property | |
|---|---|
| `PromptSnippet`, `PromptGuidelines` | A line in the system prompt's list of tools, and rules while the tool is active |
| `Exposure` | `Direct`; `Deferred` until the model finds it with `tool_search`; `Codemode` for scripts only; `Hidden` |
| `ExecutionMode` | `Sequential` if calls must not run at the same time |
| `OutputSchema` | Schema of `ToolResult.StructuredContent`, for scripts |
| `ActiveByDefault` | `false`: the user turns it on with `--tools` |
| `RenderCall`, `RenderResult` | Own drawing in the terminal |

Arguments are checked against `Parameters` before `Execute` runs. Throw an exception to report a failure to the model. Honor the cancellation token: escape cancels it. `call.OnUpdate(...)` shows progress. Keep results short; the model pays for every word. A tool with the name of a built-in tool replaces it.

`tau.CallToolAsync` calls another tool, `tau.SetActiveTools` changes which ones the model has, and `tau.RegisterToolRenderer` draws tools that are not yours.

## Events

Subscribe with `tau.On<TEvent>(async (e, ctx) => ...)`. Handlers run one after the other in load order, and the agent waits for them. Change what happens by setting the properties of the event.

| Event | When | You can |
|---|---|---|
| `SessionStartEvent`, `SessionShutdownEvent` | A session opens or closes | |
| `ProjectTrustEvent` | Before a project's resources load; only your own extensions get it | Decide |
| `ResourcesDiscoverEvent` | After resources were found | Add skills, prompts and themes |
| `InputEvent` | The user sent something | Rewrite it, or handle it yourself |
| `UserBashEvent` | `!command` | Rewrite, cancel, or give the output |
| `BeforeAgentStartEvent` | Before a run | Change the system prompt, add messages |
| `AgentStartEvent`, `AgentEndEvent` | A run of model requests | |
| `AgentBeforeSettleEvent` | The agent wants to stop | Let it continue |
| `AgentSettledEvent` | It has stopped, with nothing left to do | |
| `TurnStartEvent`, `TurnEndEvent` | One answer with its tool calls | Add messages, force or stop the next turn |
| `MessageStartEvent`, `MessageUpdateEvent`, `MessageEndEvent` | A message arrives | Replace the finished message |
| `ToolCallEvent` | Before a tool runs | Change its input, or `Block("reason")` |
| `ToolResultEvent` | After it ran | Change the result |
| `ToolExecutionStartEvent`, `...UpdateEvent`, `...EndEvent` | For display | |
| `ContextEvent` | Before a model request | Change the messages it gets, not the session |
| `BeforeProviderHeadersEvent`, `BeforeProviderRequestEvent` | The HTTP request | Change headers and body |
| `AfterProviderResponseEvent`, `ProviderStreamEvent` | The HTTP response | |
| `ModelSelectEvent`, `ThinkingLevelSelectEvent` | Changed by anyone | |
| `CacheWarmingDecisionEvent` | A cache is about to expire | Decide |
| `SessionBeforeSwitchEvent`, `SessionBeforeForkEvent` | `/new`, `/resume`, `/fork`, `/clone` | Cancel |
| `SessionBeforeCompactEvent` | Compaction | Cancel, or give the summary |
| `SessionCompactEvent`, `SessionCompactFailedEvent` | | |
| `SessionBeforeTreeEvent`, `SessionTreeEvent` | `/tree` | Cancel, or give the branch summary |
| `SessionInfoChangedEvent` | New session name | |
| `McpServersChangeEvent` | Extensions added MCP servers | |
| `UiPromptEvent` | A dialog opens or closes | |

If a `ToolCallEvent` handler fails, the tool call is blocked, so that a broken guard does not let everything through.

## Commands, keys and options

```csharp
tau.RegisterCommand("deploy", new() { Description = "Deploy", ArgumentHint = "<stage>", Handler = async (args, ctx) => { ... } });
tau.RegisterShortcut("ctrl+alt+d", "Deploy", async ctx => { ... });
tau.RegisterFlag("stage", FlagType.String, "Stage to deploy to", "test"); // --stage live, read with tau.GetFlag("stage")
```

Command handlers get a context that can also replace the session: `NewSessionAsync`, `ForkAsync`, `NavigateTreeAsync`, `SwitchSessionAsync`, `ReloadAsync`. Do not use `tau` and the old context after that.

An extension that also implements `ICliCommandProvider` adds shell commands: `tausharp deploy ...`.

## Settings page

`tau.RegisterSettings` adds a page to **Settings** in the desktop app, under **From extensions**, and to `/settings` in the terminal. You describe the fields, and TauSharp draws them, so the page looks like the others and works with the keyboard.

```csharp
tau.RegisterSettings(new()
{
    Title = "Web access",
    Description = "Searches the web and reads pages.",
    Fields = ctx =>
    {
        var c = MyConfig.Load(ctx.AgentDir);
        return
        [
            new ToggleField("on", "Search the web", null, c.On, (on, ct) => (c with { On = on }).SaveAsync(ctx.AgentDir)),
            new SecretField("key", "API key", "From your account page.", ctx.Credentials.Get("my-search") is not null, (key, ct) =>
                key is null ? ctx.Credentials.DeleteAsync("my-search", ct) : ctx.Credentials.ModifyAsync("my-search", _ => Task.FromResult<Credential?>(Credential.ApiKey(key)), ct)),
        ];
    },
});
```

| Field | |
|---|---|
| `ToggleField` | On or off |
| `ChoiceField` | One of several values |
| `TextField` | A line of text |
| `SecretField` | A key or password, which is never shown. It can be replaced and removed. |
| `ListField` | Several lines, one per entry |
| `ButtonField` | Does something, such as a test, and shows the text that it returns |

- You store the values where you want. Use a file of your own in `ctx.AgentDir`, written with `AtomicFile.WriteAllText` because a session can read it at the same time, and `ctx.Credentials` for keys.
- `Fields` runs when the page opens and again after each change. Leave out fields that do not matter for the values of others.
- Each change is saved at once. If a function throws, the user sees the message next to the field.
- There may be no session while the page is open, so everything that the page needs is in its context. Open sessions use a change as soon as you read your settings again: read them when you need them, not once at the start.
- The desktop app shows the pages of your own extensions, not those of a project's extensions. `/settings` in the terminal shows both.

## Messages

`tau.SendUserMessage("...")` speaks for the user. `tau.SendMessage(new("my-type", "..."), triggerTurn: true)` adds a message of your own; `RegisterMessageRenderer` draws it. While the agent works, `MessageDelivery` says when the message arrives: `Steer` after the current step, `FollowUp` when it is done, `NextTurn` with the user's next prompt.

## User interface

`ctx.UI` works in the terminal, in the desktop app and over [RPC](rpc.md#dialogs). With `--print` and `--mode json` nobody answers: `ctx.HasUI` is false and dialogs return their default.

| | |
|---|---|
| Ask | `SelectAsync`, `ConfirmAsync`, `InputAsync`, `EditorAsync` |
| Show | `Notify`, `SetStatus` in the footer, `SetWidget` next to the editor, `SetTitle`, `SetWorkingMessage` |
| Editor | `EditorText` |

These only do something in the terminal, where components draw lines of text:

```csharp
public interface IComponent { IReadOnlyList<string> Render(int width); }       // no line wider than width
public interface IFocusable : IComponent { bool HandleKey(KeyEvent key); ... } // true when the key was used
```

`TauSharp.Tui` has `Text`, `Box`, `Container`, `Markdown`, `SelectList`, `Editor` and more. `ctx.UI.Theme.Fg("accent", text)` colors text with the active [theme](themes.md).

| | |
|---|---|
| `CustomAsync<T>` | Your component in place of the editor until it calls `done(result)` |
| `SetWidget`, `SetFooter`, `SetHeader` | Your component in these places |
| `Terminal.OverlayAsync` | Above everything |
| `Terminal.EditorFactory` | Your own prompt editor, derived from `PromptEditor` |
| `Terminal.AddAutocompleteProvider` | Completions |
| `Terminal.OnKey` | Every key first |
| `Terminal.SetWorkingIndicator`, `SetTheme`, `ToolsExpanded`, ... | |

`ctx.UI.Terminal` is null outside the terminal. Handlers do not run on the thread that draws; the members of `ctx.UI` may be called from any thread, and `RequestRender()` draws again after you changed a component.

## Models

`ctx.Models` lists and finds models, sends requests with `Stream`, makes images with `GenerateImagesAsync` and asks decision models with `ClassifyAsync`. Credentials are added for you.

| | |
|---|---|
| `RegisterProvider(name, json)` | Adds or changes a provider. The format is that of [`models.json`](models.md#modelsjson). |
| `RegisterProvider(new ProviderDefinition {...})` | With code for login, credentials, the live model list or the request |
| `RegisterChatApi`, `RegisterImageApi`, `RegisterClassifierApi` | A new protocol. `AssistantStream.Run` helps to build the answer. |
| `RegisterVirtualModel` | A model that picks a real model for each request |

## More

| | |
|---|---|
| `tau.CreateAgentSessionAsync` | Another agent in the same process, with its own context, tools and directory |
| `tau.ExecAsync` | Runs a program and collects its output |
| `tau.RegisterMcpServer` | Adds an MCP server; the format is that of [`mcp.json`](mcp.md) |
| `tau.Events` | Messages between extensions |
| `tau.GetSettings` | All settings, with your own keys |
| `ctx.Compact`, `ctx.Abort`, `ctx.Shutdown`, `ctx.GetContextUsage` | |

## Examples

In the directory `examples/extensions`. Try one with `tausharp -e examples/extensions/todo.cs`.

| File | Shows |
|---|---|
| `hello.cs` | The smallest tool |
| `permission-gate.cs`, `protected-paths.cs` | Blocking tool calls, asking the user |
| `todo.cs` | State that follows the session tree, own drawing, a command |
| `plan-mode.cs` | Changing tools and system prompt, an option |
| `input-shortcuts.cs` | Rewriting and answering input |
| `git-checkpoint.cs` | Session entries, running programs |
| `subagent.cs` | Another agent as a tool |
| `custom-compaction.cs` | Own summaries, model requests |
| `custom-provider.cs`, `router.cs` | Providers and virtual models |
| `status-line.cs`, `minimal-tools.cs` | Footer, drawing of built-in tools |
| `settings-page.cs` | A page in the settings |
| `modal-editor.cs`, `issue-autocomplete.cs`, `snake.cs` | Editor, completions, own components |
