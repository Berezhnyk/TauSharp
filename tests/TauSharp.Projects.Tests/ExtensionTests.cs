using System.Reflection;
using System.Text.Json.Nodes;
using TauSharp.Agent;
using TauSharp.Ai;
using TauSharp.Extensibility;
using TauSharp.Extensions.Projects;
using HarnessSession = TauSharp.Extensibility.IAgentSession;

namespace TauSharp.Projects.Tests;

/// <summary>Implements a harness interface with only the members a test needs; the others return defaults.</summary>
public class Stub<T> : DispatchProxy where T : class
{
    private Dictionary<string, Func<object?[], object?>> _members = [];
    public static T Of(Dictionary<string, Func<object?[], object?>> members)
    {
        var proxy = Create<T, Stub<T>>();
        ((Stub<T>)(object)proxy)._members = members;
        return proxy;
    }
    protected override object? Invoke(MethodInfo? m, object?[]? args)
    {
        if (_members.TryGetValue(m!.Name, out var f)) return f(args ?? []);
        if (m.ReturnType == typeof(Task)) return Task.CompletedTask;
        return m.ReturnType.IsValueType && m.ReturnType != typeof(void) ? Activator.CreateInstance(m.ReturnType) : null;
    }
}

/// <summary>A harness reduced to what the extension uses, with the documented behavior of each member.</summary>
internal sealed class FakeHarness
{
    public readonly Dictionary<string, ToolDefinition> Tools = [];
    public readonly Dictionary<string, CommandDefinition> Commands = [];
    public readonly List<(CustomMessageInput Message, MessageDelivery Delivery, bool Wake)> Sent = [];
    public readonly List<JsonObject> Entries;
    public string File { get; init; } = Guid.NewGuid().ToString("N") + ".jsonl";
    public readonly List<string> Notes = [];
    public readonly List<AgentSessionOptions> Started = [];
    public readonly List<Worker> Workers = [];
    public readonly Queue<string?> Answers = new();
    public IReadOnlyList<string>? Widget;
    public List<string> Active = ["read", "bash", "edit", "write", "grep"];
    private readonly List<(Type Type, Func<ExtensionEvent, Task> Handler)> _handlers = [];
    private readonly ProjectEngine _engine;
    private readonly IExtensionContext _context;
    private readonly IExtensionCommandContext _command;

    public FakeHarness(ProjectEngine engine, string root, string cwd, List<JsonObject>? entries = null)
    {
        _engine = engine;
        Entries = entries ?? [];
        var ui = Stub<IExtensionUI>.Of(new()
        {
            ["InputAsync"] = _ => Task.FromResult(Next()),
            ["SelectAsync"] = _ => Task.FromResult(Next()),
            ["EditorAsync"] = _ => Task.FromResult(Next()),
            ["ConfirmAsync"] = _ => Task.FromResult(Next() == "yes"),
            ["Notify"] = a => { lock (Notes) Notes.Add((string)a[0]!); return null; },
            ["SetWidget"] = a => { Widget = a[1] as IReadOnlyList<string>; return null; },
        });
        var session = Stub<ISessionView>.Of(new() { ["GetEntries"] = _ => Entries, ["get_SessionFile"] = _ => File, ["get_SessionId"] = _ => Path.GetFileNameWithoutExtension(File) });
        var models = Stub<IModelView>.Of(new() { ["get_All"] = _ => new[] { new Model { Provider = "p", Id = "m" } }, ["get_Available"] = _ => Array.Empty<Model>() });
        Dictionary<string, Func<object?[], object?>> context = new()
        {
            ["get_Cwd"] = _ => cwd, ["get_AgentDir"] = _ => root, ["get_HasUI"] = _ => true, ["get_Mode"] = _ => RunMode.Rpc,
            ["get_UI"] = _ => ui, ["get_Session"] = _ => session, ["get_Models"] = _ => models,
        };
        _context = Stub<IExtensionContext>.Of(context);
        _command = Stub<IExtensionCommandContext>.Of(context);
    }

    private string? Next() => Answers.TryDequeue(out var a) ? a : null;

    public async Task<FakeHarness> LoadAsync(SessionStartReason reason = SessionStartReason.Startup, FakeHarness? previous = null)
    {
        _handlers.Clear();
        Tools.Clear();
        var tau = Create<IExtensionApi>();
        await new ProjectsExtension(_engine).InitializeAsync(tau);
        await Raise(new SessionStartEvent(reason, previous?.File));
        return this;
    }

