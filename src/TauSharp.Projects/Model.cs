using System.Text.Json;
using System.Text.Json.Serialization;

namespace TauSharp.Projects;

public enum ThreadState
{
    /// <summary>Proposed by the coordinator; starts when the person accepts it.</summary>
    Suggested,
    /// <summary>Has work to do and waits for a free slot.</summary>
    Queued,
    Working,
    WaitingOnYou,
    ReadyForReview,
    Idle,
    /// <summary>The harness closed while the thread was working.</summary>
    Interrupted,
    Failed,
    Resolved,
}

public enum Isolation
{
    /// <summary>A git worktree when the directory is a repository with a commit, otherwise the directory itself.</summary>
    Auto,
    Worktree,
    Shared,
}

/// <summary>Outside is another project or a conversation that belongs to none.</summary>
public enum Author { Person, Coordinator, Thread, System, Outside }

public enum DecisionKind { Question, Prompt }

public sealed record ProjectSettings
{
    /// <summary>A hard cap enforced by the scheduler, not a request to the model.</summary>
    public int MaxRunningThreads { get; init; } = 3;
    /// <summary>When true, every thread the coordinator starts is held as a suggestion until the person accepts it.</summary>
    public bool ProposeFirst { get; init; }
    public Isolation Isolation { get; init; } = Isolation.Auto;
    public string? ThreadModel { get; init; }
    public string? ThreadThinking { get; init; }
    public string? CoordinatorModel { get; init; }
    public bool ResumeInterrupted { get; init; }
    public int IdleProcessMinutes { get; init; } = 10;
    public int ResolveIdleAfterDays { get; init; } = 7;
    public bool WatchPullRequests { get; init; } = true;
    public bool AllowProjectMessages { get; init; } = true;
}

public sealed record Project
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Goal { get; init; }
    /// <summary>The first directory is the default working directory of new threads.</summary>
    public List<string> Directories { get; init; } = [];
    public ProjectSettings Settings { get; init; } = new();
    public bool Paused { get; init; }
    public bool Archived { get; init; }
    public int NextThread { get; init; } = 1;
    public int NextSchedule { get; init; } = 1;
    /// <summary>Projects and conversations that may receive messages from this one without asking again.</summary>
    public List<string> TrustedProjects { get; init; } = [];
    /// <summary>See <see cref="Projects.Contacts.Unanswered"/>.</summary>
    public Dictionary<string, int> Unanswered { get; init; } = [];
    [JsonIgnore] public Contacts Contacts => new() { Trusted = TrustedProjects, Unanswered = Unanswered };
    internal Project With(Contacts c) => this with { TrustedProjects = c.Trusted, Unanswered = c.Unanswered };
    public DateTimeOffset CreatedAt { get; init; }
}

/// <param name="ReplyTo">The address of a sender outside the project.</param>
public sealed record PendingMessage(string Id, Author From, string? FromName, string Text, DateTimeOffset At, string? ReplyTo = null);

public sealed record Decision
{
    public required string Id { get; init; }
    public DecisionKind Kind { get; init; }
    public required string Question { get; init; }
    public List<string> Options { get; init; } = [];
    public int? Recommended { get; init; }
    /// <summary>For prompts raised by tools inside the thread: select, confirm, input or editor.</summary>
    public string? Method { get; init; }
    public DateTimeOffset At { get; init; }
}

public sealed record Step(string Text, string Status);

/// <param name="HasEstimates">Part of the cost comes from list prices. True for older records, which do not say.</param>
/// <param name="UnpricedTokens">Tokens that no price is known for.</param>
public sealed record ThreadUsage(long Input, long Output, long CacheRead, long CacheWrite, decimal Cost, bool HasEstimates = true, long UnpricedTokens = 0)
{
    public long Total => Input + Output + CacheRead + CacheWrite;
}

public sealed record ThreadReport(string State, string Summary, string? PullRequest, List<string> Files);

