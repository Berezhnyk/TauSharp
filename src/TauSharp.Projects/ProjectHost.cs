using System.Threading.Channels;

namespace TauSharp.Projects;

/// <summary>The conversation that coordinates the project.</summary>
public interface ICoordinatorSink
{
    /// <summary>Adds a message to the conversation. When <paramref name="wake"/> is true, the coordinator takes a turn.</summary>
    Task DeliverAsync(string text, bool wake);
}

public enum NoticeKind { Spoke, NeedsYou, Finished, Failed, Info }

/// <summary>Something the person may want to see now.</summary>
public sealed record HostNotice(int? ThreadId, NoticeKind Kind, string Text);

public sealed record HostOptions
{
    public required IAgentSessionFactory Sessions { get; init; }
    /// <summary>Shared by all that start agents in this process. Null gives this project its own.</summary>
    public AgentRunner? Runner { get; init; }
    public ProjectCatalog? Catalog { get; init; }
    public IPullRequestSource? PullRequests { get; init; }
    public TimeProvider Time { get; init; } = TimeProvider.System;
    public TimeSpan Tick { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan PullRequestInterval { get; init; } = TimeSpan.FromMinutes(2);
    public Action<Exception>? OnError { get; init; }
}

public sealed record NewThread
{
    public required string Title { get; init; }
    public required string Task { get; init; }
    public string? Directory { get; init; }
    public Isolation? Isolation { get; init; }
    public string? Model { get; init; }
    public string? Thinking { get; init; }
    /// <summary>Hold the thread until the person accepts it.</summary>
    public bool Suggest { get; init; }
    /// <summary>The person's own words, copied by the host rather than retold by the coordinator.</summary>
    public IReadOnlyList<string> PersonMessages { get; init; } = [];
    public Author From { get; init; } = Author.Coordinator;
}

/// <summary>
/// Runs a project: starts threads within the limit, passes messages, and tells the coordinator what
/// happened. One process hosts a project at a time. State lives in <see cref="ProjectStore"/>, and all
/// decisions run on one loop, so there is no locking here.
/// </summary>
public sealed class ProjectHost : IAsyncDisposable
{
    private sealed class Live(RunningAgent agent)
    {
        public RunningAgent Agent => agent;
        public IAgentSession? Session => agent.Session;
        public bool Busy => agent.Busy;
        public bool Delivering;
        public bool WakeCoordinator;
        public DateTimeOffset IdleSince;
        public ThreadPulse? Pulse;
        public DateTimeOffset PulseWritten;
    }

