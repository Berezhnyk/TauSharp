namespace TauSharp.Factory;

/// <param name="Arguments">What was typed after the name of the workflow.</param>
public sealed record WorkflowRequest(string Directory, string Arguments);

/// <summary>A plan that is written in code.</summary>
/// <param name="Usage">Such as "release-write-up &lt;version&gt;".</param>
public sealed record Workflow(string Name, string Usage, string Description, Func<WorkflowRequest, CancellationToken, Task<JobPlan>> Plan);

/// <summary>What every TauSharp process can do with jobs, whichever one runs them.</summary>
public sealed class FactoryClient : IDisposable
{
    internal const string CancelCommand = "cancel", RetryCommand = "retry", AnswerCommand = "answer", DeleteCommand = "delete";
    internal sealed record AnswerData(long Question, string Answer);

    private readonly FactoryOptions _options;
    private readonly IReadOnlyCollection<string> _codeSteps;
    private readonly Action _wake;
    private readonly Lock _lock = new();
    private FactoryStore? _store;

    internal FactoryClient(FactoryOptions options, IReadOnlyCollection<string> codeSteps, Action wake) => (_options, _codeSteps, _wake) = (options, codeSteps, wake);

    public IReadOnlyList<Workflow> Workflows => _options.Workflows;

    /// <summary>Opened when it is needed, so a broken database concerns only those who use Factory.</summary>
    private FactoryStore Store { get { lock (_lock) return _store ??= new(_options.Root, _options.Time); } }
    private bool Any { get { lock (_lock) return _store is not null || FactoryStore.Exists(_options.Root); } }

    private T Use<T>(Func<FactoryStore, T> work)
    {
        try { return work(Store); }
        catch (Microsoft.Data.Sqlite.SqliteException e) { throw new FactoryException($"The jobs can't be read or changed: {e.Message}", e); }
    }

    /// <summary>Checks a job and adds it. It runs as soon as a process owns the jobs.</summary>
    /// <exception cref="FactoryException">Something is wrong with the plan, or the database can't be used.</exception>
    public Job Submit(NewJob job)
    {
        PlanCheck.Check(job.Plan, _codeSteps);
        if (!Directory.Exists(job.Directory)) throw new FactoryException($"The folder {job.Directory} does not exist.");
        if (job.Plan.Steps.Any(s => s.IsAgent))
        {
            if (job.Rights.Model is not { } model || model.IndexOf('/') is not (> 0 and var slash)) throw new FactoryException("Choose a model first, for example with /model.");
            if (job.Rights.NoCloudModels && _options.RefuseCloud(model[..slash], model[(slash + 1)..]) is { } reason) throw new FactoryException(reason);
            if (!job.Rights.Tools.Contains("write") && !job.Rights.Tools.Contains("bash")) throw new FactoryException("This conversation may not write files, so a job from here could not deliver any.");
        }
        var added = Use(s => s.Find(s.Add(job))!);
        _wake();
        return added;
    }

    public IReadOnlyList<Job> Jobs(bool onlyOpen = false, string? conversation = null) => Any ? Use(s => s.Jobs(onlyOpen, conversation)) : [];
    public Job? Find(long id) => Any ? Use(s => s.Find(id)) : null;
    public Job Get(long id) => Find(id) ?? throw new FactoryException($"There is no job {id}.");
    /// <summary>Files of the steps that have succeeded.</summary>
    public IReadOnlyList<Artifact> Artifacts(Job job) => Use(s => s.Artifacts(job));
    public IReadOnlyList<JobEvent> Events(long job, long after = 0) => Use(s => s.Events(job, after));
    /// <summary>Changes whenever another part of TauSharp has changed a job. Null while there are none.</summary>
    public long? Version => Any ? Use(s => s.DataVersion) : null;

    public void Cancel(long id)
    {
        if (Get(id).Ended) throw new FactoryException($"Job {id} has ended already.");
        Send(CancelCommand, id);
    }

    public void Retry(long id, string? step = null)
    {
        var job = Get(id);
        if (step is not null && job.Steps.All(s => s.Name != step)) throw new FactoryException($"Job {id} has no step \"{step}\".");
        if (!job.Steps.Any(s => s.State is StepState.Failed or StepState.Cancelled && (step is null || s.Name == step))) throw new FactoryException("Nothing there has failed or was cancelled.");
        Send(RetryCommand, id, step);
    }

    /// <summary>Answers a question of a job. A number picks an option.</summary>
    /// <param name="question">Null is the oldest open one.</param>
    public void Answer(long id, string answer, long? question = null)
    {
        var q = Get(id).Open.FirstOrDefault(q => question is null || q.Id == question) ?? throw new FactoryException($"Job {id} asks nothing.");
        answer = answer.Trim();
        if (answer.Length == 0) throw new FactoryException("The answer is empty.");
        if (int.TryParse(answer, System.Globalization.NumberStyles.None, null, out var n) && n >= 1 && n <= q.Options.Count) answer = q.Options[n - 1];
        // An agent understands any answer, and the others know only their options.
        if (q.Kind != QuestionKind.Ask && q.Options.Count > 0)
            answer = q.Options.FirstOrDefault(o => o.Equals(answer, StringComparison.OrdinalIgnoreCase)) ?? throw new FactoryException($"Answer with one of: {string.Join(", ", q.Options)}.");
        Send(AnswerCommand, id, Data.Write(new AnswerData(q.Id, answer)));
    }

    /// <summary>Removes a job that has ended, with its files and conversations. git branches with commits stay.</summary>
    public void Delete(long id)
    {
        if (!Get(id).Ended) throw new FactoryException($"Job {id} is not done. Cancel it first.");
        Send(DeleteCommand, id);
    }

    private void Send(string kind, long id, string? data = null) { Use(s => { s.Send(kind, id, data); return 0; }); _wake(); }

    public void Dispose() { lock (_lock) { _store?.Dispose(); _store = null; } }
}
