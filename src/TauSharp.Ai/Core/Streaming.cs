using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace TauSharp.Ai;

/// <summary>Streaming events. <see cref="Type"/> values match pi's wire names; <c>Partial</c> is the live message.</summary>
public abstract record AssistantEvent([property: JsonPropertyOrder(-1)] string Type, [property: JsonIgnore] AssistantMessage Partial);
public sealed record StreamStart(AssistantMessage P) : AssistantEvent("start", P);
public sealed record BlockStart(string T, int ContentIndex, AssistantMessage P) : AssistantEvent(T, P);
public sealed record BlockDelta(string T, int ContentIndex, string Delta, AssistantMessage P) : AssistantEvent(T, P);
public sealed record BlockEnd(string T, int ContentIndex, ContentBlock Block, AssistantMessage P) : AssistantEvent(T, P);
public sealed record StreamDone(AssistantMessage P) : AssistantEvent(P.StopReason is StopReason.Error or StopReason.Aborted ? "error" : "done", P);

/// <summary>A running response: enumerate the events once, and await <see cref="Result"/> for the final message. Never throws for provider failures.</summary>
public sealed class AssistantStream(IAsyncEnumerable<AssistantEvent> events, Task<AssistantMessage> result) : IAsyncEnumerable<AssistantEvent>
{
    public Task<AssistantMessage> Result => result;
    public IAsyncEnumerator<AssistantEvent> GetAsyncEnumerator(CancellationToken ct = default) => events.GetAsyncEnumerator(ct);

    /// <summary>A stream that is opened asynchronously, for example after resolving credentials. Failures to open become an error message.</summary>
    public static AssistantStream Defer(Model model, Func<Task<AssistantStream>> open, CancellationToken ct)
    {
        var inner = Task.Run(async () =>
        {
            try { return await open().ConfigureAwait(false); }
            catch (Exception ex) { return Run(model, _ => Task.FromException(ex), ct); }
        }, CancellationToken.None);
        return new AssistantStream(Forward(inner), Result(inner));
        static async Task<AssistantMessage> Result(Task<AssistantStream> s) => await (await s.ConfigureAwait(false)).Result.ConfigureAwait(false);
        static async IAsyncEnumerable<AssistantEvent> Forward(Task<AssistantStream> s)
        {
            await foreach (var e in (await s.ConfigureAwait(false)).ConfigureAwait(false)) yield return e;
        }
    }

    /// <summary>Runs a producer in the background and turns its exceptions into an <c>error</c>/<c>aborted</c> message.</summary>
    public static AssistantStream Run(Model model, Func<ResponseBuilder, Task> producer, CancellationToken ct)
    {
        var channel = Channel.CreateUnbounded<AssistantEvent>(new UnboundedChannelOptions { SingleReader = true });
        var builder = new ResponseBuilder(model, e => channel.Writer.TryWrite(e));
        var task = Task.Run(async () =>
        {
            var sw = Stopwatch.StartNew();
            var m = builder.Message;
            try
            {
                await producer(builder).ConfigureAwait(false);
                builder.CloseBlocks();
                if (m.StopReason == StopReason.Pending) m.StopReason = m.ToolCalls.Any() ? StopReason.ToolUse : StopReason.Stop;
            }
            catch (Exception ex)
            {
                try { builder.CloseBlocks(); } catch { /* keep the original failure */ }
                m.StopReason = ct.IsCancellationRequested ? StopReason.Aborted : StopReason.Error;
                m.ErrorMessage = ct.IsCancellationRequested ? "Request was aborted" : ProviderErrors.Describe(ex);
            }
            m.DurationMs = sw.ElapsedMilliseconds;
            model.ApplyCost(m.Usage);
            channel.Writer.TryWrite(new StreamDone(m));
            channel.Writer.Complete();
            return m;
        }, CancellationToken.None);
        return new AssistantStream(channel.Reader.ReadAllAsync(CancellationToken.None), task);
    }
}