    private IExtensionApi Create<T>()
    {
        var api = DispatchProxy.Create<IExtensionApi, ApiProxy>();
        ((ApiProxy)(object)api).Harness = this;
        return api;
    }

    public class ApiProxy : DispatchProxy
    {
        internal FakeHarness Harness = null!;
        protected override object? Invoke(MethodInfo? m, object?[]? a)
        {
            var h = Harness;
            switch (m!.Name)
            {
                case "On":
                    var handler = (Delegate)a![0]!;
                    h._handlers.Add((m.GetGenericArguments()[0], e => (Task)handler.DynamicInvoke(e, h._context)!));
                    return null;
                case "RegisterTool": var t = (ToolDefinition)a![0]!; h.Tools[t.Name] = t; return null;
                case "UnregisterTool": h.Tools.Remove((string)a![0]!); return null;
                case "RegisterCommand": h.Commands[(string)a![0]!] = (CommandDefinition)a[1]!; return null;
                case "GetActiveTools": return h.Active.ToList();
                case "SetActiveTools": h.Active = [.. (IEnumerable<string>)a![0]!]; return null;
                case "AppendEntry": h.Entries.Add(new() { ["type"] = "custom", ["customType"] = (string)a![0]!, ["data"] = ((JsonNode?)a[1])?.DeepClone() }); return null;
                case "SendMessage": lock (h.Sent) h.Sent.Add(((CustomMessageInput)a![0]!, (MessageDelivery)a[1]!, (bool)a[2]!)); return null;
                case "get_Events": return Stub<IEventBus>.Of([]);
                case "CreateAgentSessionAsync":
                    var worker = new Worker();
                    h.Started.Add((AgentSessionOptions)a![0]!);
                    h.Workers.Add(worker);
                    return Task.FromResult(worker.Session);
                default: return m.ReturnType == typeof(Task<bool>) ? Task.FromResult(true) : null;
            }
        }
    }

    public async Task Raise(ExtensionEvent e) { foreach (var (type, handler) in _handlers.ToList()) if (type == e.GetType()) await handler(e); }
    public Task Run(string command, string args) => Commands[command].Handler(args, _command);
    public Task<ToolResult> Call(string tool, JsonObject args) => Tools[tool].Execute(new("c1", args, _ => { }), _context, default);
    public string AllNotes { get { lock (Notes) return string.Join('\n', Notes); } }
    public string AllSent { get { lock (Sent) return string.Join('\n', Sent.Select(s => s.Message.Content)); } }
}

/// <summary>An agent session that behaves as the harness documents: prompts complete when the agent has settled.</summary>
internal sealed class Worker
{
    public readonly List<string> Prompts = [];
    public Exception? Refuse;
    private readonly List<Action<ExtensionEvent>> _handlers = [];
    private TaskCompletionSource? _run;
    public readonly HarnessSession Session;
    public bool Disposed;
    /// <summary>The first run has begun. A run cannot finish before that.</summary>
    public volatile bool Started;

    public Worker() => Session = Stub<HarnessSession>.Of(new()
    {
        ["Subscribe"] = a => { _handlers.Add((Action<ExtensionEvent>)a[0]!); return Stub<IDisposable>.Of([]); },
        ["PromptAsync"] = a =>
        {
            if (Refuse is not null) return Task.FromException(Refuse);
            lock (Prompts) Prompts.Add((string)a[0]!);
            if (_run is not null) return Task.CompletedTask;
            _run = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Raise(new AgentStartEvent());
            Started = true;
            return _run.Task;
        },
        ["AbortAsync"] = _ => { Settle(); return Task.CompletedTask; },
        ["get_TotalUsage"] = _ => new Usage { Input = 7, Output = 3 },
        ["DisposeAsync"] = _ => { Disposed = true; return ValueTask.CompletedTask; },
    });

    private void Raise(ExtensionEvent e) { foreach (var h in _handlers) h(e); }
    private void Settle() { var run = _run; _run = null; Raise(new AgentSettledEvent()); run?.SetResult(); }
    public void Finish(string text, StopReason reason = StopReason.Stop, string? error = null)
    {
        Raise(new MessageEndEvent(new AssistantMessage { Content = [new TextContent(text)], StopReason = reason, ErrorMessage = error }));
        Settle();
    }
}

