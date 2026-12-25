using System.Diagnostics;
using System.Text.Json.Nodes;
using TauSharp.Ai;

namespace TauSharp.Agent;

public abstract record AgentEvent;
public sealed record AgentStarted : AgentEvent;
public sealed record AgentEnded(IReadOnlyList<Message> NewMessages) : AgentEvent;
public sealed record TurnStarted(int Index) : AgentEvent;
public sealed record TurnEnded(int Index, AssistantMessage Message, IReadOnlyList<ToolResultMessage> ToolResults) : AgentEvent;
public sealed record MessageStarted(Message Message) : AgentEvent;
public sealed record MessageUpdated(AssistantMessage Message, AssistantEvent Delta) : AgentEvent;
/// <summary>The message is final. A handler may set <see cref="Message"/> to a replacement with the same role before returning.</summary>
public sealed record MessageEnded(Message Original) : AgentEvent { public Message Message { get; set; } = Original; }
public sealed record ToolStarted(ToolCall Call) : AgentEvent;
public sealed record ToolUpdated(ToolCall Call, ToolResult Partial) : AgentEvent;
public sealed record ToolEnded(ToolCall Call, ToolResult Result, long DurationMs) : AgentEvent;

/// <summary>What the loop works on. <see cref="Messages"/> grows during the run.</summary>
public sealed class AgentContext
{
    public List<Message> Messages { get; set; } = [];
    /// <summary>Tools that can run. The transcript's system messages declare them to the model.</summary>
    public IReadOnlyList<AgentTool> Tools { get; set; } = [];
    /// <summary>Names of tools that run but are not declared, because another tool offers them.</summary>
    public IReadOnlySet<string> HiddenTools { get; set; } = new HashSet<string>();
    public required Model Model { get; set; }
    public ThinkingLevel ThinkingLevel { get; set; }
}

public sealed record CompletedTurn(AssistantMessage Message, IReadOnlyList<ToolResultMessage> ToolResults, bool WillStop);
public sealed record ToolGate(JsonObject Arguments, string? BlockReason = null);
public enum TurnDecision { Schedule, Continue, End }

/// <summary>Hooks of the agent loop. Only <see cref="Stream"/> is required.</summary>
public sealed class AgentLoopConfig
{
    public required Func<AgentContext, IReadOnlyList<Message>, CancellationToken, AssistantStream> Stream { get; init; }
    /// <summary>Called in order and awaited, so handlers can persist or modify.</summary>
    public Func<AgentEvent, Task> Emit { get; init; } = _ => Task.CompletedTask;
    /// <summary>Turns application messages into provider messages and applies request-only changes.</summary>
    public Func<IReadOnlyList<Message>, CancellationToken, Task<IReadOnlyList<Message>>>? TransformContext { get; init; }
    public Func<IReadOnlyList<Message>>? TakeSteering { get; init; }
    public Func<IReadOnlyList<Message>>? TakeFollowUps { get; init; }
    /// <summary>Runs between turns. May change the context, for example to compact it, and return messages to add.</summary>
    public Func<AgentContext, CompletedTurn, CancellationToken, Task<IReadOnlyList<Message>>>? PrepareNextTurn { get; init; }
    public Func<AgentContext, CancellationToken, Task>? PrepareRequest { get; init; }
    public Func<CompletedTurn, Task<TurnDecision>>? FinishTurn { get; init; }
    /// <summary>Runs after validation. May replace the arguments or block the call.</summary>
    public Func<ToolCall, JsonObject, CancellationToken, Task<ToolGate>>? BeforeTool { get; init; }
    public Func<ToolCall, JsonObject, ToolResult, CancellationToken, Task<ToolResult>>? AfterTool { get; init; }
    public Func<string, string?>? MissingToolError { get; init; }
    public ToolExecutionMode ToolExecution { get; init; } = ToolExecutionMode.Parallel;
}