/// <summary>
/// Assembles an assistant message from provider deltas and emits the matching events. Adapters only call
/// <see cref="Text"/>, <see cref="Thinking"/> and the tool-call methods; block starts and ends are derived.
/// </summary>
public sealed class ResponseBuilder(Model model, Action<AssistantEvent> emit)
{
    sealed class OpenTool { public required ToolCall Call; public int Index; public StringBuilder Json = new(); public bool Closed; public int LastParsed; }

    readonly Dictionary<string, OpenTool> _tools = [];
    int _open = -1; // index of the open text or thinking block
    bool _started;

    public Model Model => model;
    public AssistantMessage Message { get; } = new() { Api = model.Api, Provider = model.Provider, Model = model.Id };

    public void Start() { if (_started) return; _started = true; emit(new StreamStart(Message)); }

    T Current<T>(string start) where T : ContentBlock, new()
    {
        Start();
        if (_open >= 0 && Message.Content[_open] is T t) return t;
        CloseOpen();
        t = new T();
        Message.Content.Add(t);
        _open = Message.Content.Count - 1;
        emit(new BlockStart(start, _open, Message));
        return t;
    }

    public void Text(string? delta)
    {
        if (string.IsNullOrEmpty(delta)) return;
        Current<TextContent>("text_start").Append(delta);
        emit(new BlockDelta("text_delta", _open, delta, Message));
    }

    public void TextSignature(string? signature)
    {
        if (signature is not null && Message.Content.OfType<TextContent>().LastOrDefault() is { } t) t.TextSignature = signature;
    }

    public void Thinking(string? delta)
    {
        if (string.IsNullOrEmpty(delta)) return;
        Current<ThinkingContent>("thinking_start").Append(delta);
        emit(new BlockDelta("thinking_delta", _open, delta, Message));
    }

    /// <summary>Sets replay data on the current thinking block, creating an empty one if needed.</summary>
    public void ThinkingSignature(string signature, bool append = false, bool redacted = false)
    {
        var t = Current<ThinkingContent>("thinking_start");
        t.ThinkingSignature = append ? t.ThinkingSignature + signature : signature;
        if (redacted) t.Redacted = true;
    }

    /// <summary>Forces the next delta into a new block even if it has the same type.</summary>
    public void CloseOpen()
    {
        if (_open < 0) return;
        var b = Message.Content[_open];
        if (b is TextContent text) text.Finish(); else if (b is ThinkingContent thinking) thinking.Finish();
        emit(new BlockEnd(b is TextContent ? "text_end" : "thinking_end", _open, b, Message));
        _open = -1;
    }

    public ToolCall ToolStart(string key, string id, string name)
    {
        Start();
        CloseOpen();
        var call = new ToolCall { Id = id, Name = name };
        Message.Content.Add(call);
        _tools[key] = new OpenTool { Call = call, Index = Message.Content.Count - 1 };
        emit(new BlockStart("toolcall_start", Message.Content.Count - 1, Message));
        return call;
    }

    public bool HasTool(string key) => _tools.ContainsKey(key);
    public ToolCall? Tool(string key) => _tools.GetValueOrDefault(key)?.Call;
    public string ToolJson(string key) => _tools.GetValueOrDefault(key)?.Json.ToString() ?? "";

    public void ToolDelta(string key, string? json)
    {
        if (string.IsNullOrEmpty(json) || !_tools.TryGetValue(key, out var t) || t.Closed) return;
        t.Json.Append(json);
        // Re-parsing the whole buffer per delta would be quadratic, so large arguments are parsed at growing steps.
        if (t.Json.Length - t.LastParsed >= Math.Max(1, t.LastParsed / 20))
        {
            t.LastParsed = t.Json.Length;
            if (PartialJson.Parse(t.Json.ToString()) is JsonObject o) t.Call.Arguments = o;
        }
        emit(new BlockDelta("toolcall_delta", t.Index, json, Message));
    }