    private readonly HostOptions _options;
    private readonly ProjectHostLock _hostLock;
    private readonly Worktrees _worktrees;
    private readonly AgentRunner _runner;
    private readonly Dictionary<int, Live> _live = [];
    private readonly Channel<Func<Task>> _work = Channel.CreateUnbounded<Func<Task>>(new() { SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop, _ticker;
    private ICoordinatorSink? _sink;
    private DateTimeOffset _nextMinute, _nextPullRequests;
    private bool _checkingPullRequests;
    private volatile bool _disposed;
    /// <summary>Work that runs off the loop. Closing the project waits for it, so no child process outlives the host.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Task, bool> _background = new();

    private ProjectHost(ProjectStore store, HostOptions options, ProjectHostLock hostLock)
    {
        (Store, _options, _hostLock) = (store, options, hostLock);
        _worktrees = new(store);
        _runner = options.Runner ?? new();
        _loop = Task.Run(LoopAsync);
        _ticker = Task.Run(TickAsync);
    }

    public ProjectStore Store { get; }
    public ProjectCatalog? Catalog => _options.Catalog;

    /// <summary>Raised after any visible change. Handlers must return quickly.</summary>
    public event Action? Changed;
    public event Action<HostNotice>? Noticed;

    /// <summary>Opens a project for running, or returns null when another process already hosts it.</summary>
    public static async Task<ProjectHost?> OpenAsync(ProjectStore store, HostOptions options)
    {
        if (store.Project.Archived) throw new ProjectException("The project is archived. Unarchive it first.");
        if (ProjectHostLock.TryAcquire(store.Root) is not { } hostLock) return null;
        var host = new ProjectHost(store, options, hostLock);
        await host.On(host.RecoverAsync);
        return host;
    }

    public string? ActivityOf(int threadId) => _activity.GetValueOrDefault(threadId);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> _activity = new();

    // Requests from the coordinator and the person

    public async Task<ProjectThread> StartThreadAsync(NewThread n)
    {
        ProjectThread? created = null;
        await On(() =>
        {
            var project = Store.Project;
            if (project.Paused) throw new ProjectException("The project is paused. The person can resume it with /project resume.");
            if (string.IsNullOrWhiteSpace(n.Task)) throw new ProjectException("A thread needs a task.");
            var directory = Path.GetFullPath(n.Directory ?? project.Directories.FirstOrDefault()
                ?? throw new ProjectException("The project has no directory, so name one for this thread."));
            if (!Directory.Exists(directory)) throw new ProjectException($"The directory {directory} does not exist.");
            if (!project.Directories.Any(d => Text.IsInside(d, directory)))
                throw new ProjectException($"{directory} is outside the project. The person can add it with /project add-dir.");
            var suggest = n.From == Author.Coordinator && (n.Suggest || project.Settings.ProposeFirst);
            var text = n.From == Author.Person ? n.Task : Prompts.Task(n.Task, n.PersonMessages);
            created = Store.CreateThread(id => new ProjectThread
            {
                Id = id,
                Title = Text.OneLine(n.Title, 60) is { Length: > 0 } title ? title : $"Thread {id}",
                Task = n.Task,
                State = suggest ? ThreadState.Suggested : ThreadState.Queued,
                Directory = directory,
                Isolation = n.Isolation ?? project.Settings.Isolation,
                Model = n.Model ?? project.Settings.ThreadModel,
                Thinking = n.Thinking ?? project.Settings.ThreadThinking,
                Pending = [NewMessage(n.From, null, text)],
            });
            Store.AppendTranscript(created.Id, n.From, null, text);
            Pump();
            return Task.CompletedTask;
        });
        return Store.GetThread(created!.Id);
    }

    public Task AcceptSuggestionAsync(int id) => On(() =>
    {
        Store.UpdateThread(id, t => t.State == ThreadState.Suggested ? t with { State = ThreadState.Queued }
            : throw new ProjectException($"{t.Label} is not a suggestion."));
        Pump();
        return Task.CompletedTask;
    });

    /// <summary>Sends a message to a thread, starting or reopening it when needed.</summary>
    public Task MessageThreadAsync(int id, Author from, string text, string? fromName = null, IReadOnlyList<string>? personMessages = null) => On(() =>
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ProjectException("The message is empty.");
        var target = Store.GetThread(id);
        if (target.State == ThreadState.Suggested && from != Author.Person)
            throw new ProjectException($"{target.Label} is a suggestion. It starts when the person accepts it.");
        if (personMessages is { Count: > 0 }) text = Prompts.WithPersonMessages(text, personMessages);
        Queue(id, from, fromName, text, clearQuestions: from == Author.Person || personMessages is { Count: > 0 });
        Pump();
        return Task.CompletedTask;
    });

    /// <summary>Answers a decision. Only the person's own commands may call this.</summary>
    public Task AnswerAsync(int id, string? decisionId, string answer) => On(async () =>
    {
        var thread = Store.GetThread(id);
        var decision = decisionId is null ? thread.Decisions.FirstOrDefault() : thread.Decisions.FirstOrDefault(d => d.Id == decisionId);
        if (decision is null) throw new ProjectException($"{thread.Label} is not waiting for an answer.");
        if (int.TryParse(answer.Trim(), out var n) && n >= 1 && n <= decision.Options.Count) answer = decision.Options[n - 1];
        if (decision.Kind == DecisionKind.Prompt)
        {
            if (decision.Options.Count > 0)
                answer = decision.Options.FirstOrDefault(o => o.Equals(answer.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? throw new ProjectException($"Answer with one of: {string.Join(", ", decision.Options)}.");
            if (_live.GetValueOrDefault(id)?.Session is { } session) await session.AnswerAsync(decision.Id, decision.Method!, answer);
            RemoveDecision(id, decision.Id);
            return;
        }
        RemoveDecision(id, decision.Id);
        Queue(id, Author.Person, null, $"Answer to your question \"{decision.Question}\":\n{answer}", clearQuestions: false);
        Pump();
    });

    public Task StopThreadAsync(int id) => On(async () =>
    {
        var thread = Store.GetThread(id);
        Store.UpdateThread(id, t => t with { Pending = [] });
        if (_live.TryGetValue(id, out var live) && live is { Busy: true, Session: { } session })
        {
            DismissPrompts(id, live);
            await session.AbortAsync();
        }
        else if (thread.State is ThreadState.Queued or ThreadState.Suggested or ThreadState.Interrupted)
            Store.UpdateThread(id, t => t with { State = ThreadState.Idle });
        Changed?.Invoke();
    });

    /// <summary>Continues a thread that was interrupted, failed or stopped.</summary>
    public Task ContinueThreadAsync(int id) => On(() =>
    {
        Store.UpdateThread(id, t => t.Crashes == 0 ? t : t with { Crashes = 0 });
        Resume(id);
        Pump();
        return Task.CompletedTask;
    });

    /// <summary>Marks a thread as done. Returns a note about work that was kept, if any.</summary>
    public async Task<string?> ResolveThreadAsync(int id)
    {
        string? note = null;
        await On(async () =>
        {
            var thread = Store.GetThread(id);
            if (_live.GetValueOrDefault(id) is { Busy: true } or { Delivering: true })
                throw new ProjectException($"{thread.Label} is working. Stop it first.");
            await CloseAsync(id);
            note = await _worktrees.ReleaseAsync(thread);
            Store.UpdateThread(id, t => t with { State = ThreadState.Resolved, Pending = [], Decisions = [] });
            Changed?.Invoke();
        });
        return note;
    }

    public Task ReopenThreadAsync(int id) => On(() =>
    {
        Store.UpdateThread(id, t => t.State == ThreadState.Resolved ? t with { State = ThreadState.Idle } : t);
        Changed?.Invoke();
        return Task.CompletedTask;
    });

    public Task RenameThreadAsync(int id, string title) => On(() =>
    {
        title = Text.OneLine(title, 60);
        if (title.Length == 0) throw new ProjectException("The title is empty.");
        Store.UpdateThread(id, t => t with { Title = title });
        Changed?.Invoke();
        return Task.CompletedTask;
    });

    /// <summary>Stops every thread and blocks new work until the project is resumed.</summary>
    public Task PauseAsync() => On(async () =>
    {
        Store.UpdateProject(p => p with { Paused = true });
        foreach (var (id, live) in _live)
            if (live is { Busy: true, Session: { } session })
            {
                DismissPrompts(id, live);
                try { await session.AbortAsync(); } catch (ProjectException) { }
            }
        Changed?.Invoke();
    });

    public Task ResumeAsync() => On(() =>
    {
        Store.UpdateProject(p => p with { Paused = false });
        Pump();
        return Task.CompletedTask;
    });

    /// <summary>Applies new settings to waiting threads.</summary>
    public Task SettingsChangedAsync() => On(() => { Pump(); return Task.CompletedTask; });

    /// <summary>Connects the coordinating conversation. Messages that arrived in between are delivered then.</summary>
    public IDisposable Attach(ICoordinatorSink sink)
    {
        _sink = sink;
        return new Detacher(() => { if (ReferenceEquals(_sink, sink)) _sink = null; });
    }

    private sealed class Detacher(Action action) : IDisposable { public void Dispose() => action(); }

    // The loop

    private async Task On(Func<Task> action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_work.Writer.TryWrite(async () =>
            {
                try { await action(); done.SetResult(); }
                catch (Exception e) { done.SetException(e); }
            }))
            throw new ProjectException("The project is closed.");
        await done.Task;
    }

    private void Post(Func<Task> action) => _work.Writer.TryWrite(action);

    private async Task LoopAsync()
    {
        await foreach (var action in _work.Reader.ReadAllAsync())
        {
            try { await action(); }
            catch (Exception e) { _options.OnError?.Invoke(e); }
        }
    }

    private async Task TickAsync()
    {
        using var timer = new PeriodicTimer(_options.Tick);
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                // Waits for each tick, so a slow step doesn't pile them up.
                try { await On(OnTickAsync); }
                catch (Exception e) when (e is not OperationCanceledException) { if (!_disposed) _options.OnError?.Invoke(e); }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task OnTickAsync()
    {
        DrainEvents();
        await FlushInboxAsync();
        var now = _options.Time.GetUtcNow();
        if (now >= _nextMinute)
        {
            _nextMinute = now.AddSeconds(15);
            RunSchedules(now);
            await CloseIdleAsync(now);
        }
        if (_options.PullRequests is not null && now >= _nextPullRequests && !_checkingPullRequests)
        {
            _nextPullRequests = now + _options.PullRequestInterval;
            CheckPullRequests();
        }
    }

    /// <summary>After this many crashes in a row, a thread may be what makes TauSharp crash, so the person decides.</summary>
    private const int MostCrashes = 3;

    private Task RecoverAsync()
    {
        var resume = Store.Project.Settings.ResumeInterrupted;
        foreach (var t in Store.ListThreads())
        {
            Store.WritePulse(t.Id, null);
            // An orderly stop has marked its threads already.
            var crashed = t.State is ThreadState.Working || (t.State == ThreadState.WaitingOnYou && t.Decisions.Any(d => d.Kind == DecisionKind.Prompt));
            if (!crashed && !(resume && t.State == ThreadState.Interrupted)) continue;
            var now = crashed ? Store.UpdateThread(t.Id, x => x with { State = ThreadState.Interrupted, Crashes = x.Crashes + 1, Decisions = [.. x.Decisions.Where(d => d.Kind == DecisionKind.Question)] }) : t;
            var obstacle = resume ? WhyNotResume(now) : null;
            if (resume && obstacle is null) Resume(t.Id);
            else if (crashed) Tell("thread_interrupted", now, $"The harness closed while this thread was working. {(obstacle is null ? "" : obstacle + " ")}It continues when it gets a message.", wake: false);
        }
        DrainEvents();
        Pump();
        return Task.CompletedTask;
    }

    private static bool LostConversation(ProjectThread t) => t.SessionFile is { } file && !File.Exists(file);
    /// <summary>The session file appears with the first answer, so before that a thread has nothing to lose but its messages.</summary>
    private static bool NeverAnswered(ProjectThread t) => t.Usage is not { Total: > 0 };

    private void Resume(int id)
    {
        var t = Store.GetThread(id);
        if (LostConversation(t) && NeverAnswered(t))
        {
            // The agent starts from nothing, so it needs what it was told before.
            var again = Store.ReadTranscript(id)
                .Where(m => m is not { From: Author.Thread, FromName: null } && m.Text != Prompts.Continue && t.Pending.All(p => p.Text != m.Text))
                .Select(m => NewMessage(m.From, m.FromName, m.Text));
            Store.UpdateThread(id, x => x with { Pending = [.. again, .. x.Pending] });
        }
        Queue(id, Author.System, null, Prompts.Continue, clearQuestions: false);
    }

    /// <summary>Why a thread should not go on by itself, or null when it can.</summary>
    private static string? WhyNotResume(ProjectThread t) =>
        t.Crashes >= MostCrashes ? $"That happened {t.Crashes} times in a row, so it does not continue by itself."
        : LostConversation(t) && !NeverAnswered(t) ? "Its conversation is gone, so it does not continue by itself."
        : t.Workspace is { } workspace && !Directory.Exists(workspace) ? "Its working folder is gone, so it does not continue by itself."
        : null;

    // Scheduling

    private int Running => _live.Values.Count(l => l.Busy);

    private void Pump()
    {
        var project = Store.Project;
        var waits = false;
        if (!project.Paused && !_disposed)
        {
            var ready = Store.ListThreads()
                .Where(t => t.Pending.Count > 0 && t.State is not (ThreadState.Suggested or ThreadState.Resolved or ThreadState.Failed or ThreadState.Interrupted))
                .OrderBy(t => t.Pending[0].At).ThenBy(t => t.Id);
            foreach (var t in ready)
            {
                if (!_live.TryGetValue(t.Id, out var live)) _live[t.Id] = live = new(_runner.Create(this));
                if (live.Delivering) continue;
                if (!live.Busy)
                {
                    var allowed = Running < Math.Max(1, project.Settings.MaxRunningThreads);
                    // The project has room, but the limit for the whole process may not.
                    if (!allowed || !live.Agent.TryBegin(Wake))
                    {
                        waits |= allowed;
                        if (t.State != ThreadState.Queued) Store.UpdateThread(t.Id, x => x with { State = ThreadState.Queued });
                        continue;
                    }
                    live.WakeCoordinator = false;
                    Store.UpdateThread(t.Id, x => x with { State = ThreadState.Working, Report = null, Error = null, Stopped = false });
                    SetPulse(t.Id, live, live.Session is null ? "Starting" : WaitingForModel);
                }
                if (t.Pending.Any(p => p.From != Author.Person)) live.WakeCoordinator = true;
                live.Delivering = true;
                Track(DeliverAsync(t.Id, live));
            }
        }
        if (!waits) _runner.StopWaiting(this);
        Changed?.Invoke();
    }

    /// <summary>It is this project's turn to start an agent.</summary>
    private void Wake() => Post(() => { Pump(); return Task.CompletedTask; });

    private void Track(Task task)
    {
        _background[task] = true;
        _ = task.ContinueWith(t => _background.TryRemove(t, out _), TaskScheduler.Default);
    }

    /// <summary>Runs off the loop, because starting an agent or adding a worktree can take a while.</summary>
    private async Task DeliverAsync(int id, Live live)
    {
        List<string> sent = [];
        string? error = null;
        try
        {
            if (live.Session is null)
            {
                var workspace = await _worktrees.PrepareAsync(Store, Store.GetThread(id));
                var t = Store.UpdateThread(id, x => x with { Workspace = workspace.Directory, Branch = workspace.Branch, Repository = workspace.Repository });
                _stop.Token.ThrowIfCancellationRequested();
                var opened = await live.Agent.OpenAsync(_options.Sessions, new AgentSessionRequest
                {
                    ProjectRoot = Store.Root,
                    ThreadId = id,
                    Title = t.Title,
                    WorkingDirectory = workspace.Directory,
                    SessionDirectory = Path.Combine(Store.ThreadDirectory(id), "session"),
                    SessionFile = t.SessionFile,
                    Model = t.Model,
                    Thinking = t.Thinking,
                    SystemPrompt = Prompts.Thread(Store, t),
                }, Post, e => OnAgentEventAsync(id, live, e), _stop.Token);
                if (!opened) return;
                // Known from the start, so that the conversation of a working thread can be found.
                await SaveStatsAsync(id, live);
            }
            var pending = Store.GetThread(id).Pending;
            if (pending.Count > 0)
            {
                await live.Session!.PromptAsync(string.Join("\n\n", pending.Select(Prompts.Message)), _stop.Token);
                sent = [.. pending.Select(p => p.Id)];
            }
        }
        catch (OperationCanceledException) when (_disposed) { return; }
        catch (Exception e) { error = e is ProjectException ? e.Message : $"{e.GetType().Name}: {e.Message}"; }

        Post(async () =>
        {
            live.Delivering = false;
            if (Store.TryGetThread(id) is null) return;
            Store.UpdateThread(id, t => t with { Pending = [.. t.Pending.Where(p => !sent.Contains(p.Id))] });
            // When the process died, its exit event may have reported the failure already.
            if (error is not null) { if (live.Busy) await FailAsync(id, live, error); }
            // Everything was withdrawn before it was sent, for example by a stop during startup.
            else if (sent.Count == 0) Finish(id, live, new AgentEvent.Settled(null, true, null));
            else if (Store.Project.Paused && live.Session is { } s) await s.AbortAsync();
            Pump();
        });
    }

    private async Task OnAgentEventAsync(int id, Live live, AgentEvent e)
    {
        if (_disposed || Store.TryGetThread(id) is not { } thread) return;
        switch (e)
        {
            case AgentEvent.Started:
                live.Agent.Begin();
                if (thread.State != ThreadState.Working) Store.UpdateThread(id, t => t with { State = ThreadState.Working });
                SetPulse(id, live, WaitingForModel);
                break;

            case AgentEvent.Activity a:
                _activity[id] = a.Description;
                SetPulse(id, live, a.Tool is null ? a.Description : a.Detail ?? "", a.Tool);
                Store.AppendActivity(id, ActivityKind.Tool, a.Tool is null ? a.Description : a.Detail ?? "", a.Tool);
                break;

            case AgentEvent.Status s:
                _activity[id] = s.Description;
                SetPulse(id, live, s.Description);
                break;

            case AgentEvent.Said s: Store.AppendActivity(id, ActivityKind.Text, s.Text); break;
            case AgentEvent.Problem p: Store.AppendActivity(id, ActivityKind.Problem, p.Text); break;

            case AgentEvent.Progress:
                // Comes many times a second, so nothing else is told and the file is written now and then.
                if (live.Pulse is { } pulse)
                {
                    var now = _options.Time.GetUtcNow();
                    live.Pulse = pulse with { LastAt = now };
                    if (now - live.PulseWritten >= TimeSpan.FromSeconds(2)) WritePulse(id, live);
                }
                return;

            case AgentEvent.Asked q:
                Store.UpdateThread(id, t => t with
                {
                    State = ThreadState.WaitingOnYou,
                    Decisions = [.. t.Decisions, new Decision { Id = q.RequestId, Kind = DecisionKind.Prompt, Method = q.Method, Question = q.Title, Options = [.. q.Options], At = _options.Time.GetUtcNow() }],
                });
                Noticed?.Invoke(new(id, NoticeKind.NeedsYou, $"{thread.Label} asks: {q.Title}"));
                if (q.Timeout is { } timeout) _ = ExpireAsync(id, q.RequestId, timeout);
                break;

            case AgentEvent.Settled s:
                await SaveStatsAsync(id, live);
                // The report a thread filed during the run is in the log before the run ends.
                DrainEvents();
                Finish(id, live, s);
                Pump();
                break;

            case AgentEvent.Exited x:
                if (live.Busy) await FailAsync(id, live, x.Error);
                else await CloseAsync(id);
                Pump();
                break;
        }
        Changed?.Invoke();
    }

    private async Task ExpireAsync(int id, string decisionId, TimeSpan after)
    {
        try { await Task.Delay(after, _stop.Token); } catch (OperationCanceledException) { return; }
        Post(() => { RemoveDecision(id, decisionId); return Task.CompletedTask; });
    }

    private const string WaitingForModel = "Waiting for the model";

    private void SetPulse(int id, Live live, string text, string? tool = null)
    {
        // A last event can arrive after the run has ended.
        if (!live.Busy) return;
        var now = _options.Time.GetUtcNow();
        live.Pulse = new(live.Pulse?.RunAt ?? now, now, now, text, tool);
        WritePulse(id, live);
    }

    private void WritePulse(int id, Live live)
    {
        live.PulseWritten = _options.Time.GetUtcNow();
        // It only informs, so a file that is locked for a moment must not end the run.
        try { Store.WritePulse(id, live.Pulse); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void Finish(int id, Live live, AgentEvent.Settled s)
    {
        live.Agent.End();
        live.Pulse = null;
        WritePulse(id, live);
        live.IdleSince = _options.Time.GetUtcNow();
        _activity.TryRemove(id, out _);
        var t = Store.UpdateThread(id, t =>
        {
            var decisions = t.Decisions.Where(d => d.Kind == DecisionKind.Question).ToList();
            return t with
            {
                Decisions = decisions,
                LastText = s.Text ?? t.LastText,
                Error = s.Error,
                Stopped = s.Aborted,
                Crashes = 0,
                PullRequest = t.Report?.PullRequest is { } url && url != t.PullRequest?.Url ? new(url, null, null, []) : t.PullRequest,
                State = s.Error is not null ? ThreadState.Failed
                    : decisions.Count > 0 ? ThreadState.WaitingOnYou
                    : s.Aborted ? ThreadState.Idle
                    : t.Report?.State switch
                    {
                        "needs_you" => ThreadState.WaitingOnYou,
                        "ready_for_review" => ThreadState.ReadyForReview,
                        _ => ThreadState.Idle,
                    },
            };
        });
        if (s.Text is not null) Store.AppendTranscript(id, Author.Thread, null, s.Text);
        if (s.Aborted) { Tell("thread_stopped", t, "The thread was stopped.", wake: false); return; }
        if (s.Error is not null)
        {
            Tell("thread_failed", t, s.Error, live.WakeCoordinator);
            Noticed?.Invoke(new(id, NoticeKind.Failed, $"{t.Label} failed: {Text.OneLine(s.Error, 200)}"));
            return;
        }
        var kind = t.State switch { ThreadState.WaitingOnYou => "thread_needs_person", ThreadState.ReadyForReview => "thread_ready_for_review", _ => "thread_finished" };
        Tell(kind, t, Prompts.ReportText(t, s.Text), live.WakeCoordinator);
        if (s.Text is not null) Noticed?.Invoke(new(id, NoticeKind.Spoke, s.Text));
        Noticed?.Invoke(new(id, t.State == ThreadState.WaitingOnYou ? NoticeKind.NeedsYou : NoticeKind.Finished,
            t.Decisions is [var d, ..] ? $"{t.Label} asks: {d.Question}" : $"{t.Label}: {Text.OneLine(t.Report?.Summary ?? s.Text ?? "finished", 200)}"));
    }

    private async Task FailAsync(int id, Live live, string error)
    {
        await CloseAsync(id);
        Finish(id, live, new AgentEvent.Settled(null, false, error));
    }

    private async Task SaveStatsAsync(int id, Live live)
    {
        if (live.Session is not { } session) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (await session.GetStatsAsync(timeout.Token) is { } stats)
                Store.UpdateThread(id, t => t with { Usage = stats.Usage, SessionFile = stats.SessionFile ?? t.SessionFile });
        }
        catch (Exception e) when (e is ProjectException or OperationCanceledException) { }
    }

    private async Task CloseAsync(int id)
    {
        if (_live.TryGetValue(id, out var live)) await live.Agent.CloseAsync();
    }

    private async Task CloseIdleAsync(DateTimeOffset now)
    {
        var settings = Store.Project.Settings;
        foreach (var (id, live) in _live.ToList())
            if (live is { Busy: false, Delivering: false, Session: not null } && now - live.IdleSince > TimeSpan.FromMinutes(settings.IdleProcessMinutes))
                await CloseAsync(id);
        if (settings.ResolveIdleAfterDays > 0)
            foreach (var t in Store.ListThreads().Where(t => t.State == ThreadState.Idle && t.Pending.Count == 0 && now - t.UpdatedAt > TimeSpan.FromDays(settings.ResolveIdleAfterDays)))
            {
                await CloseAsync(t.Id);
                await _worktrees.ReleaseAsync(t);
                Store.UpdateThread(t.Id, x => x with { State = ThreadState.Resolved });
            }
    }

    // Messages

    private PendingMessage NewMessage(Author from, string? name, string text, string? replyTo = null) =>
        new(Guid.NewGuid().ToString("N")[..12], from, name, text, _options.Time.GetUtcNow(), replyTo);

    private void Queue(int id, Author from, string? name, string text, bool clearQuestions, string? replyTo = null)
    {
        Store.UpdateThread(id, t => t with
        {
            Pending = [.. t.Pending, NewMessage(from, name, text, replyTo)],
            Decisions = clearQuestions ? [.. t.Decisions.Where(d => d.Kind == DecisionKind.Prompt)] : t.Decisions,
            State = _live.GetValueOrDefault(id) is { Busy: true } ? t.State : ThreadState.Queued,
        });
        Store.AppendTranscript(id, from, name, text);
    }

    private void RemoveDecision(int id, string decisionId)
    {
        if (Store.TryGetThread(id) is not { } thread || thread.Decisions.All(d => d.Id != decisionId)) return;
        var busy = _live.GetValueOrDefault(id) is { Busy: true };
        Store.UpdateThread(id, t =>
        {
            var rest = t.Decisions.Where(d => d.Id != decisionId).ToList();
            return t with { Decisions = rest, State = busy && !rest.Any(d => d.Kind == DecisionKind.Prompt) ? ThreadState.Working : t.State };
        });
        Changed?.Invoke();
    }

    private void DismissPrompts(int id, Live live)
    {
        foreach (var d in Store.GetThread(id).Decisions.Where(d => d.Kind == DecisionKind.Prompt))
        {
            _ = live.Session?.AnswerAsync(d.Id, d.Method!, null);
            RemoveDecision(id, d.Id);
        }
    }

    private void DrainEvents()
    {
        foreach (var (e, next) in Store.ReadEvents())
        {
            try { Handle(e); }
            catch (ProjectException x) { _options.OnError?.Invoke(x); }
            Store.AdvanceEvents(next);
        }
    }

    private void Handle(ProjectEvent e)
    {
        var from = e.Thread is { } id ? Store.TryGetThread(id) : null;
        switch (e.Type)
        {
            case EventTypes.Report when from is not null:
                if (e.Report is { State: "progress" }) Tell("thread_progress", from, e.Report.Summary, wake: false);
                Changed?.Invoke();
                break;
            case EventTypes.Asked:
                Changed?.Invoke();
                break;
            case EventTypes.ToCoordinator when from is not null:
                Tell("thread_message", from, e.Text ?? "", wake: true);
                break;
            case EventTypes.ToThread when from is not null && e.ToThread is { } to && Store.TryGetThread(to) is { State: not ThreadState.Suggested }:
                Queue(to, Author.Thread, from.Label, e.Text ?? "", clearQuestions: false);
                Pump();
                break;
            case EventTypes.FromOutside when Store.Project.Settings.AllowProjectMessages:
                Store.UpdateProject(p => p.With(p.Contacts.Received(e.From, e.Hops)));
                if (e.ToThread is { } target && Store.TryGetThread(target) is { State: not ThreadState.Suggested })
                {
                    Queue(target, Author.Outside, e.FromName, e.Text ?? "", clearQuestions: false, replyTo: e.From);
                    Pump();
                }
                else Store.AddToInbox(new(Text.Envelope("project_event", e.Text ?? "", ("type", "outside_message"), ("from", e.FromName), ("reply_to", e.From)), true));
                break;
        }
    }

    private void Tell(string type, ProjectThread t, string text, bool wake) =>
        Store.AddToInbox(new(Text.Envelope("project_event", text, ("type", type), ("thread", t.Id.ToString()), ("title", t.Title)), wake));

    private async Task FlushInboxAsync()
    {
        if (_sink is not { } sink || Store.Project.Paused) return;
        var items = Store.ReadInbox();
        if (items.Count == 0) return;
        // Everything that arrived since the last tick goes into one turn.
        await sink.DeliverAsync(string.Join("\n\n", items.Select(i => i.Text)), items.Any(i => i.Wake));
        Store.RemoveFromInbox(items.Count);
    }

    // Schedules and pull requests

    private void RunSchedules(DateTimeOffset now)
    {
        var project = Store.Project;
        if (project.Paused) return;
        foreach (var s in Store.Schedules.Where(s => s.Enabled))
        {
            if (CronExpression.Parse(s.Cron).Next(s.LastRun, _options.Time.LocalTimeZone) is not { } due || due > now) continue;
            // Runs missed while the harness was closed count as one.
            Store.UpdateSchedule(s.Id, x => x with { LastRun = now });
            if (Store.ListThreads().Any(t => t.ScheduleId == s.Id && t.State is ThreadState.Queued or ThreadState.Working)) continue;
            if (project.Directories.FirstOrDefault() is not { } directory) continue;
            var text = Prompts.Scheduled(s);
            var thread = Store.CreateThread(id => new ProjectThread
            {
                Id = id, Title = s.Title, Task = s.Task, State = ThreadState.Queued, Directory = directory, ScheduleId = s.Id,
                Isolation = project.Settings.Isolation, Model = project.Settings.ThreadModel, Thinking = project.Settings.ThreadThinking,
                Pending = [NewMessage(Author.System, null, text)],
            });
            Store.AppendTranscript(thread.Id, Author.System, null, text);
        }
        Pump();
    }

    private void CheckPullRequests()
    {
        var project = Store.Project;
        if (project.Paused || !project.Settings.WatchPullRequests) return;
        var watched = Store.ListThreads().Where(t => t.PullRequest is not null && t.State is not (ThreadState.Resolved or ThreadState.Suggested)).ToList();
        if (watched.Count == 0) return;
        _checkingPullRequests = true;
        Track(Task.Run(async () =>
        {
            foreach (var t in watched)
            {
                PullRequestStatus? status = null;
                try { status = await _options.PullRequests!.GetAsync(t.PullRequest!.Url, _stop.Token); }
                catch (OperationCanceledException) when (_disposed) { return; }
                catch (Exception e) { _options.OnError?.Invoke(e); }
                if (status is not null) Post(() => OnPullRequestAsync(t.Id, t.PullRequest!.Url, status));
            }
            Post(() => { _checkingPullRequests = false; return Task.CompletedTask; });
        }));
    }

    private Task OnPullRequestAsync(int id, string url, PullRequestStatus now)
    {
        if (Store.TryGetThread(id) is not { PullRequest: { } watch } t || watch.Url != url) return Task.CompletedTask;
        var first = watch.LastState is null;
        var fresh = now.Comments.Where(c => c.Trusted && !watch.SeenComments.Contains(c.Id)).ToList();
        var updated = new PullRequestWatch(url, now.State, now.Checks, [.. now.Comments.Select(c => c.Id)]);
        if (now.State is "MERGED" or "CLOSED")
        {
            if (watch.LastState != now.State)
            {
                Tell(now.State == "MERGED" ? "pull_request_merged" : "pull_request_closed", t, url, wake: true);
                Noticed?.Invoke(new(id, NoticeKind.Info, $"{t.Label}: pull request {now.State.ToLowerInvariant()}"));
            }
            Store.UpdateThread(id, x => x with { PullRequest = updated, State = x.State == ThreadState.ReadyForReview ? ThreadState.Idle : x.State });
            Changed?.Invoke();
            return Task.CompletedTask;
        }
        if (updated.LastState != watch.LastState || updated.LastChecks != watch.LastChecks || !updated.SeenComments.SequenceEqual(watch.SeenComments))
            Store.UpdateThread(id, x => x with { PullRequest = updated });
        var failed = now.Checks == "failed" && watch.LastChecks != "failed";
        // Comments that were there when the watch began are part of what the thread already saw.
        if (first) fresh = [];
        if (!failed && fresh.Count == 0) return Task.CompletedTask;
        Queue(id, Author.System, null, Prompts.PullRequest(url, failed ? now.FailedChecks : [], fresh), clearQuestions: false);
        Pump();
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _stop.CancelAsync();
        await _ticker;
        _work.Writer.Complete();
        await _loop;
        // Nothing starts new work once the loop has ended.
        await Task.WhenAll(_background.Keys);
        foreach (var (id, live) in _live)
            if (live.Busy && Store.TryGetThread(id) is not null)
                Store.UpdateThread(id, t => t with { State = ThreadState.Interrupted, Decisions = [.. t.Decisions.Where(d => d.Kind == DecisionKind.Question)] });
        try { await Task.WhenAll(_live.Values.Select(l => l.Agent.CloseAsync())); }
        finally
        {
            // Others in this process may be waiting for these places.
            _runner.StopWaiting(this);
            foreach (var live in _live.Values) live.Agent.End();
            _hostLock.Dispose();
        }
    }
}
