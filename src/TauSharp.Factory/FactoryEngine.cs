using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using TauSharp.Projects;

namespace TauSharp.Factory;

/// <param name="Title">For lists of sessions.</param>
public sealed record StepSessionRequest(string Title, string WorkingDirectory, string SessionDirectory, string? SessionFile, JobRights Rights, string SystemPrompt, IReadOnlyList<ProjectTool> Tools);

/// <summary>Starts the agents of jobs.</summary>
public interface IStepSessions
{
    Task<IAgentSession> StartAsync(StepSessionRequest request, Action<AgentEvent> onEvent, CancellationToken ct);
}

/// <param name="Inputs">Copies of the files that the needed steps have delivered.</param>
/// <param name="Output">Every file that is here at the end is delivered.</param>
public sealed record CodeStepContext(Job Job, StepPlan Step, IReadOnlyList<(string Step, string Path)> Inputs, string Output);

/// <summary>A step that runs code of TauSharp instead of an agent.</summary>
/// <param name="Run">Returns a short result. An exception fails the step.</param>
/// <param name="Repeatable">It only reads, or writes its own files, so it may simply run again after an interruption.</param>
public sealed record CodeStep(string Kind, Func<CodeStepContext, CancellationToken, Task<string>> Run, bool Repeatable = true);

