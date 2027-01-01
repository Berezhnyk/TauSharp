using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using TauSharp.Projects;

namespace TauSharp.Factory;

/// <summary>A message for the person. Nothing else is wrong.</summary>
public class FactoryException(string message, Exception? inner = null) : Exception(message, inner);

public enum StepState { Waiting, Ready, Running, NeedsYou, Succeeded, Failed, Skipped, Cancelled }
public enum AttemptState { Running, Succeeded, Failed, TimedOut, Interrupted, Cancelled }
/// <summary>Calculated from the steps, so that the two can't disagree.</summary>
public enum JobState { Running, NeedsYou, Succeeded, Failed, Cancelled }

public enum QuestionKind
{
    /// <summary>The agent asks and has stopped. The answer continues its session.</summary>
    Ask,
    /// <summary>A tool inside a running agent waits, for example for a permission.</summary>
    Prompt,
    /// <summary>An interrupted step can't go on by itself.</summary>
    Recover,
    /// <summary>The job has used what it may cost.</summary>
    Limit,
}

/// <summary>What a job may use. A model can't raise these.</summary>
public sealed record JobLimits
{
    /// <summary>In US dollars.</summary>
    public decimal Cost { get; init; } = 5;
    /// <summary>Counts only tokens without a known price.</summary>
    public long UnpricedTokens { get; init; } = 5_000_000;
}

/// <summary>What the conversation that starts a job passes on. The job never gets more rights than it had.</summary>
public sealed record JobRights
{
    public string? Model { get; init; }
    public string? Thinking { get; init; }
    /// <summary>The only tools that agents of the job get.</summary>
    public IReadOnlyList<string> Tools { get; init; } = [];
    public bool Trusted { get; init; }
    /// <summary>Refuses every request to a provider that the person has not marked as local.</summary>
    public bool NoCloudModels { get; init; }
}

public sealed record StepPlan
{
    public const string Agent = "agent";

    /// <summary>Unique in the job, in lower case, such as "blog".</summary>
    public required string Name { get; init; }
    /// <summary><see cref="Agent"/>, or the name of a code step.</summary>
    public string Kind { get; init; } = Agent;
    /// <summary>What an agent should do.</summary>
    public string? Task { get; init; }
    /// <summary>What a code step gets.</summary>
    public JsonObject? Input { get; init; }
    public IReadOnlyList<string> Needs { get; init; } = [];
    /// <summary>Files that an agent must deliver.</summary>
    public IReadOnlyList<string> Files { get; init; } = [];
    /// <summary>The commit, tag or branch that the agent's worktree starts from. Null is the current commit.</summary>
    public string? StartFrom { get; init; }
    public TimeSpan TimeLimit { get; init; } = TimeSpan.FromMinutes(60);
    /// <summary>How often a failed step runs again by itself.</summary>
    public int Retries { get; init; } = 1;

    [JsonIgnore] public bool IsAgent => Kind == Agent;
}

public sealed record JobPlan
{
    public required string Title { get; init; }
    public required IReadOnlyList<StepPlan> Steps { get; init; }
    public JobLimits Limits { get; init; } = new();
}

public sealed record NewJob
{
    public required JobPlan Plan { get; init; }
    /// <summary>What the person typed.</summary>
    public required string Request { get; init; }
    public required string Directory { get; init; }
    /// <summary>The session that started the job and hears from it.</summary>
    public string? Conversation { get; init; }
    public JobRights Rights { get; init; } = new();
}

public sealed record Attempt
{
    public required int Number { get; init; }
    public required AttemptState State { get; init; }
    public string? SessionFile { get; init; }
    public string? Workspace { get; init; }
    public string? Branch { get; init; }
    public string? Repository { get; init; }
    public ThreadUsage? Usage { get; init; }
    public string? Result { get; init; }
    public string? Error { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
}

public sealed record Step
{
    public required StepPlan Plan { get; init; }
    public required StepState State { get; init; }
    /// <summary>What it does right now.</summary>
    public string? Activity { get; init; }
    /// <summary>Failures since the person last asked for a retry.</summary>
    public int Failures { get; init; }
    /// <summary>How often TauSharp ended unexpectedly during the step, since the person last decided about it.</summary>
    public int Crashes { get; init; }
    /// <summary>The next attempt does not continue the last session.</summary>
    public bool StartOver { get; init; }
    public DateTimeOffset? NotBefore { get; init; }
    public IReadOnlyList<Attempt> Attempts { get; init; } = [];
    public string Name => Plan.Name;
    public Attempt? Last => Attempts.Count > 0 ? Attempts[^1] : null;
}

public sealed record Question(long Id, string? Step, QuestionKind Kind, string Text, IReadOnlyList<string> Options, string? RequestId, string? Answer, bool Delivered);

/// <param name="Path">Where the file is.</param>
public sealed record Artifact(string Step, int Attempt, string Name, long Size, string Hash, string Path);

public sealed record JobEvent(long Id, string? Step, DateTimeOffset At, string Text);

public sealed record Job
{
    public required long Id { get; init; }
    /// <summary>Names the job's files and branches, also when a new database starts counting again.</summary>
    public required string Key { get; init; }
    public required string Title { get; init; }
    public required string Request { get; init; }
    public required string Directory { get; init; }
    public string? Conversation { get; init; }
    public required JobRights Rights { get; init; }
    public required JobLimits Limits { get; init; }
    /// <summary>The limits with what the person has added.</summary>
    public required JobLimits Allowed { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public required IReadOnlyList<Step> Steps { get; init; }
    public IReadOnlyList<Question> Questions { get; init; } = [];

    public IEnumerable<Question> Open => Questions.Where(q => q.Answer is null);
    public ThreadUsage Usage => Steps.SelectMany(s => s.Attempts).Select(a => a.Usage).OfType<ThreadUsage>().Aggregate(new ThreadUsage(0, 0, 0, 0, 0, false), Uses.Plus);
    public bool OverLimit => Usage.Cost >= Allowed.Cost || Usage.UnpricedTokens >= Allowed.UnpricedTokens;

    public JobState State =>
        Steps.Any(s => s.State == StepState.Running) ? JobState.Running
        : Open.Any() ? JobState.NeedsYou
        : Steps.Any(s => s.State is StepState.Waiting or StepState.Ready) ? JobState.Running
        : Steps.Any(s => s.State == StepState.Cancelled) ? JobState.Cancelled
        : Steps.Any(s => s.State is StepState.Failed or StepState.Skipped) ? JobState.Failed
        : JobState.Succeeded;
    public bool Ended => State is JobState.Succeeded or JobState.Failed or JobState.Cancelled;
}

internal static class Uses
{
    public static ThreadUsage Plus(ThreadUsage a, ThreadUsage b) => new(a.Input + b.Input, a.Output + b.Output, a.CacheRead + b.CacheRead, a.CacheWrite + b.CacheWrite, a.Cost + b.Cost, a.HasEstimates || b.HasEstimates, a.UnpricedTokens + b.UnpricedTokens);
    public static ThreadUsage Minus(ThreadUsage a, ThreadUsage b) => new(Math.Max(0, a.Input - b.Input), Math.Max(0, a.Output - b.Output), Math.Max(0, a.CacheRead - b.CacheRead), Math.Max(0, a.CacheWrite - b.CacheWrite), Math.Max(0, a.Cost - b.Cost), a.HasEstimates, Math.Max(0, a.UnpricedTokens - b.UnpricedTokens));
}

internal static class Data
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Options)!;
}
