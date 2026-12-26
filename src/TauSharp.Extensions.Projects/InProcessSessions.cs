using TauSharp.Ai;
using TauSharp.Extensibility;
using TauSharp.Projects;
using HarnessSession = TauSharp.Extensibility.IAgentSession;

namespace TauSharp.Extensions.Projects;

/// <summary>Runs each thread as an agent session inside this process.</summary>
internal sealed class InProcessSessions(ProjectStore store, ProjectCatalog catalog, ConversationDirectory conversations) : IAgentSessionFactory
{
    private volatile Tuple<IExtensionApi, IExtensionContext>? _current;

    public void Use(IExtensionApi tau, IExtensionContext context) => _current = new(tau, context);

    public void ReportError(Exception e) => _current?.Item2.UI.Notify(e.Message, NotifyLevel.Error);

    public async Task<TauSharp.Projects.IAgentSession> StartAsync(AgentSessionRequest request, Action<AgentEvent> onEvent, CancellationToken ct = default)
    {
        var (tau, context) = _current ?? throw new ProjectException("The project has no session to start threads from.");
        Model? model = null;
        if (request.Model is { } wanted) model = ToolAdapter.FindModel(context.Models, wanted) ?? throw new ProjectException($"There is no model \"{wanted}\".");
        ThinkingLevel? thinking = null;
        if (request.Thinking is { } level) thinking = Enum.TryParse<ThinkingLevel>(level, ignoreCase: true, out var parsed) ? parsed : throw new ProjectException($"There is no thinking level \"{level}\".");
        var ui = new ThreadUI(context.UI.Theme, onEvent);
        // What the user has allowed in the conversation counts for its threads too, for example computer use.
        var flags = new Dictionary<string, object?>();
        await tau.Events.EmitAsync(EventChannels.SessionFlags, flags);
        var session = await tau.CreateAgentSessionAsync(new AgentSessionOptions
        {
            Cwd = request.WorkingDirectory,
            SessionFile = request.SessionFile is { } file && File.Exists(file) ? file : null,
            Name = request.Title,
            Model = model,
            ThinkingLevel = thinking,
            CustomTools =
            [
                .. ProjectTools.ForThread(store, request.ThreadId)
                    .Append(OutsideTools.Look(catalog, conversations))
                    // The question appears on the thread, where the person answers it.
                    .Append(OutsideTools.Message(catalog, conversations, () => Correspondent.Of(store, request.ThreadId), (title, options, cancel) => ui.SelectAsync(title, options, new DialogOptions(Cancel: cancel))))
                    .Select(ToolAdapter.ToDefinition),
            ],
            AppendSystemPrompt = request.SystemPrompt,
            UI = ui,
            Flags = flags,
        }, ct);
        return new InProcessSession(session, ui, onEvent);
    }
}

internal sealed class InProcessSession : TauSharp.Projects.IAgentSession
{
    private readonly HarnessSession _session;
    private readonly ThreadUI _ui;
    private readonly Action<AgentEvent> _onEvent;
    private readonly IDisposable _subscription;
    private readonly Lock _lock = new();
    private TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _running, _aborted, _disposed;
    private string? _text, _error;
    /// <summary>Tools that run now, by call, because a model can start several at once.</summary>
    private readonly Dictionary<string, AgentEvent.Activity> _tools = [];
    private long _progressAt;

    public InProcessSession(HarnessSession session, ThreadUI ui, Action<AgentEvent> onEvent)
    {
        (_session, _ui, _onEvent) = (session, ui, onEvent);
        _subscription = session.Subscribe(OnEvent);
    }

