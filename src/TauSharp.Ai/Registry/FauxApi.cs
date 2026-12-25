using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace TauSharp.Ai;

/// <summary>A scripted model for tests and demos. Queue replies with <see cref="Reply(string)"/> or compute them from the request.</summary>
public sealed class FauxApi : IChatApi
{
    public const string ApiId = "faux";
    public string Id => ApiId;
    readonly ConcurrentQueue<Func<IReadOnlyList<Message>, StreamOptions, AssistantMessage>> _replies = [];
    /// <summary>The transcript of every request so far.</summary>
    public ConcurrentQueue<IReadOnlyList<Message>> Requests { get; } = [];
    public TimeSpan DeltaDelay { get; set; }

    public static Model Model(string id = "faux-1", bool reasoning = false, int contextWindow = 100_000) =>
        new() { Id = id, Name = id, Api = ApiId, Provider = "faux", BaseUrl = "http://faux", Reasoning = reasoning, ContextWindow = contextWindow, MaxTokens = 4096, Input = ["text", "image"] };
    public static ProviderDefinition Provider(params Model[] models) =>
        new() { Id = "faux", Name = "Faux", Models = models.Length > 0 ? models : [Model()], ResolveAuth = _ => new("faux-key", Source: "faux") };

    public FauxApi Reply(Func<IReadOnlyList<Message>, StreamOptions, AssistantMessage> reply) { _replies.Enqueue(reply); return this; }
    public FauxApi Reply(string text) => Reply((_, _) => Message(new TextContent(text)));
    public FauxApi Call(string tool, JsonObject args, string? id = null) => Reply((_, _) => Message(new ToolCall { Id = id ?? "call_" + Guid.NewGuid().ToString("N")[..8], Name = tool, Arguments = args }));
    public FauxApi Fail(string error) => Reply((_, _) => new AssistantMessage { StopReason = StopReason.Error, ErrorMessage = error });
    public static AssistantMessage Message(params ContentBlock[] content) => new() { Content = [.. content] };

    public AssistantStream Stream(Model model, IReadOnlyList<Message> messages, StreamOptions options, CancellationToken ct) => AssistantStream.Run(model, async b =>
    {
        Requests.Enqueue(messages.ToList());
        var reply = _replies.TryDequeue(out var f) ? f(messages, options) : Message(new TextContent("(no scripted reply)"));
        b.Start();
        foreach (var (c, i) in reply.Content.Select((c, i) => (c, i)))
        {
            ct.ThrowIfCancellationRequested();
            switch (c)
            {
                case TextContent t: foreach (var part in Chunks(t.Text)) { if (DeltaDelay > TimeSpan.Zero) await Task.Delay(DeltaDelay, ct); b.Text(part); } b.CloseOpen(); break;
                case ThinkingContent t: foreach (var part in Chunks(t.Thinking)) { if (DeltaDelay > TimeSpan.Zero) await Task.Delay(DeltaDelay, ct); b.Thinking(part); } b.CloseOpen(); break;
                case ToolCall t: b.ToolStart(i.ToString(), t.Id, t.Name); b.ToolDelta(i.ToString(), t.Arguments.ToJsonString()); b.ToolEnd(i.ToString()); break;
            }
        }
        var u = b.Message.Usage;
        u.Input = reply.Usage.Input > 0 ? reply.Usage.Input : messages.Sum(m => (long)TokenEstimate.Of(m));
        u.Output = reply.Usage.Output > 0 ? reply.Usage.Output : TokenEstimate.Of(reply);
        u.TotalTokens = u.Input + u.Output;
        if (reply.ErrorMessage is { } e) b.Fail(e);
        if (reply.StopReason != StopReason.Pending) b.Message.StopReason = reply.StopReason;
    }, ct);

    static IEnumerable<string> Chunks(string s) => s.Chunk(12).Select(c => new string(c));
}
