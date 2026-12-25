using System.Diagnostics;
using System.Text.Json.Nodes;
using TauSharp.Ai;
using TauSharp.Extensibility;

namespace TauSharp.CodingAgent;

/// <summary>Picks from a session's events what belongs in the log: failures, slow steps and warnings, without the conversation itself.</summary>
sealed class SessionLogger(AgentSession session, EventLog log)
{
    readonly Lock _lock = new();
    readonly Dictionary<string, (string Action, long Started)> _tools = [];
    long _turn;

    public void Observe(ExtensionEvent e)
    {
        switch (e)
        {
            // Problems of the user's files are found again with every session.
            case SessionStartEvent:
                foreach (var p in session.Resources.Diagnostics.Concat(session.Extensions.Errors).Select(d => d.ToString()).Concat(session.Settings.Errors).Concat(session.Services.Models.Errors))
                    log.WriteOnce(Entry(LogKind.Notice, LogLevel.Warning, p) with { Session = null });
                break;
            case TurnStartEvent: Interlocked.Exchange(ref _turn, Stopwatch.GetTimestamp()); break;
            case MessageEndEvent { Message: AssistantMessage m }: Answer(m); break;
            case ToolExecutionStartEvent t: lock (_lock) _tools[t.ToolCallId] = (Describe(t.ToolName, t.Args), Stopwatch.GetTimestamp()); break;
            case ToolExecutionEndEvent t: Tool(t); break;
            // A failed answer is logged when it ends, but a summary has no such event.
            case RetryStartEvent { Summarization: true } r: log.Write(Entry(LogKind.Request, LogLevel.Warning, r.Error) with { Action = "Summarizing, runs again" }); break;
            case CompactionEndEvent { Error: { } error }: log.Write(Entry(LogKind.Request, LogLevel.Error, error) with { Action = "Summarizing" }); break;
            case NoticeEvent { Level: not NotifyLevel.Info } n: Notice(n.Message, n.Level, n.Error); break;
            case AgentSettledEvent: lock (_lock) _tools.Clear(); break;
        }
    }

    public void Notice(string message, NotifyLevel level, Exception? error = null)
    {
        if (level != NotifyLevel.Info) log.Write(Entry(LogKind.Notice, level == NotifyLevel.Error ? LogLevel.Error : LogLevel.Warning, message), error);
    }

    LogEntry Entry(LogKind kind, LogLevel level, string message) => new(DateTimeOffset.UtcNow, level, kind, message) { Model = session.Model?.Key, Folder = session.Cwd, Session = session.SessionId };

    void Answer(AssistantMessage m)
    {
        var started = Interlocked.Exchange(ref _turn, 0);
        var ms = started == 0 ? (long?)null : (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        // A virtual model passes the request on, so the answer says who gave it.
        var model = m.Provider.Length > 0 ? $"{m.Provider}/{m.Model}" : session.Model?.Key;
        if (m.StopReason == StopReason.Error) log.Write(Entry(LogKind.Request, LogLevel.Error, m.ErrorMessage ?? "The request failed.") with { Model = model, DurationMs = ms });
        else if (ms >= log.SlowMs && m.StopReason != StopReason.Aborted) log.Write(Entry(LogKind.Slow, LogLevel.Info, $"The model answered after {LogExport.Duration(ms.Value)}") with { Action = "Answer of " + model, Model = model, DurationMs = ms });
    }

    void Tool(ToolExecutionEndEvent t)
    {
        (string Action, long Started) call;
        lock (_lock) if (!_tools.Remove(t.ToolCallId, out call)) call = (t.ToolName, Stopwatch.GetTimestamp());
        var ms = t.DurationMs ?? (long)Stopwatch.GetElapsedTime(call.Started).TotalMilliseconds;
        // What the user stopped did not fail.
        if (session.Signal.IsCancellationRequested) return;
        if (t.IsError) log.Write(Entry(LogKind.Tool, LogLevel.Warning, Failure(t)) with { Action = call.Action, DurationMs = ms });
        else if (ms >= log.SlowMs) log.Write(Entry(LogKind.Slow, LogLevel.Info, $"{t.ToolName} took {LogExport.Duration(ms)}") with { Action = call.Action, DurationMs = ms });
    }

    static bool IsShell(string tool) => tool is "bash" or "powershell";

    /// <summary>The output of a command can be anything, so only the line that says how it ended is kept.</summary>
    static string Failure(ToolExecutionEndEvent t)
    {
        var text = t.Result.Content.PlainText().Trim();
        if (IsShell(t.ToolName)) text = text[(text.LastIndexOf('\n') + 1)..];
        return text.Length > 0 ? EventLog.Cut(text, 500) : "The tool failed.";
    }

    /// <summary>The tool and what it worked on. Other arguments can hold whole files.</summary>
    static string Describe(string tool, JsonObject args)
    {
        var what = args["command"].Str() ?? args["path"].Str() ?? args["pattern"].Str() ?? args["url"].Str();
        return what is null ? tool : $"{tool}: {what.Trim().Split('\n')[0].TrimEnd()}";
    }
}