public sealed record FactoryOptions
{
    /// <summary>Holds everything of Factory. It is created with the first job.</summary>
    public required string Root { get; init; }
    public required IStepSessions Sessions { get; init; }
    /// <summary>Shared by all that start agents in this process.</summary>
    public required AgentRunner Runner { get; init; }
    public IReadOnlyList<CodeStep> CodeSteps { get; init; } = [];
    public IReadOnlyList<Workflow> Workflows { get; init; } = [];
    /// <summary>How many agents may work on jobs at the same time.</summary>
    public Func<int> MaxRunning { get; init; } = () => 3;
    /// <summary>Gets a provider and a model, and returns why a job without cloud models may not use it, or null.</summary>
    public Func<string, string, string?> RefuseCloud { get; init; } = (_, _) => null;
    public Action<Exception> OnError { get; init; } = _ => { };
    public TimeProvider Time { get; init; } = TimeProvider.System;
    /// <summary>How often the owner looks for what other processes want.</summary>
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(500);
    /// <summary>How often the others try to become the owner.</summary>
    public TimeSpan Takeover { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>The wait before the first repetition of a failed step. It doubles each time.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Runs the jobs of all TauSharp processes of this user, if it gets the lock. The others wait for it, and can do everything
/// else through <see cref="FactoryClient"/>. All states are in the database, so a job goes on with whoever owns it next.
/// </summary>
public sealed class FactoryEngine : IAsyncDisposable
{
    /// <summary>After this many crashes during a step, it may be what makes TauSharp crash.</summary>
    private const int MostCrashes = 3;

    private enum Why { Cancelled, TooLong, OverLimit, Closed }

    /// <summary>A step that runs now in this process.</summary>
    private sealed class Run(Job job, Step step, Attempt attempt, RunningAgent? agent, CancellationToken stop) : IDisposable
    {
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(stop);
        public Job Job => job;
        public Step Step => step;
        public Attempt Attempt => attempt;
        public RunningAgent? Agent => agent;
        public CancellationToken Token => _stop.Token;
        /// <summary>Null when the engine stops.</summary>
        public Why? Reason { get; private set; }
        public Task Task { get; set; } = Task.CompletedTask;
        public void Cancel(Why reason) { Reason ??= reason; _stop.Cancel(); }
        public void Dispose() => _stop.Dispose();
    }

    private readonly FactoryOptions _options;
    private readonly Dictionary<string, CodeStep> _codeSteps;
    private readonly Worktrees _worktrees;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly ConcurrentDictionary<(long Job, string Step), Run> _runs = new();
    private readonly Lock _starting = new();
    private FactoryStore _store = null!;
    private Task? _loop;
    /// <summary>Why the database does not know that a step has ended, for example because the disk is full.</summary>
    private Exception? _unrecorded;

    public FactoryEngine(FactoryOptions options)
    {
        _options = options;
        _codeSteps = options.CodeSteps.ToDictionary(s => s.Kind);
        _worktrees = new(Path.Combine(options.Root, "worktrees"));
        Client = new(options, _codeSteps.Keys, Wake);
    }

    public FactoryClient Client { get; }
    /// <summary>This process runs the jobs.</summary>
    public bool IsOwner { get; private set; }

    /// <summary>Runs jobs from now on, if no other process does. An application calls this once. Calling it again does nothing.</summary>
    public void Start() { lock (_starting) if (!_stop.IsCancellationRequested) _loop ??= Task.Run(LoopAsync); }

    private void Wake() { try { _signal.Release(); } catch (SemaphoreFullException) { /* It is awake already. */ } }

    private async Task LoopAsync()
    {
        Exception? reported = null;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                // Without a job nothing is created, so that people who don't use Factory don't notice it.
                if (FactoryStore.Exists(_options.Root) && ProjectHostLock.TryAcquire(_options.Root) is { } mine)
                    using (mine) await OwnAsync();
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                // The rest of TauSharp works without Factory. The client tells the person who asks for it.
                if (e.Message != reported?.Message) _options.OnError(e);
                reported = e;
            }
            try { await _signal.WaitAsync(_options.Takeover, _stop.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task OwnAsync()
    {
        using var store = _store = new FactoryStore(_options.Root, _options.Time, lockHeld: true);
        store.TakeOver();
        IsOwner = true;
        try
        {
            _unrecorded = null;
            Recover();
            while (true)
            {
                // Taken before the work, so that a change during it is not missed.
                var version = store.DataVersion;
                while (Pump()) { }
                // The database still says that the step runs. Starting anew finds such steps and lets them go on.
                if (Interlocked.Exchange(ref _unrecorded, null) is { } e) throw new FactoryException($"The end of a step could not be saved: {e.Message}", e);
                while (!await _signal.WaitAsync(_options.Poll, _stop.Token) && store.DataVersion == version && !Due()) { }
            }
        }
        finally
        {
            IsOwner = false;
            await StopRunsAsync();
            _options.Runner.StopWaiting(this);
        }
    }

    private async Task StopRunsAsync()
    {
        foreach (var r in _runs.Values) r.Cancel(Why.Closed);
        await Task.WhenAll(_runs.Values.Select(r => r.Task));
    }

    private bool Due() => _store.Jobs(onlyOpen: true).SelectMany(j => j.Steps).Any(s => s.State == StepState.Ready && s.NotBefore is { } t && t <= _options.Time.GetUtcNow());

    // ---- After a crash ----

    private void Recover()
    {
        foreach (var job in _store.Jobs(onlyOpen: true))
            foreach (var step in job.Steps)
            {
                // A question that the agent has stopped for is simply still open.
                var waits = step.State == StepState.NeedsYou && !job.Open.Any(q => q.Step == step.Name && q.Kind == QuestionKind.Prompt);
                if (step.State is not (StepState.Running or StepState.NeedsYou) || waits || step.Last is not { State: AttemptState.Running } attempt) continue;
                _store.End(job.Id, step.Name, attempt.Number, AttemptState.Interrupted, StepState.Ready, error: "TauSharp ended unexpectedly", crashed: true);
                DeleteFolder(_store.ArtifactFolder(job, step.Name, attempt.Number));
                if (step.Crashes + 1 >= MostCrashes)
                    _store.Ask(job.Id, step.Name, QuestionKind.Recover, $"TauSharp ended unexpectedly {step.Crashes + 1} times during this step. Should it go on?", [Prompts.Continue, Prompts.StartOver, Prompts.Stop]);
                else if (!step.Plan.IsAgent && _codeSteps.GetValueOrDefault(step.Plan.Kind) is { Repeatable: false })
                    _store.Ask(job.Id, step.Name, QuestionKind.Recover, "TauSharp ended during this step, and it is not known whether it took effect. Run it again?", [Prompts.StartOver, Prompts.Stop]);
            }
    }

    /// <summary>Why an agent can't go on where it was, or null when it can.</summary>
    private static string? Lost(Step step)
    {
        if (step.StartOver || step.Last is not { } last) return null;
        // The file appears with the first answer. Before that there is nothing to lose.
        if (last.SessionFile is { } file && !File.Exists(file) && step.Attempts.Any(a => a.SessionFile == file && a.Usage is { Total: > 0 })) return "Its conversation is gone";
        return last.Workspace is { } workspace && !Directory.Exists(workspace) ? "Its folder is gone" : null;
    }

    // ---- Scheduling ----

    /// <returns>Whether anything has changed, so that another look is worth it.</returns>
    private bool Pump()
    {
        var again = false;
        while (_store.HandleCommand(Handle)) again = true;
        var waits = false;
        foreach (var job in _store.Jobs(onlyOpen: true))
        {
            foreach (var r in _runs.Values.Where(r => r.Job.Id == job.Id))
                if (job.Steps.First(s => s.Name == r.Step.Name).State == StepState.Cancelled) r.Cancel(Why.Cancelled);
            if (_store.Advance(job)) { again = true; continue; }
            if (job.Ended) continue;
            if (job.OverLimit && job.Steps.Any(s => s is { State: StepState.Ready, Plan.IsAgent: true }))
            {
                if (!job.Open.Any(q => q.Kind == QuestionKind.Limit)) { AskAboutLimit(job); again = true; }
                continue;
            }
            foreach (var step in job.Steps.Where(s => s.State == StepState.Ready))
            {
                // A step that was stopped because this engine ends is ready again, but for the next one.
                if (_stop.IsCancellationRequested) return false;
                if (_runs.ContainsKey((job.Id, step.Name)) || step.NotBefore is { } t && t > _options.Time.GetUtcNow()) continue;
                if (step.Plan.IsAgent && Lost(step) is { } lost)
                {
                    _store.Ask(job.Id, step.Name, QuestionKind.Recover, $"{lost}, so this step can't go on. Should it start over?", [Prompts.StartOver, Prompts.Stop]);
                    again = true;
                    continue;
                }
                RunningAgent? agent = null;
                if (step.Plan.IsAgent)
                {
                    if (_runs.Values.Count(r => r.Agent is not null) >= Math.Max(1, _options.MaxRunning())) continue;
                    agent = _options.Runner.Create(this);
                    if (!agent.TryBegin(Wake)) { waits = true; continue; }
                }
                if (_store.Begin(job.Id, step) is { } attempt) Launch(new(job, step, attempt, agent, _stop.Token));
                else agent?.End();
                again = true;
            }
        }
        if (!waits) _options.Runner.StopWaiting(this);
        return again;
    }

    private void AskAboutLimit(Job job)
    {
        var u = job.Usage;
        var en = System.Globalization.CultureInfo.InvariantCulture;
        var used = u.Cost >= job.Allowed.Cost ? string.Create(en, $"${u.Cost:0.00}") : string.Create(en, $"{u.UnpricedTokens:N0} tokens without a known price");
        var more = u.Cost >= job.Allowed.Cost ? string.Create(en, $"${job.Limits.Cost:0.00}") : string.Create(en, $"{job.Limits.UnpricedTokens:N0} tokens");
        _store.Ask(job.Id, null, QuestionKind.Limit, $"The job has used {used} and has reached its limit. May it use {more} more?", [Prompts.Continue, Prompts.Stop]);
    }

    private void Handle(string kind, long id, string? data)
    {
        switch (kind)
        {
            case FactoryClient.CancelCommand: _store.Cancel(id); break;
            case FactoryClient.RetryCommand: _store.Retry(id, data); break;
            case FactoryClient.AnswerCommand:
                var (question, answer) = Data.Read<FactoryClient.AnswerData>(data!);
                if (_store.Answer(id, question, answer) is { Kind: QuestionKind.Prompt } q && _runs.TryGetValue((id, q.Step!), out var run) && run.Agent?.Session is { } session)
                    _ = session.AnswerAsync(q.RequestId!, "", answer);
                break;
            case FactoryClient.DeleteCommand:
                if (_store.Find(id) is not { Ended: true } job || _runs.Keys.Any(r => r.Job == id)) break;
                _store.Delete(id);
                _ = Task.Run(async () =>
                {
                    await ReleaseAsync(job);
                    foreach (var folder in (string[])["artifacts", "work", "sessions"]) DeleteFolder(Path.Combine(_options.Root, folder, job.Key));
                });
                break;
        }
    }

    private async Task ReleaseAsync(Job job)
    {
        // git keeps a worktree with uncommitted changes, and a branch with commits of its own.
        foreach (var a in job.Steps.SelectMany(s => s.Attempts.Select(a => (s.Name, a.Repository, a.Branch))).Distinct())
            if (a is { Repository: { } repository, Branch: { } branch })
                try { await _worktrees.ReleaseAsync(WorktreeName(branch), repository, branch); }
                catch (Exception e) { _options.OnError(e); }
    }

    private static string WorktreeName(string branch) => branch[(branch.LastIndexOf('/') + 1)..];

    private static void DeleteFolder(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Left over files do no harm. */ }
    }

    // ---- Running a step ----

    private sealed record Outcome(AttemptState State, string? Result = null, string? Error = null, IReadOnlyList<Artifact>? Artifacts = null)
    {
        public static Outcome Fail(string error) => new(AttemptState.Failed, Error: error);
    }

    private void Launch(Run run)
    {
        var key = (run.Job.Id, run.Step.Name);
        _runs[key] = run;
        run.Task = Task.Run(async () =>
        {
            try
            {
                Outcome? outcome;
                try { outcome = run.Agent is { } agent ? await RunAgentAsync(run, agent) : await RunCodeAsync(run); }
                catch (OperationCanceledException) when (run.Token.IsCancellationRequested) { outcome = Stopped(run); }
                catch (Exception e) when (e is not (NoLongerOwnerException or SqliteException)) { outcome = Outcome.Fail(e.Message); }
                finally { if (run.Agent is { } a) await a.CloseAsync(); }
                if (outcome is not null)
                {
                    Finish(run, outcome);
                    try { await TidyAsync(run); }
                    catch (Exception e) { _options.OnError(e); }
                }
            }
            catch (Exception e) { _unrecorded = e; }
            finally
            {
                _runs.TryRemove(key, out _);
                run.Agent?.End();
                run.Dispose();
                Wake();
            }
        });
    }

    private static Outcome Stopped(Run run) => run.Reason switch
    {
        Why.Cancelled => new(AttemptState.Cancelled),
        Why.TooLong => new(AttemptState.TimedOut, Error: $"more than {run.Step.Plan.TimeLimit.TotalMinutes:0.#} minutes"),
        Why.OverLimit => new(AttemptState.Interrupted, Error: "The job has reached its limit"),
        _ => new(AttemptState.Interrupted, Error: "TauSharp was closed"),
    };

    private void Finish(Run run, Outcome o)
    {
        var step = run.Step;
        var failed = o.State is AttemptState.Failed or AttemptState.TimedOut;
        var again = failed && step.Failures < step.Plan.Retries;
        var next = o.State switch
        {
            AttemptState.Succeeded => StepState.Succeeded,
            AttemptState.Cancelled => StepState.Cancelled,
            AttemptState.Interrupted => StepState.Ready,
            _ => again ? StepState.Ready : StepState.Failed,
        };
        DateTimeOffset? before = again ? _options.Time.GetUtcNow() + _options.RetryDelay * Math.Pow(2, step.Failures) : null;
        _store.End(run.Job.Id, step.Name, run.Attempt.Number, o.State, next, o.Result, o.Error, o.Artifacts, failed: failed, notBefore: before);
        // What an unfinished agent has written is needed when it goes on.
        if (run.Agent is null || next == StepState.Succeeded) DeleteFolder(WorkFolder(run));
    }

    /// <summary>A worktree that holds nothing of its own goes. The person hears about one that stays.</summary>
    private async Task TidyAsync(Run run)
    {
        if (_store.Find(run.Job.Id)?.Steps.First(s => s.Name == run.Step.Name) is { State: StepState.Succeeded, Last: { Repository: { } repository, Branch: { } branch } }
            && await _worktrees.ReleaseAsync(WorktreeName(branch), repository, branch) is { } kept) _store.Note(run.Job.Id, run.Step.Name, kept);
    }

    private string WorkFolder(Run run) => Path.Combine(_options.Root, "work", run.Job.Key, run.Step.Name);

    /// <summary>Gives the step its own copies, so that nothing can change what another step has delivered.</summary>
    private List<(string Step, string Path)> PrepareFiles(Run run, out string output)
    {
        output = Path.Combine(WorkFolder(run), "out");
        Directory.CreateDirectory(output);
        var inputs = new List<(string, string)>();
        foreach (var a in Delivered(run))
        {
            var target = Path.Combine(WorkFolder(run), "in", a.Step, a.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(a.Path, target, true);
            if (Hash(target) != a.Hash) throw new FactoryException($"{a.Name} from {a.Step} has changed since it was delivered.");
            inputs.Add((a.Step, target));
        }
        return inputs;
    }

    private IEnumerable<Artifact> Delivered(Run run)
    {
        var job = _store.Find(run.Job.Id)!;
        return _store.Artifacts(job).Where(a => run.Step.Plan.Needs.Contains(a.Step));
    }

    private static string Hash(string file) { using var s = File.OpenRead(file); return Convert.ToHexStringLower(SHA256.HashData(s)); }

    /// <summary>Copies files to where they stay. They count only once the attempt has succeeded.</summary>
    private List<Artifact> Store(Run run, IEnumerable<string> files)
    {
        var folder = _store.ArtifactFolder(run.Job, run.Step.Name, run.Attempt.Number);
        DeleteFolder(folder);
        var all = new List<Artifact>();
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (all.Any(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) throw new ProjectException($"Two files are called {name}.");
            Directory.CreateDirectory(folder);
            var target = Path.Combine(folder, name);
            File.Copy(file, target + ".part", true);
            File.Move(target + ".part", target, true);
            all.Add(new(run.Step.Name, run.Attempt.Number, name, new FileInfo(target).Length, Hash(target), target));
        }
        return all;
    }

    private async Task<Outcome> RunCodeAsync(Run run)
    {
        var code = _codeSteps.GetValueOrDefault(run.Step.Plan.Kind) ?? throw new FactoryException($"This TauSharp does not know the step \"{run.Step.Plan.Kind}\".");
        // What an interrupted attempt has left is incomplete.
        DeleteFolder(WorkFolder(run));
        var inputs = PrepareFiles(run, out var output);
        var work = code.Run(new(run.Job, run.Step.Plan, inputs, output), run.Token);
        string result;
        try { result = await work.WaitAsync(run.Step.Plan.TimeLimit, _options.Time, run.Token); }
        catch (TimeoutException) { run.Cancel(Why.TooLong); throw new OperationCanceledException(run.Token); }
        return new(AttemptState.Succeeded, result, Artifacts: Store(run, Directory.EnumerateFiles(output).Order(StringComparer.Ordinal)));
    }

    /// <returns>Null when the step waits for an answer, and its attempt goes on later.</returns>
    private async Task<Outcome?> RunAgentAsync(Run run, RunningAgent agent)
    {
        var (job, step, attempt) = (run.Job, run.Step, run.Attempt);
        var workspace = new Workspace(attempt.Workspace!, attempt.Branch, attempt.Repository);
        if (attempt.Workspace is null)
        {
            // A step that starts over gets a new worktree, and the old one stays as it is.
            var name = $"factory-{job.Key}-{step.Name}{(attempt.Number > 1 ? $"-{attempt.Number}" : "")}";
            workspace = await _worktrees.PrepareAsync(name, job.Directory, Isolation.Auto, $"tausharp/{name}", step.Plan.StartFrom);
            _store.SetWorkspace(job.Id, step.Name, attempt.Number, workspace);
        }
        var file = attempt.SessionFile is { } f && File.Exists(f) ? f : null;
        if (file is null) DeleteFolder(WorkFolder(run));
        var inputs = PrepareFiles(run, out var output);
        Outcome? delivered = null;
        var asked = false;
        var events = Channel.CreateUnbounded<Func<Task>>();
        AgentEvent? current = null;
        var opened = await agent.OpenAsync(onEvent => _options.Sessions.StartAsync(new($"{job.Title}: {step.Name}", workspace.Directory, Path.Combine(_options.Root, "sessions", job.Key), file, job.Rights,
            Prompts.System(job, step, workspace.Branch is not null),
            StepTools.For(files => { delivered = new(AttemptState.Succeeded, files.Result, Artifacts: Store(run, Resolve(files.Files))); },
                (question, options) => { _store.Ask(job.Id, step.Name, QuestionKind.Ask, question, options); asked = true; Wake(); })), onEvent, run.Token),
            work => events.Writer.TryWrite(work), e => { current = e; return Task.CompletedTask; }, run.Token);
        if (!opened) throw new OperationCanceledException();

        IReadOnlyList<string> Resolve(IReadOnlyList<string> names)
        {
            var paths = names.Select(n => Path.GetFullPath(n, output)).ToList();
            if (paths.FirstOrDefault(p => !Text.IsInside(output, p)) is { } outside) throw new ProjectException($"{outside} is not in {output}. Copy it there first.");
            if (paths.FirstOrDefault(p => !File.Exists(p)) is { } missing) throw new ProjectException($"{missing} does not exist.");
            if (paths.FirstOrDefault(p => !PlanCheck.IsFileName(Path.GetFileName(p))) is { } bad) throw new ProjectException($"\"{Path.GetFileName(bad)}\" can't be used as a file name on every system. Rename it.");
            if (step.Plan.Files.Except(paths.Select(p => Path.GetFileName(p))).ToList() is { Count: > 0 } left) throw new ProjectException($"Required files are missing: {string.Join(", ", left)}.");
            return paths;
        }

        var session = agent.Session!;
        // A session counts from its start, and an attempt only what it has added.
        var before = step.Attempts.Where(a => a.Number < attempt.Number && a.SessionFile == file && file is not null).Select(a => a.Usage).OfType<ThreadUsage>().Aggregate(new ThreadUsage(0, 0, 0, 0, 0, false), Uses.Plus);
        string? activity = "Starting", saved = null;
        ThreadUsage? used = null;
        async Task SaveAsync()
        {
            if (await session.GetStatsAsync(CancellationToken.None) is not { } stats) return;
            var mine = Uses.Minus(stats.Usage, before);
            if (mine == used && activity == saved) return;
            _store.SaveProgress(job.Id, step.Name, attempt.Number, stats.SessionFile, mine, activity);
            (used, saved) = (mine, activity);
        }
        await SaveAsync();

        var answers = _store.Find(job.Id)!.Questions.Where(q => q is { Kind: QuestionKind.Ask, Answer: not null, Delivered: false } && q.Step == step.Name).ToList();
        var last = step.Attempts.LastOrDefault(a => a.Number < attempt.Number);
        List<string> prompt = [];
        if (file is null)
        {
            var results = _store.Find(job.Id)!.Steps.Where(s => step.Plan.Needs.Contains(s.Name) && s.Last?.Result is { Length: > 0 }).Select(s => (s.Name, s.Last!.Result!)).ToList();
            prompt.Add(Prompts.Task(job, step, inputs, results, output));
        }
        else if (answers.Count == 0) prompt.Add(last is { State: AttemptState.Failed or AttemptState.TimedOut } ? Prompts.Failed(last.Error) : Prompts.Interrupted);
        prompt.AddRange(answers.Select(Prompts.Answer));
        await session.PromptAsync(string.Join("\n\n", prompt), run.Token);
        _store.SetDelivered(answers.Select(a => a.Id));

        var reminded = false;
        var left = step.Plan.TimeLimit;
        var checkedAt = _options.Time.GetTimestamp();
        try
        {
            while (true)
            {
                var more = events.Reader.WaitToReadAsync(run.Token).AsTask();
                while (await Task.WhenAny(more, Task.Delay(TimeSpan.FromSeconds(1), run.Token)) != more)
                {
                    run.Token.ThrowIfCancellationRequested();
                    await TickAsync();
                }
                await more;
                while (events.Reader.TryRead(out var work))
                {
                    current = null;
                    await work();
                    switch (current)
                    {
                        case AgentEvent.Activity a: activity = a.Description; break;
                        case AgentEvent.Status s: activity = s.Description; break;
                        case AgentEvent.Asked q:
                            _store.Ask(job.Id, step.Name, QuestionKind.Prompt, q.Title, q.Options, q.RequestId);
                            if (q.Timeout is { } patience)
                                _ = Task.Delay(patience, run.Token).ContinueWith(_ => events.Writer.TryWrite(() => { _store.DropPrompt(job.Id, step.Name, q.RequestId); return Task.CompletedTask; }), TaskContinuationOptions.OnlyOnRanToCompletion);
                            break;
                        case AgentEvent.Exited e: return Outcome.Fail(e.Error);
                        case AgentEvent.Settled s:
                            await SaveAsync();
                            run.Token.ThrowIfCancellationRequested();
                            if (delivered is not null) return delivered;
                            if (asked) return null;
                            if (s.Error is not null) return Outcome.Fail(s.Error);
                            if (reminded) return Outcome.Fail("The agent stopped without delivering a result.");
                            reminded = true;
                            await session.PromptAsync(Prompts.Remind, run.Token);
                            break;
                    }
                }
                await TickAsync();
            }
        }
        catch (OperationCanceledException) when (run.Token.IsCancellationRequested)
        {
            // What was used until now counts, whatever ended it.
            try { await session.AbortAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)); await SaveAsync(); }
            catch (Exception e) when (e is TimeoutException or NoLongerOwnerException) { }
            // The question stays open, and the answer continues the session.
            if (asked && run.Reason is not Why.Cancelled) return null;
            throw;
        }

        async Task TickAsync()
        {
            var now = _options.Time.GetTimestamp();
            var passed = _options.Time.GetElapsedTime(checkedAt, now);
            if (passed < TimeSpan.FromSeconds(1)) return;
            checkedAt = now;
            var job = _store.Find(run.Job.Id)!;
            // Waiting for the person takes no time.
            if (job.Steps.First(s => s.Name == step.Name).State == StepState.Running && (left -= passed) <= TimeSpan.Zero) run.Cancel(Why.TooLong);
            await SaveAsync();
            if (_store.Find(run.Job.Id)!.OverLimit) run.Cancel(Why.OverLimit);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        Task? loop;
        lock (_starting) loop = _loop;
        if (loop is not null) await loop;
        Client.Dispose();
    }
}