/// <summary>Runs model requests and tools until the model stops and no message is queued.</summary>
public static class AgentLoop
{
    /// <summary>Runs with <paramref name="prompts"/> added first; pass none to continue the current transcript. Returns all new messages.</summary>
    public static async Task<IReadOnlyList<Message>> RunAsync(AgentContext ctx, IReadOnlyList<Message> prompts, AgentLoopConfig config, CancellationToken ct)
    {
        var added = new List<Message>();
        var turn = 0;
        CompletedTurn? last = null;
        var forced = false;
        await config.Emit(new AgentStarted());
        await config.Emit(new TurnStarted(0));
        IReadOnlyList<Message> pending = [.. prompts, .. config.TakeSteering?.Invoke() ?? []];

        async Task Add(Message m)
        {
            await config.Emit(new MessageStarted(m));
            var end = new MessageEnded(m);
            await config.Emit(end);
            ctx.Messages.Add(end.Message);
            added.Add(end.Message);
        }

        while (true)
        {
            var more = true;
            while (more || pending.Count > 0)
            {
                IReadOnlyList<Message> prepared = [];
                if (last is not null)
                {
                    if (config.PrepareNextTurn is not null) prepared = await config.PrepareNextTurn(ctx, last, ct);
                    // Preparation can take long, so pick up what was queued meanwhile, but keep one-at-a-time delivery.
                    if (pending.Count == 0) pending = config.TakeSteering?.Invoke() ?? [];
                    await config.Emit(new TurnStarted(++turn));
                }
                foreach (var m in DeclareTools(ctx, [.. prepared, .. pending])) await Add(m);
                pending = [];
                if (config.PrepareRequest is not null) await config.PrepareRequest(ctx, ct);

                var reply = await Respond(ctx, config, ct);
                added.Add(reply);
                if (reply.StopReason is StopReason.Error or StopReason.Aborted)
                {
                    if (config.FinishTurn is not null) await config.FinishTurn(new(reply, [], true));
                    await config.Emit(new TurnEnded(turn, reply, []));
                    await config.Emit(new AgentEnded(added));
                    return added;
                }

                var calls = reply.ToolCalls.ToList();
                List<ToolResultMessage> results = [];
                more = false;
                if (calls.Count > 0)
                {
                    (results, var terminate) = await RunTools(ctx, calls, reply.StopReason == StopReason.Length, config, ct);
                    more = !terminate;
                    ctx.Messages.AddRange(results);
                    added.AddRange(results);
                }
                last = new(reply, results, !more);
                var decision = config.FinishTurn is null ? TurnDecision.Schedule : await config.FinishTurn(last);
                await config.Emit(new TurnEnded(turn, reply, results));
                if (decision == TurnDecision.End) { await config.Emit(new AgentEnded(added)); return added; }
                pending = config.TakeSteering?.Invoke() ?? [];
                forced = decision == TurnDecision.Continue && !more && pending.Count == 0;
            }
            pending = config.TakeFollowUps?.Invoke() ?? [];
            if (pending.Count == 0 && !forced) break;
            forced = false;
        }
        await config.Emit(new AgentEnded(added));
        return added;
    }

    /// <summary>Makes the transcript declare exactly the tools that can run, by adding changes to a system message.</summary>
    public static IReadOnlyList<Message> DeclareTools(AgentContext ctx, IReadOnlyList<Message> pending)
    {
        var list = pending.ToList();
        var i = list.FindLastIndex(m => m is SystemMessage);
        if (i >= 0)
        {
            var s = (SystemMessage)list[i];
            list[i] = new SystemMessage { Content = s.Content, Sections = s.Sections, Timestamp = s.Timestamp };
        }
        var changes = Transcript.Diff(Transcript.CurrentTools(ctx.Messages.Concat(list)), ctx.Tools.Where(t => !ctx.HiddenTools.Contains(t.Name)).ToList());
        if (changes is not { } c) return list;
        if (i < 0)
        {
            i = list.FindIndex(m => m is not SystemMessage);
            if (i < 0) i = list.Count;
            list.Insert(i, new SystemMessage());
        }
        var target = (SystemMessage)list[i];
        target.ToolsAdded = c.Added.Count > 0 ? c.Added : null;
        target.ToolsRemoved = c.Removed.Count > 0 ? c.Removed : null;
        return list;
    }

    static async Task<AssistantMessage> Respond(AgentContext ctx, AgentLoopConfig config, CancellationToken ct)
    {
        IReadOnlyList<Message> request = ctx.Messages;
        if (config.TransformContext is not null) request = await config.TransformContext(request, ct);
        var stream = config.Stream(ctx, request, ct);
        var started = false;
        AssistantMessage? final = null;
        await foreach (var e in stream)
        {
            if (e is StreamDone) break;
            if (e is StreamStart) { started = true; e.Partial.ThinkingLevel = ctx.ThinkingLevel; await config.Emit(new MessageStarted(e.Partial)); continue; }
            await config.Emit(new MessageUpdated(e.Partial, e));
        }
        final = await stream.Result;
        final.ThinkingLevel = ctx.ThinkingLevel;
        if (!started) await config.Emit(new MessageStarted(final));
        var end = new MessageEnded(final);
        await config.Emit(end);
        final = (AssistantMessage)end.Message;
        ctx.Messages.Add(final);
        return final;
    }

