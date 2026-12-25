using System.Text.Json.Nodes;
using TauSharp.Ai;
using TauSharp.Extensibility;

namespace TauSharp.CodingAgent;

// Events for user interfaces, next to the ones that extensions get.

public sealed class CompactionStartEvent(CompactionReason reason) : ExtensionEvent { public CompactionReason Reason => reason; }
public sealed record CompactionResult(string Summary, string FirstKeptEntryId, long TokensBefore, long EstimatedTokensAfter, Usage? Usage, JsonNode? Details);
public sealed class CompactionEndEvent(CompactionReason reason, CompactionResult? result, bool aborted, bool willRetry, string? error) : ExtensionEvent
{ public CompactionReason Reason => reason; public CompactionResult? Result => result; public bool Aborted => aborted; public bool WillRetry => willRetry; public string? Error => error; }

/// <param name="summarization">True for retries of a summary request instead of a turn.</param>
public sealed class RetryStartEvent(int attempt, int maxAttempts, TimeSpan delay, string error, bool summarization) : ExtensionEvent
{ public int Attempt => attempt; public int MaxAttempts => maxAttempts; public TimeSpan Delay => delay; public string Error => error; public bool Summarization => summarization; }
public sealed class RetryEndEvent(bool success, int attempt, string? error, bool summarization) : ExtensionEvent { public bool Success => success; public int Attempt => attempt; public string? Error => error; public bool Summarization => summarization; }

public sealed class QueueUpdateEvent(IReadOnlyList<string> steering, IReadOnlyList<string> followUp) : ExtensionEvent { public IReadOnlyList<string> Steering => steering; public IReadOnlyList<string> FollowUp => followUp; }
/// <summary>An extension appended a custom entry.</summary>
public sealed class EntryAppendedEvent(SessionEntry entry) : ExtensionEvent { public SessionEntry Entry => entry; }
public sealed class BashOutputEvent(string chunk) : ExtensionEvent { public string Chunk => chunk; }
/// <summary>Something the user should know, such as a failing extension.</summary>
public sealed class NoticeEvent(string message, NotifyLevel level) : ExtensionEvent { public string Message => message; public NotifyLevel Level => level; /** <summary>What caused it, for the log.</summary> */ public Exception? Error { get; init; } }
/// <summary>The active tools or the loaded resources changed.</summary>
public sealed class CapabilitiesChangedEvent : ExtensionEvent;