    public void ToolEnd(string key, string? finalJson = null)
    {
        if (!_tools.TryGetValue(key, out var t) || t.Closed) return;
        t.Closed = true;
        var text = finalJson ?? t.Json.ToString();
        if (string.IsNullOrWhiteSpace(text)) { if (finalJson is not null || t.Json.Length > 0 || t.Call.Arguments.Count == 0) t.Call.Arguments = []; }
        else
        {
            JsonNode? node = null;
            try { node = JsonNode.Parse(text); } catch (System.Text.Json.JsonException) { }
            if (node is JsonObject o) t.Call.Arguments = o;
            else
            {
                t.Call.Arguments = [];
                t.Call.ArgumentsError = "Tool arguments were not a valid JSON object: " + (text.Length > 500 ? text[..500] + "…" : text);
            }
        }
        emit(new BlockEnd("toolcall_end", t.Index, t.Call, Message));
    }

    public void CloseBlocks()
    {
        CloseOpen();
        foreach (var k in _tools.Keys.ToList()) ToolEnd(k);
    }

    public void Fail(string message) => throw new ProviderException(message);
}

/// <summary>Best-effort parser for JSON that is still being streamed. Returns what is complete so far.</summary>
public static class PartialJson
{
    public static JsonNode? Parse(string s)
    {
        var i = 0;
        try { return Value(s, ref i); } catch { return null; }
    }

    sealed class End : Exception;

    static void Ws(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

    static JsonNode? Value(string s, ref int i)
    {
        Ws(s, ref i);
        if (i >= s.Length) throw new End();
        switch (s[i])
        {
            case '{':
                i++;
                var o = new JsonObject();
                while (true)
                {
                    Ws(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; Ws(s, ref i); }
                    if (i >= s.Length) return o;
                    if (s[i] == '}') { i++; return o; }
                    if (s[i] != '"') return o;
                    var key = Str(s, ref i, out var done);
                    if (!done) return o;
                    Ws(s, ref i);
                    if (i >= s.Length || s[i] != ':') return o;
                    i++;
                    try { o[key] = Value(s, ref i); } catch (End) { return o; }
                }
            case '[':
                i++;
                var a = new JsonArray();
                while (true)
                {
                    Ws(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; Ws(s, ref i); }
                    if (i >= s.Length) return a;
                    if (s[i] == ']') { i++; return a; }
                    try { a.Add(Value(s, ref i)); } catch (End) { return a; }
                }
            case '"': return Str(s, ref i, out _);
            default:
                var start = i;
                while (i < s.Length && s[i] is not (',' or '}' or ']') && !char.IsWhiteSpace(s[i])) i++;
                var tok = s[start..i];
                if (tok == "true") return true;
                if (tok == "false") return false;
                if (tok == "null") return null;
                if (i >= s.Length) tok = tok.TrimEnd('-', '+', 'e', 'E', '.');
                if (tok.Length == 0 || !(char.IsDigit(tok[0]) || tok[0] == '-')) throw new End();
                return JsonNode.Parse(tok);
        }
    }

    static string Str(string s, ref int i, out bool complete)
    {
        var sb = new StringBuilder();
        i++;
        while (i < s.Length)
        {
            var c = s[i++];
            if (c == '"') { complete = true; return sb.ToString(); }
            if (c != '\\') { sb.Append(c); continue; }
            if (i >= s.Length) break;
            var e = s[i++];
            switch (e)
            {
                case 'n': sb.Append('\n'); break;
                case 't': sb.Append('\t'); break;
                case 'r': sb.Append('\r'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'u':
                    if (i + 4 > s.Length) { i = s.Length; break; }
                    if (int.TryParse(s.AsSpan(i, 4), System.Globalization.NumberStyles.HexNumber, null, out var code)) sb.Append((char)code);
                    i += 4;
                    break;
                default: sb.Append(e); break;
            }
        }
        complete = false;
        return sb.ToString();
    }
}
