global using ThreadState = TauSharp.Projects.ThreadState;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace TauSharp.Projects.Tests;

/// <summary>Agents that do what the test tells them.</summary>
internal sealed class FakeSessions : IAgentSessionFactory
{
    public readonly ConcurrentDictionary<int, FakeSession> Open = new();
    public readonly ConcurrentQueue<AgentSessionRequest> Requests = new();
    public Func<AgentSessionRequest, Task>? OnStart;
    public Action<FakeSession>? OnCreated;

    public async Task<IAgentSession> StartAsync(AgentSessionRequest request, Action<AgentEvent> onEvent, CancellationToken ct = default)
    {
        Requests.Enqueue(request);
        if (OnStart is not null) await OnStart(request);
        var session = new FakeSession(onEvent, request);
        OnCreated?.Invoke(session);
        return Open[request.ThreadId] = session;
    }
}

internal sealed class FakeSession(Action<AgentEvent> onEvent, AgentSessionRequest request) : IAgentSession
{
    public readonly List<string> Prompts = [];
    public readonly List<(string Id, string? Answer)> Answers = [];
    public static readonly string File = Path.Combine(Path.GetTempPath(), "tausharp-projects-test-session.jsonl");
    public string SessionFile = File;
    public ThreadUsage Usage = new(100, 20, 0, 0, 0.5m);
    public bool Running, Disposed;
    public AgentSessionRequest Request => request;

    public Task PromptAsync(string text, CancellationToken ct = default)
    {
        lock (Prompts) Prompts.Add(text);
        if (!Running) { Running = true; onEvent(new AgentEvent.Started()); }
        return Task.CompletedTask;
    }
    public Task AbortAsync(CancellationToken ct = default) { if (Running) { Running = false; onEvent(new AgentEvent.Settled(null, true, null)); } return Task.CompletedTask; }
    public Task AnswerAsync(string id, string method, string? answer, CancellationToken ct = default) { Answers.Add((id, answer)); return Task.CompletedTask; }
    public Task<AgentStats?> GetStatsAsync(CancellationToken ct = default) => Task.FromResult<AgentStats?>(new(SessionFile, Usage));
    public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    public void Finish(string text, string? error = null) { Running = false; onEvent(new AgentEvent.Settled(text, false, error)); }
    public void Raise(AgentEvent e) => onEvent(e);
}

internal sealed class FakeSink : ICoordinatorSink
{
    public readonly ConcurrentQueue<(string Text, bool Wake)> Messages = new();
    public Task DeliverAsync(string text, bool wake) { Messages.Enqueue((text, wake)); return Task.CompletedTask; }
    public string All => string.Join("\n", Messages.Select(m => m.Text));
}

internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now = start;
    public override DateTimeOffset GetUtcNow() => Now;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}

internal sealed class Fixture : IAsyncDisposable
{
    public readonly string Root = Directory.CreateTempSubdirectory("tausharp-projects-").FullName;
    public readonly string Work;
    public readonly ProjectCatalog Catalog;
    public readonly ProjectStore Store;
    public readonly FakeSessions Sessions = new();
    public readonly FakeSink Sink = new();
    public readonly List<Exception> Errors = [];
    public readonly ManualTime Time = new(new DateTimeOffset(2027, 1, 4, 8, 0, 0, TimeSpan.Zero));
    public IPullRequestSource? PullRequests;
    public AgentRunner? Runner;
    public ProjectHost Host = null!;

    public Fixture()
    {
        Work = Directory.CreateDirectory(Path.Combine(Root, "work")).FullName;
        Catalog = new(Path.Combine(Root, "projects"), Time);
        Store = Catalog.Create("Test project", "Ship it", [Work]);
    }

    public async Task<Fixture> OpenAsync(IAgentSessionFactory? sessions = null)
    {
        Host = await ProjectHost.OpenAsync(Store, new() { Sessions = sessions ?? Sessions, Runner = Runner, Catalog = Catalog, Time = Time, PullRequests = PullRequests, PullRequestInterval = TimeSpan.Zero, Tick = TimeSpan.FromMilliseconds(20), OnError = Errors.Add }) ?? throw new("locked");
        Host.Attach(Sink);
        return this;
    }

    /// <summary>Opens the project again as if TauSharp had crashed while the thread worked.</summary>
    public async Task CrashAsync(int id)
    {
        await Host.DisposeAsync();
        Sessions.Open.Clear();
        Store.UpdateThread(id, t => t with { State = ThreadState.Working });
        await OpenAsync();
    }

    public Task<ProjectThread> Start(string title = "Fix the bug", string task = "Fix it") => Host.StartThreadAsync(new() { Title = title, Task = task });
    public Task<ProjectThread> Reaches(int id, ThreadState state, int seconds = 10) => Eventually(() => Store.GetThread(id) is { } t && t.State == state ? t : null, $"thread {id} {state}, is {Store.TryGetThread(id)?.State}: {Store.TryGetThread(id)?.Error}", seconds);
    public Task<FakeSession> Running(int id) => Eventually(() => Sessions.Open.TryGetValue(id, out var s) && s.Running ? s : null, $"thread {id} running");
    public Task<string> Told(string part) => Eventually(() => Sink.All.Contains(part) ? Sink.All : null, $"coordinator told \"{part}\"; got: {Sink.All}");
    public ProjectTool ThreadTool(int id, string name) => ProjectTools.ForThread(Store, id).Single(t => t.Name == name);

    public static async Task<T> Eventually<T>(Func<T?> get, string what, int seconds = 10) where T : class
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            if (get() is { } x) return x;
            await Task.Delay(10);
        }
        throw new TimeoutException($"Never happened: {what}");
    }

    public static Task<string> Call(ProjectTool t, object args) => t.Execute(System.Text.Json.JsonSerializer.SerializeToElement(args), default);

    public static async Task Git(string dir, params string[] args)
    {
        var (code, _, error) = await Command.RunAsync("git", ["-C", dir, "-c", "user.name=t", "-c", "user.email=t@example.com",
            // Without these, a commit can leave a detached clean-up process behind.
            "-c", "gc.auto=0", "-c", "maintenance.auto=false", .. args]);
        if (code != 0) throw new(error);
    }

    public async ValueTask DisposeAsync()
    {
        if (Host is not null) await Host.DisposeAsync();
        ProjectCatalog.DeleteTree(Root);
    }
}