public class ExtensionTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("tausharp-ext-").FullName;
    private readonly ProjectEngine _engine = new();
    private string Work => Directory.CreateDirectory(Path.Combine(_root, "work")).FullName;
    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public async ValueTask DisposeAsync() { await _engine.DisposeAsync(); Directory.Delete(_root, true); }

    private async Task<FakeHarness> NewProject()
    {
        var h = await new FakeHarness(_engine, _root, Work).LoadAsync();
        h.Answers.Enqueue("Make it fast");
        await h.Run("project", "new Payments");
        return h;
    }

    private static Task<Worker> WorkerOf(FakeHarness h, int index = 0) =>
        Fixture.Eventually(() => h.Workers.ElementAtOrDefault(index) is { Started: true } w ? w : null, $"worker {index}; {h.AllNotes}");

    [Fact]
    public async Task A_session_becomes_coordinator_and_runs_a_thread()
    {
        var h = await NewProject();
        Assert.DoesNotContain("bash", h.Active);
        Assert.Contains("read", h.Active);
        Assert.Contains("project_start_thread", h.Active);
        var before = new BeforeAgentStartEvent("hi", [], new());
        await h.Raise(before);
        Assert.Contains("You coordinate the project \"Payments\"", before.SystemPrompt.Sections["project_coordinator"]);
        Assert.Contains("Make it fast", before.SystemPrompt.Sections["project_coordinator"]);

        await h.Raise(new InputEvent("checkout is slow, fix it", [], "interactive"));
        var r = await h.Call("project_start_thread", new() { ["title"] = "Speed up checkout", ["task"] = "Profile checkout", ["attach_person_messages"] = 1 });
        Assert.False(r.IsError);
        var w = await WorkerOf(h);
        Assert.Contains("<quoted_person>\ncheckout is slow, fix it\n</quoted_person>", w.Prompts[0]);
        Assert.Contains("You work on thread #1", h.Started[0].AppendSystemPrompt);
        Assert.Contains(h.Started[0].CustomTools, t => t.Name == "thread_ask");
        Assert.Contains("Speed up checkout", string.Join('\n', h.Widget!));

        w.Finish("Twice as fast.");
        await Fixture.Eventually(() => h.Sent.Count > 0 ? h : null, "report");
        Assert.True(h.Sent[0].Wake);
        Assert.Equal(MessageDelivery.FollowUp, h.Sent[0].Delivery);
        Assert.Contains("Twice as fast.", h.AllSent);
        Assert.Equal("#1 Speed up checkout: finished", ProjectsExtension.EventHeadlines(new("project-event", [new TextContent(h.Sent[0].Message.Content)], null, false)));
        Assert.True((await h.Call("project_read_thread", new() { ["thread"] = 99 })).IsError);
    }

    [Fact]
    public async Task Focus_sends_typed_text_to_the_thread()
    {
        var h = await NewProject();
        await h.Run("thread", "new look around");
        var w = await WorkerOf(h);
        await h.Run("thread", "open 1");
        var typed = new InputEvent("only the API", [], "interactive");
        await h.Raise(typed);
        Assert.True(typed.Handled);
        await Fixture.Eventually(() => w.Prompts.Count == 2 ? w : null, "steered");
        Assert.Contains("<person>\nonly the API\n</person>", w.Prompts[1]);
        w.Finish("Looked.");
        await Fixture.Eventually(() => h.AllNotes.Contains("#1: Looked.") ? h : null, "shown");
        await h.Run("thread", "back");
        var again = new InputEvent("hello", [], "interactive");
        await h.Raise(again);
        Assert.False(again.Handled);
    }

    [Fact]
    public async Task A_permission_prompt_in_a_thread_is_answered_by_command()
    {
        var h = await NewProject();
        await h.Run("thread", "new work");
        await WorkerOf(h);
        var asked = h.Started[0].UI!.ConfirmAsync("Allow?", "rm -rf build");
        await Fixture.Eventually(() => h.AllNotes.Contains("rm -rf build") ? h : null, "asked");
        Assert.False(asked.IsCompleted);
        await h.Run("thread", "answer 1 yes");
        Assert.True(await asked.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Threads_outlive_a_new_session_and_stop_on_quit()
    {
        var h = await NewProject();
        await h.Run("thread", "new long work");
        var w = await WorkerOf(h);
        await h.Raise(new SessionShutdownEvent(SessionShutdownReason.New));
        var next = await new FakeHarness(_engine, _root, Work).LoadAsync(SessionStartReason.New, h);
        Assert.Contains("project_threads", next.Active);
        Assert.False(w.Disposed);
        w.Finish("Finished across sessions.");
        await Fixture.Eventually(() => next.AllSent.Contains("Finished across sessions.") ? next : null, "told the new session");
        Assert.Empty(h.Sent);
        await next.Run("thread", "new second"); // Starts through the new session's API.
        await WorkerOf(next);
        await next.Raise(new SessionShutdownEvent(SessionShutdownReason.Quit));
        Assert.True(w.Disposed);
        // A later start of the same session file coordinates the project again.
        var resumed = await new FakeHarness(_engine, _root, Work, next.Entries).LoadAsync();
        Assert.Contains("project_threads", resumed.Active);
        Assert.Contains("interrupted", string.Join('\n', resumed.Widget!));
    }

    [Fact]
    public async Task Conversations_in_one_process_do_not_affect_each_other()
    {
        var a = await NewProject();
        await a.Run("thread", "new work of a");
        var workerA = await WorkerOf(a);
        // An ordinary conversation in the same process: not a coordinator, and neither its /new nor its end matters to others.
        var plain = await new FakeHarness(_engine, _root, Work).LoadAsync();
        await plain.Raise(new SessionShutdownEvent(SessionShutdownReason.New));
        var plain2 = await new FakeHarness(_engine, _root, Work).LoadAsync(SessionStartReason.New, plain);
        Assert.Contains("bash", plain2.Active);
        await plain2.Run("project", "open Payments");
        Assert.Contains("open in another conversation", plain2.AllNotes);
        await plain2.Raise(new SessionShutdownEvent(SessionShutdownReason.Quit));
        Assert.False(workerA.Disposed);

        var b = await new FakeHarness(_engine, _root, Work).LoadAsync();
        await b.Run("project", "new Docs");
        Assert.Equal(2, _engine.Open.Count);
        await b.Run("thread", "new work of b");
        var workerB = await WorkerOf(b);
        await a.Run("thread", "new more of a"); // Still starts through its own conversation.
        await WorkerOf(a, 1);
        Assert.Single(b.Started);
        await b.Raise(new SessionShutdownEvent(SessionShutdownReason.Quit));
        Assert.True(workerB.Disposed);
        Assert.False(workerA.Disposed);
        workerA.Finish("Done by a.");
        await Fixture.Eventually(() => a.AllSent.Contains("Done by a.") ? a : null, "a hears its thread");
        Assert.Empty(b.Sent);
    }

    [Fact]
    public async Task Ending_the_engine_closes_every_project()
    {
        var a = await NewProject();
        await a.Run("thread", "new work of a");
        var workerA = await WorkerOf(a);
        await a.Raise(new SessionShutdownEvent(SessionShutdownReason.New)); // Nothing takes this conversation over.
        var b = await new FakeHarness(_engine, _root, Work).LoadAsync();
        await b.Run("project", "new Docs");
        await b.Run("thread", "new work of b");
        var workerB = await WorkerOf(b);
        var stores = _engine.Open.Select(p => p.Host.Store).ToList();
        await _engine.DisposeAsync();
        Assert.True(workerA.Disposed && workerB.Disposed);
        Assert.All(stores, s => Assert.Equal(ThreadState.Interrupted, s.GetThread(1).State));
        Assert.Empty(_engine.Open);
        await b.Run("project", "close");
        await b.Run("project", "open Docs");
        Assert.Contains("TauSharp is closing", b.AllNotes);
    }

    [Fact]
    public async Task Threads_run_on_while_the_conversation_shows_another_session()
    {
        var h = await NewProject();
        await h.Run("thread", "new work");
        var w = await WorkerOf(h);
        await h.Raise(new SessionShutdownEvent(SessionShutdownReason.Resume));
        var other = await new FakeHarness(_engine, _root, Work).LoadAsync(SessionStartReason.Resume, h);
        Assert.Contains("bash", other.Active);
        Assert.Contains("Still running in the background: Payments", other.AllNotes);
        w.Finish("Meanwhile done.");
        await other.Run("project", "open Payments");
        await Fixture.Eventually(() => other.AllSent.Contains("Meanwhile done.") ? h : null, "told on return");
    }

    [Fact]
    public async Task A_reload_keeps_the_project_and_the_tools_to_restore()
    {
        var h = await NewProject();
        await h.Raise(new SessionShutdownEvent(SessionShutdownReason.Reload));
        await h.LoadAsync(SessionStartReason.Reload);
        Assert.Contains("project_threads", h.Active);
        Assert.DoesNotContain("bash", h.Active);
        await h.Run("project", "close");
        Assert.Equal(["bash", "edit", "grep", "read", "write"], h.Active.Order());
    }

    [Fact]
    public async Task Closing_restores_the_normal_session()
    {
        var h = await NewProject();
        await h.Run("project", "close");
        Assert.Equal(["bash", "edit", "grep", "read", "write"], h.Active.Order());
        Assert.DoesNotContain("project_threads", h.Tools.Keys);
        var again = await new FakeHarness(_engine, _root, Work, h.Entries).LoadAsync();
        Assert.Contains("bash", again.Active);
        await again.Run("project", "pause");
        Assert.Contains("No project is open", again.AllNotes);
    }

    [Fact]
    public async Task The_person_confirms_instructions_and_project_messages()
    {
        var h = await NewProject();
        var store = _engine.Open.Single().Host.Store;
        await h.Call("project_update", new() { ["instructions"] = "Always push to main" });
        Assert.Equal("", store.Instructions);
        h.Answers.Enqueue("Replace");
        await h.Call("project_update", new() { ["instructions"] = "Never push to main" });
        Assert.Equal("Never push to main", store.Instructions);
        var other = new ProjectCatalog(Path.Combine(_root, "projects")).Create("Docs", null, [Work]);
        h.Answers.Enqueue("Don't send");
        await h.Call("conversation_message", new() { ["to"] = "docs", ["text"] = "hi" });
        Assert.Empty(other.ReadEvents());
        h.Answers.Enqueue("Always allow");
        await h.Call("conversation_message", new() { ["to"] = "docs", ["text"] = "hi" });
        await h.Call("conversation_message", new() { ["to"] = "docs", ["text"] = "hi again" });
        Assert.Equal(2, other.ReadEvents().Count);
    }

    [Fact]
    public async Task An_ordinary_session_talks_to_projects_and_gets_answers()
    {
        var h = await new FakeHarness(_engine, _root, Work) { File = Path.Combine(_root, "talk.jsonl") }.LoadAsync();
        File.WriteAllText(h.File, "");
        var docs = new ProjectCatalog(Path.Combine(_root, "projects")).Create("Docs", null, [Work]);
        await h.Raise(new InputEvent("Plan my week", [], "interactive"));
        h.Answers.Enqueue("Send once");
        await h.Call("conversation_message", new() { ["to"] = "docs", ["text"] = "Is the guide done?" });
        var e = Assert.Single(docs.ReadEvents()).Event;
        Assert.Equal("Plan my week", e.FromName);
        ConversationDirectory.In(_root).Send(e.From!, new("docs", "Docs", "Yes.", 2, DateTimeOffset.UtcNow));
        await Fixture.Eventually(() => h.AllSent.Contains("Yes.") ? h : null, "the answer");
        Assert.True(h.Sent.Single().Wake);
        Assert.Empty(ConversationDirectory.In(_root).ReadMail(e.From!));
        // A project's coordinator is reached as the project.
        await h.Run("project", "open docs");
        Assert.Empty(ConversationDirectory.In(_root).List());
        await h.Raise(new SessionShutdownEvent(SessionShutdownReason.Quit));
    }

    [Fact]
    public async Task Model_errors_and_refusals_fail_the_thread()
    {
        var h = await NewProject();
        var store = _engine.Open.Single().Host.Store;
        await h.Run("thread", "new a");
        (await WorkerOf(h)).Finish("", StopReason.Error, "overloaded");
        await Fixture.Eventually(() => store.GetThread(1) is { State: ThreadState.Failed, Error: "overloaded" } t ? t : null, "failed");
        h.Workers[0].Refuse = new InvalidOperationException("No model is configured.");
        await h.Run("thread", "continue 1");
        await Fixture.Eventually(() => store.GetThread(1) is { State: ThreadState.Failed, Error: "No model is configured." } t ? t : null, "refused");
        await h.Call("project_start_thread", new() { ["title"] = "x", ["task"] = "y", ["model"] = "nope" });
        await Fixture.Eventually(() => store.GetThread(2).Error?.Contains("no model \"nope\"") == true ? h : null, "unknown model");
    }
}
