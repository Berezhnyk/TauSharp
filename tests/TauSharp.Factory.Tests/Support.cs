using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using TauSharp.Projects;

namespace TauSharp.Factory.Tests;

/// <summary>An agent that does what the test tells it.</summary>
internal sealed class FakeAgent(StepSessionRequest request, string file, Action<AgentEvent> onEvent) : IAgentSession
{
    public readonly ConcurrentQueue<string> Prompts = new();
    public readonly ConcurrentQueue<(string Id, string? Answer)> Answers = new();
    public ThreadUsage Usage = new(0, 0, 0, 0, 0);
    public bool Running, Disposed;
    public StepSessionRequest Request => request;
    public string File => file;
    public string Step => request.Title[(request.Title.LastIndexOf(' ') + 1)..];
    /// <summary>The folder for files, as the prompt names it.</summary>
    public string Output => Prompts.First().Split('\n').First(l => l.StartsWith("Write the files")).Replace("Write the files you deliver into ", "").Trim();

    public Task PromptAsync(string text, CancellationToken ct = default)
    {
        Prompts.Enqueue(text);
        Running = true;
        System.IO.File.AppendAllText(file, text + "\n");
        onEvent(new AgentEvent.Started());
        return Task.CompletedTask;
    }
    public Task AbortAsync(CancellationToken ct = default) { if (Running) { Running = false; onEvent(new AgentEvent.Settled(null, true, null)); } return Task.CompletedTask; }
    public Task AnswerAsync(string id, string method, string? answer, CancellationToken ct = default) { Answers.Enqueue((id, answer)); return Task.CompletedTask; }
    public Task<AgentStats?> GetStatsAsync(CancellationToken ct = default) => Task.FromResult<AgentStats?>(new(file, Usage));
    public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }

    public void Raise(AgentEvent e) => onEvent(e);
    public void Settle(string? error = null) { Running = false; onEvent(new AgentEvent.Settled("", false, error)); }
    public Task<string> Call(string tool, object args) => request.Tools.Single(t => t.Name == tool).Execute(JsonSerializer.SerializeToElement(args), default);
    public void Deliver(string result, params (string Name, string Text)[] files)
    {
        foreach (var (name, text) in files) System.IO.File.WriteAllText(Path.Combine(Output, name), text);
        Call(StepTools.Finish, new { result, files = files.Select(f => f.Name) }).GetAwaiter().GetResult();
        Settle();
    }
}

internal sealed class FakeAgents : IStepSessions
{
    public readonly ConcurrentQueue<FakeAgent> Started = new();
    public Task<IAgentSession> StartAsync(StepSessionRequest request, Action<AgentEvent> onEvent, CancellationToken ct)
    {
        Directory.CreateDirectory(request.SessionDirectory);
        var agent = new FakeAgent(request, request.SessionFile ?? Path.Combine(request.SessionDirectory, Guid.NewGuid().ToString("N") + ".jsonl"), onEvent);
        Started.Enqueue(agent);
        return Task.FromResult<IAgentSession>(agent);
    }
}

internal sealed class Fixture : IAsyncDisposable
{
    public readonly string Base = Directory.CreateTempSubdirectory("tausharp-factory-").FullName;
    public readonly string Work;
    public readonly FakeAgents Agents = new();
    public readonly List<Exception> Errors = [];
    public readonly List<CodeStep> Code = [];
    public Func<int> MaxRunning = () => 3;
    public FactoryEngine Engine = null!;
    public string Root => Path.Combine(Base, "factory");

    public Fixture() => Work = Directory.CreateDirectory(Path.Combine(Base, "work")).FullName;

    public FactoryOptions Options => new()
    {
        Root = Root, Sessions = Agents, Runner = new(), CodeSteps = Code, MaxRunning = MaxRunning, OnError = e => { lock (Errors) Errors.Add(e); },
        Poll = TimeSpan.FromMilliseconds(20), Takeover = TimeSpan.FromMilliseconds(50), RetryDelay = TimeSpan.FromMilliseconds(10),
    };
    public Fixture Open() { Engine = new(Options); Engine.Start(); return this; }
    public FactoryClient Client => Engine.Client;

    public static StepPlan AgentStep(string name, params string[] needs) => new() { Name = name, Task = $"Do {name}", Needs = needs, Retries = 0 };
    public static StepPlan CodeStep(string name, string kind, params string[] needs) => new() { Name = name, Kind = kind, Needs = needs, Retries = 0 };
    public NewJob Job(params StepPlan[] steps) => new() { Plan = new() { Title = "Test", Steps = steps }, Request = "test", Directory = Work, Rights = new() { Model = "p/m", Tools = ["write"] } };
    public Job Submit(params StepPlan[] steps) => Client.Submit(Job(steps));

    public Task<Job> Reaches(long id, JobState state) => Eventually(() => Client.Get(id) is { } j && j.State == state && (j.FinishedAt is not null || !j.Ended) ? j : null, () => $"job {state}; is {JobView.Details(Client.Get(id), [], [])} {string.Join('\n', Errors)}");
    public Task<FakeAgent> Agent(int index) => Eventually(() => Agents.Started.ElementAtOrDefault(index) is { Prompts.IsEmpty: false } a ? a : null, () => $"agent {index}; started: {string.Join(", ", Agents.Started.Select(a => $"{a.Step} ({a.Prompts.Count} prompts)"))}\n{Jobs()}\n{string.Join('\n', Errors)}");

    /// <summary>Says why a test waits in vain. The engine that a test began with may be closed.</summary>
    private string Jobs()
    {
        try
        {
            using var store = new FactoryStore(Root);
            return string.Join('\n', store.Jobs().Select(j => $"{JobView.Details(j, [], store.Events(j.Id))}\n{string.Join('\n', store.Events(j.Id).Select(e => $"{e.At:O} {e.Step} {e.Text}"))}"));
        }
        catch (Exception e) { return e.ToString(); }
    }

    /// <summary>Ends the engine without any of its orderly work, as a crash does.</summary>
    public async Task CrashAsync(long job, string step)
    {
        await Engine.DisposeAsync();
        Sql($"UPDATE steps SET state = 'Running' WHERE job = {job} AND name = '{step}'; UPDATE attempts SET state = 'Running', ended_at = NULL WHERE job = {job} AND step = '{step}' AND number = (SELECT MAX(number) FROM attempts WHERE job = {job} AND step = '{step}')");
    }

    public void Sql(string sql)
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(Root, FactoryStore.FileName)};Pooling=False");
        db.Open();
        using var c = db.CreateCommand();
        c.CommandText = sql;
        c.ExecuteNonQuery();
    }

    public static async Task<T> Eventually<T>(Func<T?> get, Func<string> what) where T : class
    {
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(10); await Task.Delay(10))
            if (get() is { } x) return x;
        throw new TimeoutException($"Never happened: {what()}");
    }

    public async ValueTask DisposeAsync()
    {
        if (Engine is not null) await Engine.DisposeAsync();
        ProjectCatalog.DeleteTree(Base);
    }
}
