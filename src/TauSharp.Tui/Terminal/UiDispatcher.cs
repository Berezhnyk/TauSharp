using System.Diagnostics;

namespace TauSharp.Tui;

/// <summary>
/// Runs all work of a terminal interface one after another: input, timers and frames. Components need no locks as long as other
/// threads reach them through <see cref="Post"/>.
/// </summary>
public interface IUiDispatcher
{
    /// <summary>A steady clock.</summary>
    TimeSpan Now { get; }
    /// <summary>Whether the caller already runs on this dispatcher.</summary>
    bool CheckAccess();
    /// <summary>Queues work. Any thread may call this.</summary>
    void Post(Action action);
    /// <summary>Runs work later. Dispose the result to cancel it.</summary>
    IDisposable Schedule(TimeSpan delay, Action action);
}

public static class UiDispatcherExtensions
{
    /// <summary>Runs work now when already on the dispatcher, and queues it otherwise.</summary>
    public static void Run(this IUiDispatcher dispatcher, Action action)
    {
        if (dispatcher.CheckAccess()) action();
        else dispatcher.Post(action);
    }

    /// <summary>Repeats work until the result is disposed.</summary>
    public static IDisposable ScheduleRepeating(this IUiDispatcher dispatcher, TimeSpan interval, Action action) => new Repeating(dispatcher, interval, action);

    private sealed class Repeating : IDisposable
    {
        private readonly IUiDispatcher _dispatcher;
        private readonly TimeSpan _interval;
        private readonly Action _action;
        private IDisposable? _next;
        private bool _disposed;

        public Repeating(IUiDispatcher dispatcher, TimeSpan interval, Action action)
        {
            (_dispatcher, _interval, _action) = (dispatcher, interval, action);
            _next = dispatcher.Schedule(interval, Tick);
        }

        private void Tick()
        {
            if (_disposed) return;
            _next = _dispatcher.Schedule(_interval, Tick);
            _action();
        }

        public void Dispose()
        {
            _disposed = true;
            _next?.Dispose();
        }
    }
}

/// <summary>A dispatcher with its own thread. Code after an <c>await</c> on this thread continues on it.</summary>
public sealed class UiDispatcher : SynchronizationContext, IUiDispatcher, IDisposable
{
    private readonly Lock _lock = new();
    private readonly Queue<Action> _queue = new();
    private readonly PriorityQueue<Timer, (TimeSpan Due, long Order)> _timers = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly long _start = Stopwatch.GetTimestamp();
    private readonly Thread _thread;
    private long _order;
    private volatile bool _stopping;

    private sealed class Timer(Action action) : IDisposable
    {
        public Action? Action = action;
        public void Dispose() => Action = null;
    }

    public UiDispatcher()
    {
        _thread = new(Loop) { Name = "TauSharp.Tui", IsBackground = true };
        _thread.Start();
    }

    /// <summary>An exception that no caller can catch, such as one from a component while it renders. Without a handler it ends the process.</summary>
    public event Action<Exception>? UnhandledException;

    public TimeSpan Now => Stopwatch.GetElapsedTime(_start);
    public bool CheckAccess() => Thread.CurrentThread == _thread;

    public void Post(Action action)
    {
        lock (_lock) _queue.Enqueue(action);
        if (!CheckAccess() && !_stopping) Wake();
    }

    public IDisposable Schedule(TimeSpan delay, Action action)
    {
        var timer = new Timer(action);
        lock (_lock) _timers.Enqueue(timer, (Now + (delay > TimeSpan.Zero ? delay : TimeSpan.Zero), _order++));
        if (!CheckAccess()) Wake();
        return timer;
    }

    private void Wake()
    {
        try { _wake.Set(); }
        catch (ObjectDisposedException) { } // Late work after the end is dropped
    }

    /// <summary>Runs a function on the dispatcher and returns its result.</summary>
    public Task<T> InvokeAsync<T>(Func<T> function)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() =>
        {
            try { completion.SetResult(function()); }
            catch (Exception error) { completion.SetException(error); }
        });
        return completion.Task;
    }

    public override void Post(SendOrPostCallback callback, object? state) => Post(() => callback(state));

    public override void Send(SendOrPostCallback callback, object? state)
    {
        if (CheckAccess()) callback(state);
        else InvokeAsync(() => { callback(state); return 0; }).GetAwaiter().GetResult();
    }

    public override SynchronizationContext CreateCopy() => this;

    private void Loop()
    {
        SetSynchronizationContext(this);
        while (!_stopping)
        {
            Action? next = null;
            var wait = Timeout.InfiniteTimeSpan;
            lock (_lock)
            {
                while (_timers.TryPeek(out var timer, out var priority))
                {
                    if (timer.Action is not null)
                    {
                        var remaining = priority.Due - Now;
                        if (remaining > TimeSpan.Zero) { wait = remaining; break; }
                        next = timer.Action;
                    }
                    _timers.Dequeue();
                    if (next is not null) break;
                }
                if (next is null) _queue.TryDequeue(out next);
                // A due timer goes first, but it must not starve the queue: the loop alternates because timers are rarely due.
            }
            if (next is null)
            {
                _wake.WaitOne(wait == Timeout.InfiniteTimeSpan ? wait : TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds)));
                continue;
            }
            try { next(); }
            catch (Exception error) when (UnhandledException is not null) { UnhandledException(error); }
        }
    }

    /// <summary>Stops the thread after the work that runs now.</summary>
    public void Dispose()
    {
        _stopping = true;
        Wake();
        if (!CheckAccess()) _thread.Join();
        _wake.Dispose();
    }
}

/// <summary>A dispatcher that runs only when told to, with its own clock. For tests and for rendering without a terminal.</summary>
public sealed class ManualDispatcher : IUiDispatcher
{
    private readonly Queue<Action> _queue = new();
    private readonly List<(TimeSpan Due, Timer Timer)> _timers = [];

    private sealed class Timer(Action action) : IDisposable
    {
        public Action? Action = action;
        public void Dispose() => Action = null;
    }

    public TimeSpan Now { get; private set; }
    public bool CheckAccess() => true;
    public void Post(Action action) => _queue.Enqueue(action);

    public IDisposable Schedule(TimeSpan delay, Action action)
    {
        var timer = new Timer(action);
        _timers.Add((Now + delay, timer));
        return timer;
    }

    /// <summary>Runs everything that is queued, including what that queues.</summary>
    public void RunPending()
    {
        while (_queue.TryDequeue(out var action)) action();
    }

    /// <summary>Moves the clock and runs the timers that become due, in order.</summary>
    public void Advance(TimeSpan time)
    {
        var end = Now + time;
        RunPending();
        while (true)
        {
            _timers.RemoveAll(entry => entry.Timer.Action is null);
            if (_timers.Count == 0) break;
            var next = _timers.MinBy(entry => entry.Due);
            if (next.Due > end) break;
            _timers.Remove(next);
            if (next.Due > Now) Now = next.Due;
            next.Timer.Action?.Invoke();
            RunPending();
        }
        Now = end;
    }
}