    private void OnEvent(ExtensionEvent e)
    {
        switch (e)
        {
            case AgentStartEvent:
                lock (_lock)
                {
                    // Retries and queued messages start further runs before the agent settles.
                    if (!_running) (_running, _text, _error) = (true, null, null);
                    _started.TrySetResult();
                }
                _onEvent(new AgentEvent.Started());
                break;
            case MessageStartEvent { Message: AssistantMessage }: _onEvent(new AgentEvent.Status("Waiting for the model")); break;
            case MessageUpdateEvent { Delta: BlockStart b }:
                if (b.T is "text_start" or "thinking_start" or "toolcall_start") _onEvent(new AgentEvent.Status(b.T switch { "text_start" => "Writing", "thinking_start" => "Thinking", _ => "Preparing the next step" }));
                break;
            case MessageUpdateEvent or ToolExecutionUpdateEvent:
                // The model sends many small pieces, and one sign of life per second says as much.
                if (Environment.TickCount64 - Interlocked.Read(ref _progressAt) < 1000) break;
                Interlocked.Exchange(ref _progressAt, Environment.TickCount64);
                _onEvent(new AgentEvent.Progress());
                break;
            case MessageEndEvent { Message: AssistantMessage m }:
                lock (_lock)
                {
                    if (!string.IsNullOrWhiteSpace(m.Text)) _text = m.Text.Trim();
                    _error = m.StopReason == StopReason.Error ? m.ErrorMessage ?? "The model request failed." : null;
                    if (_error is not null) _onEvent(new AgentEvent.Problem(_error));
                }
                if (m.Content.OfType<ToolCall>().Any() && !string.IsNullOrWhiteSpace(m.Text)) _onEvent(new AgentEvent.Said(m.Text.Trim()));
                break;
            case ToolExecutionStartEvent t:
                var detail = t.Args["command"] ?? t.Args["path"] ?? t.Args["pattern"] ?? t.Args["query"] ?? t.Args["title"] ?? t.Args["text"] ?? t.Args["url"];
                var activity = new AgentEvent.Activity(Text.OneLine($"{t.ToolName} {detail}", 120), t.ToolName, Text.OneLine(detail?.ToString() ?? "", 300));
                lock (_lock) _tools[t.ToolCallId] = activity;
                _onEvent(activity);
                break;
            case ToolExecutionEndEvent t:
                bool more;
                lock (_lock) { _tools.Remove(t.ToolCallId); more = _tools.Count > 0; }
                if (t.IsError) _onEvent(new AgentEvent.Problem(Text.OneLine(string.Join(' ', t.Result.Content.OfType<TextContent>().Select(c => c.Text)), 300)));
                _onEvent(more ? new AgentEvent.Progress() : new AgentEvent.Status("Waiting for the model"));
                break;
            case AgentSettledEvent:
                Settle(null);
                break;
        }
    }

    private void Settle(string? failure)
    {
        AgentEvent.Settled settled;
        lock (_lock)
        {
            if (!_running) return;
            settled = new(_text, _aborted, _aborted ? null : failure ?? _error);
            _running = _aborted = false;
            _tools.Clear();
            _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _onEvent(settled);
    }

    /// <summary>Returns when the run has started or the text is queued; the harness's own task lasts until the agent settles.</summary>
    public async Task PromptAsync(string text, CancellationToken ct = default)
    {
        Task started;
        lock (_lock) started = _started.Task;
        var run = _session.PromptAsync(text, whileStreaming: MessageDelivery.Steer, ct: CancellationToken.None);
        if (await Task.WhenAny(run, started).WaitAsync(ct) == run)
        {
            try { await run; }
            catch (Exception e) when (e is not ProjectException) { throw new ProjectException(e.Message); }
            return;
        }
        // The prompt was accepted. A failure from here on ends the run.
        _ = run.ContinueWith(r => { if (r.Exception is { } e && !_disposed) Settle(e.GetBaseException().Message); }, TaskScheduler.Default);
    }

    public Task AbortAsync(CancellationToken ct = default)
    {
        lock (_lock) _aborted = _running;
        return _session.AbortAsync().WaitAsync(ct);
    }

    public Task AnswerAsync(string requestId, string method, string? answer, CancellationToken ct = default)
    {
        _ui.Answer(requestId, answer);
        return Task.CompletedTask;
    }

    public Task<AgentStats?> GetStatsAsync(CancellationToken ct = default)
    {
        var u = _session.TotalUsage;
        return Task.FromResult<AgentStats?>(new(_session.SessionFile, new(u.Input, u.Output, u.CacheRead, u.CacheWrite, (decimal)u.Cost.Total, u.HasEstimates, u.UnpricedTokens)));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _subscription.Dispose();
        _ui.DismissAll();
        await _session.DisposeAsync();
    }
}
