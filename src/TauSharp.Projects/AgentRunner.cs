namespace TauSharp.Projects;

/// <summary>
/// Runs agents for everything in this process that starts them. Create one per process: it counts all agents that
/// work, so that one limit holds for them together, and ends those that are left when the process stops.
/// </summary>
/// <param name="limit">How many agents may work at the same time. Zero, or null, sets no limit here; each project still has its own.</param>
public sealed class AgentRunner(Func<int>? limit = null) : IAsyncDisposable
{
    private readonly Lock _lock = new();
    private readonly HashSet<RunningAgent> _agents = [];
    /// <summary>Who was refused, in order. Each is asked in turn, so that a busy project can't keep others waiting forever.</summary>
    private readonly List<(object Owner, Action Wake)> _waiting = [];
    private int _busy;
    private bool _stopped;

    /// <summary>How many agents work now.</summary>
    public int Busy { get { lock (_lock) return _busy; } }

    /// <param name="owner">Shares one place in the queue, for example all threads of a project.</param>
    public RunningAgent Create(object owner) => new(this, owner);

    /// <summary>Takes a slot, or remembers the owner and calls <paramref name="wake"/> when it is its turn.</summary>
    internal bool TryEnter(object owner, Action wake)
    {
        // Read outside the lock, because it can come from a file.
        var most = limit?.Invoke() ?? 0;
        Action? next = null;
        lock (_lock)
        {
            if (_stopped) return false;
            var place = _waiting.FindIndex(w => w.Owner == owner);
            if (most > 0 && _busy >= most || _waiting.Count > 0 && place != 0)
            {
                if (place < 0) _waiting.Add((owner, wake));
                return false;
            }
            if (place == 0) _waiting.RemoveAt(0);
            _busy++;
            if (most <= 0 || _busy < most) next = First();
        }
        next?.Invoke();
        return true;
    }

    /// <summary>Counts an agent that began to work by itself, whatever the limit.</summary>
    internal void Enter() { lock (_lock) _busy++; }

    internal void Leave()
    {
        Action? next;
        lock (_lock) { _busy--; next = First(); }
        next?.Invoke();
    }

    /// <summary>The owner has nothing left to start, so the next one gets its turn.</summary>
    public void StopWaiting(object owner)
    {
        Action? next;
        lock (_lock)
        {
            if (_waiting.RemoveAll(w => w.Owner == owner) == 0) return;
            next = First();
        }
        next?.Invoke();
    }

    private Action? First() => _waiting is [var (_, wake), ..] ? wake : null;

    /// <summary>Returns false when the runner has stopped, and the caller then closes the session.</summary>
    internal bool Add(RunningAgent agent) { lock (_lock) return !_stopped && _agents.Add(agent); }
    internal void Remove(RunningAgent agent) { lock (_lock) _agents.Remove(agent); }

    /// <summary>Starts nothing from now on and closes every session that is still open.</summary>
    public async ValueTask DisposeAsync()
    {
        List<RunningAgent> left;
        lock (_lock) { _stopped = true; _waiting.Clear(); left = [.. _agents]; }
        await Task.WhenAll(left.Select(a => a.CloseAsync()));
    }
}

/// <summary>One agent: its session, which can be closed and opened again, and its slot while it works. Its owner calls it from one place at a time.</summary>
public sealed class RunningAgent
{
    private readonly AgentRunner _runner;
    private readonly object _owner;
    /// <summary>Guards against events from a session that was already replaced.</summary>
    private int _generation;

    internal RunningAgent(AgentRunner runner, object owner) => (_runner, _owner) = (runner, owner);

    public IAgentSession? Session { get; private set; }
    /// <summary>The agent works and holds a slot.</summary>
    public bool Busy { get; private set; }

    /// <summary>Takes a slot. When none is free, <paramref name="wake"/> is called once it is worth another try.</summary>
    public bool TryBegin(Action wake) => Busy || (Busy = _runner.TryEnter(_owner, wake));

    /// <summary>The agent started to work by itself.</summary>
    public void Begin()
    {
        if (Busy) return;
        Busy = true;
        _runner.Enter();
    }

    public void End()
    {
        if (!Busy) return;
        Busy = false;
        _runner.Leave();
    }

    /// <summary>Opens the session, new or with its earlier conversation.</summary>
    /// <param name="post">Runs work in the owner's order. An event of a session that is closed by then is dropped.</param>
    /// <returns>False when everything stops, and no session is open.</returns>
    public Task<bool> OpenAsync(IAgentSessionFactory sessions, AgentSessionRequest request, Action<Func<Task>> post, Func<AgentEvent, Task> handle, CancellationToken ct) =>
        OpenAsync(onEvent => sessions.StartAsync(request, onEvent, ct), post, handle, ct);

    /// <summary>The same for a session that is started in another way.</summary>
    public async Task<bool> OpenAsync(Func<Action<AgentEvent>, Task<IAgentSession>> start, Action<Func<Task>> post, Func<AgentEvent, Task> handle, CancellationToken ct)
    {
        var generation = ++_generation;
        var session = await start(e => post(() => _generation == generation ? handle(e) : Task.CompletedTask));
        if (ct.IsCancellationRequested || !_runner.Add(this)) { await session.DisposeAsync(); return false; }
        Session = session;
        return true;
    }

    public async Task CloseAsync()
    {
        if (Session is not { } session) return;
        _generation++;
        Session = null;
        _runner.Remove(this);
        await session.DisposeAsync();
    }
}