    static async Task<(List<ToolResultMessage>, bool Terminate)> RunTools(AgentContext ctx, List<ToolCall> calls, bool truncated, AgentLoopConfig config, CancellationToken ct)
    {
        var done = new (ToolResult Result, long Ms)[calls.Count];
        var messages = new List<ToolResultMessage>();
        async Task Finish(int i, ToolResult r, long ms) { done[i] = (r, ms); await config.Emit(new ToolEnded(calls[i], r, ms)); }
        async Task Publish(int i)
        {
            var (r, ms) = done[i];
            var m = new ToolResultMessage
            {
                ToolCallId = calls[i].Id, ToolName = calls[i].Name, Content = r.Content, Details = r.Details, Usage = r.Usage, NestedCalls = r.NestedCalls, IsError = r.IsError, DurationMs = ms,
            };
            await config.Emit(new MessageStarted(m));
            var end = new MessageEnded(m);
            await config.Emit(end);
            messages.Add((ToolResultMessage)end.Message);
        }

        var sequential = config.ToolExecution == ToolExecutionMode.Sequential || calls.Any(c => ctx.Tools.FirstOrDefault(t => t.Name == c.Name)?.ExecutionMode == ToolExecutionMode.Sequential);
        // Updates come from tool threads; the lock keeps events in order.
        var gate = new SemaphoreSlim(1);
        var running = new List<Task>();
        for (var i = 0; i < calls.Count; i++)
        {
            var (index, call) = (i, calls[i]);
            await gate.WaitAsync(CancellationToken.None);
            try { await config.Emit(new ToolStarted(call)); } finally { gate.Release(); }
            var (tool, args, failure) = truncated
                ? (null, null, ToolResult.Error($"Tool call \"{call.Name}\" was not executed: the response hit the output token limit, so its arguments may be truncated. Re-issue the tool call with complete arguments."))
                : await Prepare(ctx.Tools, call, config, ct);
            if (failure is not null) { await gate.WaitAsync(CancellationToken.None); try { await Finish(index, failure, 0); } finally { gate.Release(); } }
            else
            {
                var task = Task.Run(async () =>
                {
                    var sw = Stopwatch.StartNew();
                    var result = await Execute(tool!, call, args!, p =>
                    {
                        gate.Wait(CancellationToken.None);
                        try { config.Emit(new ToolUpdated(call, p)).GetAwaiter().GetResult(); } finally { gate.Release(); }
                    }, config, ct);
                    await gate.WaitAsync(CancellationToken.None);
                    try { await Finish(index, result, sw.ElapsedMilliseconds); } finally { gate.Release(); }
                }, CancellationToken.None);
                if (sequential) await task; else running.Add(task);
            }
            if (sequential) await Publish(index);
        }
        await Task.WhenAll(running);
        if (!sequential) for (var i = 0; i < calls.Count; i++) await Publish(i);
        return (messages, done.All(d => d.Result.Terminate));
    }

    static async Task<(AgentTool?, JsonObject?, ToolResult?)> Prepare(IReadOnlyList<AgentTool> tools, ToolCall call, AgentLoopConfig config, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return (null, null, ToolResult.Error("Operation aborted"));
        var tool = tools.FirstOrDefault(t => t.Name == call.Name);
        if (tool is null) return (null, null, ToolResult.Error(config.MissingToolError?.Invoke(call.Name) ?? $"Tool {call.Name} not found"));
        try
        {
            if (call.ArgumentsError is { } bad) return (null, null, ToolResult.Error(bad));
            var (args, errors) = Schema.ValidateArguments(tool.Parameters, tool.PrepareArguments((JsonObject)call.Arguments.DeepClone()));
            if (args is null || errors.Count > 0)
                return (null, null, ToolResult.Error($"Validation failed for tool \"{call.Name}\":\n{string.Join("\n", errors.Select(e => "  - " + e))}\n\nReceived arguments:\n{call.Arguments.ToJsonString(Json.Indented)}"));
            if (config.BeforeTool is not null)
            {
                var g = await config.BeforeTool(call, args, ct);
                if (ct.IsCancellationRequested) return (null, null, ToolResult.Error("Operation aborted"));
                if (g.BlockReason is not null) return (null, null, ToolResult.Error(g.BlockReason));
                args = g.Arguments;
            }
            return (tool, args, null);
        }
        catch (Exception e) { return (null, null, ToolResult.Error(e.Message)); }
    }

    static async Task<ToolResult> Execute(AgentTool tool, ToolCall call, JsonObject args, Action<ToolResult> update, AgentLoopConfig config, CancellationToken ct)
    {
        ToolResult result;
        var open = true;
        try
        {
            ct.ThrowIfCancellationRequested();
            // A tool that leaks its callback must not emit updates after its result.
            result = await tool.ExecuteAsync(new(call.Id, args, p => { if (Volatile.Read(ref open)) update(p); }), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { result = ToolResult.Error("Operation aborted"); }
        catch (Exception e) { result = ToolResult.Error(e.Message); }
        finally { Volatile.Write(ref open, false); }
        if (config.AfterTool is null) return result;
        try { return await config.AfterTool(call, args, result, ct); }
        catch (Exception e) { return ToolResult.Error(e.Message); }
    }

    /// <summary>Runs one tool call outside a model turn, for example for codemode, with the same validation and hooks.</summary>
    public static async Task<ToolResult> CallAsync(IReadOnlyList<AgentTool> tools, ToolCall call, Action<ToolResult> update, AgentLoopConfig config, CancellationToken ct)
    {
        var (tool, args, failure) = await Prepare(tools, call, config, ct);
        return failure ?? await Execute(tool!, call, args!, update, config, ct);
    }
}
