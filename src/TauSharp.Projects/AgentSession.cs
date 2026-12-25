namespace TauSharp.Projects;

/// <summary>What a thread's agent needs to start or continue.</summary>
public sealed record AgentSessionRequest
{
    public required string ProjectRoot { get; init; }
    public required int ThreadId { get; init; }
    public required string Title { get; init; }
    public required string WorkingDirectory { get; init; }
    public required string SessionDirectory { get; init; }
    /// <summary>An earlier session file to continue, or null for a new one.</summary>
    public string? SessionFile { get; init; }
    public string? Model { get; init; }
    public string? Thinking { get; init; }
    public required string SystemPrompt { get; init; }
}

public abstract record AgentEvent
{
    public sealed record Started : AgentEvent;
    /// <summary>The agent stopped and will not continue on its own.</summary>
    public sealed record Settled(string? Text, bool Aborted, string? Error) : AgentEvent;
    /// <summary>A tool or extension inside the thread asks the person something and waits.</summary>
    public sealed record Asked(string RequestId, string Method, string Title, IReadOnlyList<string> Options, TimeSpan? Timeout) : AgentEvent;
    /// <summary>A tool started.</summary>
    /// <param name="Tool">The tool's name, when <paramref name="Description"/> should be shown without it.</param>
    public sealed record Activity(string Description, string? Tool = null, string? Detail = null) : AgentEvent;
    /// <summary>What the agent does between tools, such as waiting for the model.</summary>
    public sealed record Status(string Description) : AgentEvent;
    /// <summary>Text that the agent wrote before it went on working. The last text of a run comes with <see cref="Settled"/>.</summary>
    public sealed record Said(string Text) : AgentEvent;
    /// <summary>A tool or a model request failed, and the agent goes on.</summary>
    public sealed record Problem(string Text) : AgentEvent;
    /// <summary>A sign of life: the model writes, or a running command prints something.</summary>
    public sealed record Progress : AgentEvent;
    public sealed record Exited(string Error) : AgentEvent;
}

public sealed record AgentStats(string? SessionFile, ThreadUsage Usage);

/// <summary>One running agent. Implementations raise events in order, from one caller at a time.</summary>
public interface IAgentSession : IAsyncDisposable
{
    /// <summary>Starts a run, or joins the current one after its running tools finish. Returns once accepted.</summary>
    Task PromptAsync(string text, CancellationToken ct = default);
    Task AbortAsync(CancellationToken ct = default);
    /// <summary>Answers an <see cref="AgentEvent.Asked"/> request; null dismisses it.</summary>
    Task AnswerAsync(string requestId, string method, string? answer, CancellationToken ct = default);
    Task<AgentStats?> GetStatsAsync(CancellationToken ct = default);
}

public interface IAgentSessionFactory
{
    Task<IAgentSession> StartAsync(AgentSessionRequest request, Action<AgentEvent> onEvent, CancellationToken ct = default);
}