public sealed record PullRequestWatch(string Url, string? LastState, string? LastChecks, List<string> SeenComments);

public sealed record ProjectThread
{
    public required int Id { get; init; }
    public required string Title { get; init; }
    public required string Task { get; init; }
    public ThreadState State { get; init; }
    public required string Directory { get; init; }
    public Isolation Isolation { get; init; }
    public string? Workspace { get; init; }
    public string? Branch { get; init; }
    public string? Repository { get; init; }
    public string? Model { get; init; }
    public string? Thinking { get; init; }
    public string? SessionFile { get; init; }
    /// <summary>Messages that have not reached the agent yet. They survive a restart.</summary>
    public List<PendingMessage> Pending { get; init; } = [];
    public List<Decision> Decisions { get; init; } = [];
    public List<Step> Steps { get; init; } = [];
    /// <summary>Set by the thread during the current run; cleared when a new run starts.</summary>
    public ThreadReport? Report { get; init; }
    public string? LastText { get; init; }
    public string? Error { get; init; }
    /// <summary>The last run was stopped before the agent finished.</summary>
    public bool Stopped { get; init; }
    /// <summary>How often in a row TauSharp ended without closing the project while the thread worked.</summary>
    public int Crashes { get; init; }
    public ThreadUsage? Usage { get; init; }
    public PullRequestWatch? PullRequest { get; init; }
    public int? ScheduleId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }

    [JsonIgnore] public string Label => $"#{Id} {Title}";
}

public sealed record TranscriptEntry(DateTimeOffset At, Author From, string? FromName, string Text);

public enum ActivityKind { Tool, Text, Problem }

/// <summary>One line of a thread's activity log: a tool that started, text in between, or a failure.</summary>
/// <param name="Tool">The tool's name, for <see cref="ActivityKind.Tool"/>.</param>
public sealed record ActivityEntry(DateTimeOffset At, ActivityKind Kind, string Text, string? Tool = null);

/// <summary>What a working thread does right now. The file exists only while the thread works.</summary>
/// <param name="RunAt">When the current run started.</param>
/// <param name="Since">When it started doing this.</param>
/// <param name="LastAt">The last sign of life. A command that hangs stops moving it.</param>
public sealed record ThreadPulse(DateTimeOffset RunAt, DateTimeOffset Since, DateTimeOffset LastAt, string Text, string? Tool = null);

public sealed record Schedule
{
    public required int Id { get; init; }
    public required string Title { get; init; }
    public required string Cron { get; init; }
    public required string Task { get; init; }
    public bool Enabled { get; init; } = true;
    public DateTimeOffset LastRun { get; init; }
}

/// <summary>
/// One line in a project's event log. Threads run in their own processes and append here;
/// the process that hosts the project reads the log and acts on it.
/// </summary>
public sealed record ProjectEvent
{
    public required string Type { get; init; }
    public int? Thread { get; init; }
    public int? ToThread { get; init; }
    /// <summary>For a message from outside the project: the address to answer to, who it is, and <see cref="Mail.Hops"/>.</summary>
    public string? From { get; init; }
    public string? FromName { get; init; }
    public int Hops { get; init; }
    public string? Text { get; init; }
    public ThreadReport? Report { get; init; }
    public DateTimeOffset At { get; init; }
}

public static class EventTypes
{
    public const string Report = "report";
    public const string Asked = "asked";
    public const string ToCoordinator = "to_coordinator";
    public const string ToThread = "to_thread";
    public const string FromOutside = "from_outside";
}

public sealed record InboxItem(string Text, bool Wake);

/// <summary>An expected failure whose message is written for the model or the person.</summary>
public sealed class ProjectException(string message) : Exception(message);

internal static class Json
{
    public static readonly JsonSerializerOptions Pretty = Make(true);
    public static readonly JsonSerializerOptions Line = Make(false);

    private static JsonSerializerOptions Make(bool indented) => new(JsonSerializerDefaults.Web)
    {
        WriteIndented = indented,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };
}
