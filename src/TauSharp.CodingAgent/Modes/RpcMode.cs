using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TauSharp.Ai;
using TauSharp.Extensibility;
using TauSharp.Tui;

namespace TauSharp.CodingAgent;

/// <summary>Controls a session through JSON lines: commands on the input, responses and events on the output.</summary>
public sealed class RpcMode : IExtensionUI
{
    readonly AgentRuntime _runtime;
    readonly JsonLines _out;
    readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _dialogs = [];
    readonly ConcurrentDictionary<Task, byte> _work = [];
    string? _bashId;

    RpcMode(AgentRuntime runtime, Stream output) => (_runtime, _out) = (runtime, new(output));

    public static async Task RunAsync(AgentRuntime runtime, Stream input, Stream output)
    {
        var m = new RpcMode(runtime, output);
        runtime.UI = m;
        runtime.Subscribe(m.OnEvent);
        await runtime.StartAsync();
        if (runtime.Session.TakeStartNotice() is { } n) Console.Error.WriteLine(n);
        await foreach (var line in ReadLinesAsync(input, runtime.ShutdownRequested))
        {
            if (line.Length == 0) continue;
            var t = m.HandleAsync(line);
            m._work[t] = 0;
            _ = t.ContinueWith(x => m._work.TryRemove(x, out _), TaskScheduler.Default);
            if (!t.IsCompleted) continue;
        }
        foreach (var d in m._dialogs.Values) d.TrySetResult(new() { ["cancelled"] = true });
        // Finish what has been accepted.
        await Task.WhenAll(m._work.Keys);
        await runtime.Session.WaitForIdleAsync();
    }

    // Splits at LF only: other Unicode line separators are valid inside JSON strings.
    static async IAsyncEnumerable<string> ReadLinesAsync(Stream input, Task stop)
    {
        var buffer = new byte[8192]; var line = new List<byte>();
        while (true)
        {
            var read = input.ReadAsync(buffer).AsTask();
            if (await Task.WhenAny(read, stop) == stop) yield break;
            var n = await read;
            if (n == 0) break;
            for (var start = 0; start < n;)
            {
                var i = Array.IndexOf(buffer, (byte)'\n', start, n - start);
                line.AddRange(buffer.AsSpan(start, (i < 0 ? n : i) - start));
                if (i < 0) break;
                yield return Text(line); line.Clear(); start = i + 1;
            }
        }
        if (line.Count > 0) yield return Text(line);
        static string Text(List<byte> l) => Encoding.UTF8.GetString(l.ToArray()).TrimEnd('\r').TrimStart('\uFEFF');
    }

    void OnEvent(ExtensionEvent e)
    {
        switch (e)
        {
            case BashOutputEvent b: { var o = new JsonObject { ["type"] = "bash_execution_update", ["delta"] = b.Chunk }; if (_bashId is { } id) o["id"] = id; _out.Write(o); break; }
            case NoticeEvent n: Request("notify", o => { o["message"] = n.Message; o["notifyType"] = n.Level.ToString().ToLowerInvariant(); }); break;
            default: if (EventJson.Convert(e) is { } r) _out.Write(r); break;
        }
    }

    async Task HandleAsync(string line)
    {
        JsonObject c;
        try { c = JsonNode.Parse(line) as JsonObject ?? throw new JsonException("expected an object"); }
        catch (JsonException e) { Respond(null, "parse", error: "Failed to parse command: " + e.Message); return; }
        var id = c["id"].Str(); var type = c["type"].Str() ?? "";
        if (type == "extension_ui_response") { if (id is not null && _dialogs.TryRemove(id, out var d)) d.TrySetResult(c); return; }
        try { await ExecuteAsync(c, type, id); }
        catch (Exception e) { Respond(id, type, error: e.Message); }
    }

    void Respond(string? id, string command, JsonNode? data = null, string? error = null, bool nullData = false)
    {
        var o = new JsonObject();
        if (id is not null) o["id"] = id;
        o["type"] = "response"; o["command"] = command; o["success"] = error is null;
        if (data is not null || nullData) o["data"] = data;
        if (error is not null) o["error"] = error;
        _out.Write(o);
    }

    static string Need(JsonObject c, string name) => c[name].Str() ?? throw new ArgumentException($"Missing \"{name}\"");
    static IReadOnlyList<ImageContent> Images(JsonObject c) => (c["images"] as JsonArray)?.Select(i => new ImageContent(i.Get("data").Str() ?? "", i.Get("mimeType").Str() ?? "image/png")).ToList() ?? [];
    static JsonNode? ModelJson(Model? m) => Json.ToNode(m);

    async Task ExecuteAsync(JsonObject c, string type, string? id)
    {
        var s = _runtime.Session;
        void Ok(JsonNode? data = null) => Respond(id, type, data);
        void Cancelled(bool done, JsonObject? extra = null) { var o = extra ?? []; o["cancelled"] = !done; Ok(o); }
        switch (type)
        {
            case "prompt":
                var responded = false;
                try
                {
                    MessageDelivery? behavior = c["streamingBehavior"].Str() switch { "steer" => MessageDelivery.Steer, "followUp" => MessageDelivery.FollowUp, null => null, var x => throw new ArgumentException($"Unknown streamingBehavior: {x}") };
                    await s.SubmitAsync(Need(c, "message"), Images(c), behavior, "rpc", d => { responded = true; Ok(new JsonObject { ["disposition"] = d.ToString().ToLowerInvariant() }); });
                }
                catch (Exception e) when (responded) { s.Notice(e.Message, NotifyLevel.Error); }
                break;
            case "steer" or "follow_up":
                Ok(new JsonObject { ["disposition"] = await s.QueueAsync(Need(c, "message"), Images(c), type == "steer" ? MessageDelivery.Steer : MessageDelivery.FollowUp, "rpc") ? "queued" : "handled" });
                break;
            case "abort": await s.AbortAsync(); Ok(); break;
            case "clear_queue": var (a, b) = s.ClearQueue(); Ok(new JsonObject { ["steering"] = Json.ToNode(a), ["followUp"] = Json.ToNode(b) }); break;
            case "new_session": Cancelled(await _runtime.NewSessionAsync(c["parentSession"].Str())); break;
            case "get_state":
                var state = new JsonObject
                {
                    ["model"] = ModelJson(s.Model), ["thinkingLevel"] = s.ThinkingLevel.Wire(), ["isStreaming"] = s.IsStreaming, ["isCompacting"] = s.IsCompacting, ["steeringMode"] = s.Settings.Str("steeringMode", "one-at-a-time"), ["followUpMode"] = s.Settings.Str("followUpMode", "one-at-a-time"),
                    ["sessionFile"] = s.SessionFile, ["sessionId"] = s.SessionId, ["sessionName"] = s.Name, ["autoCompactionEnabled"] = s.Settings.Compaction(s.Model).Enabled, ["messageCount"] = s.Messages.Count, ["pendingMessageCount"] = s.PendingCount,
                };
                foreach (var k in new[] { "model", "sessionFile", "sessionName" }) if (state[k] is null) state.Remove(k);
                Ok(state); break;
            case "get_messages": Ok(new JsonObject { ["messages"] = new JsonArray([.. s.Messages.Select(EventJson.Message)]) }); break;
            case "set_model":
                var (provider, modelId) = (Need(c, "provider"), Need(c, "modelId"));
                var model = s.Services.Models.Find(provider, modelId) ?? throw new ArgumentException($"Model not found: {provider}/{modelId}");
                await s.SetModelAsync(model); Ok(ModelJson(model)); break;
            case "cycle_model":
                if (await s.CycleModelAsync() is { } next) Ok(new JsonObject { ["model"] = ModelJson(next), ["thinkingLevel"] = s.ThinkingLevel.Wire(), ["isScoped"] = s.ScopedModels.Count > 0 }); else Respond(id, type, nullData: true);
                break;
            case "get_available_models": Ok(new JsonObject { ["models"] = new JsonArray([.. s.Services.Models.Available.Select(ModelJson)]) }); break;
            case "set_thinking_level": s.ThinkingLevel = ThinkingLevels.TryParse(Need(c, "level"), out var l) ? l : throw new ArgumentException($"Unknown thinking level: {c["level"]}"); Ok(); break;
            case "cycle_thinking_level": if (s.CycleThinking() is { } level) Ok(new JsonObject { ["level"] = level.Wire() }); else Respond(id, type, nullData: true); break;
            case "get_available_thinking_levels": Ok(new JsonObject { ["levels"] = new JsonArray([.. (s.Model?.SupportedThinkingLevels ?? [ThinkingLevel.Off]).Select(x => (JsonNode?)x.Wire())]) }); break;
            case "set_steering_mode" or "set_follow_up_mode":
                var mode = Need(c, "mode"); if (mode is not ("all" or "one-at-a-time")) throw new ArgumentException($"Unknown mode: {mode}");
                s.Settings.Set(type == "set_steering_mode" ? "steeringMode" : "followUpMode", mode); Ok(); break;
            case "compact": Ok(EventJson.Compaction(await s.CompactAsync(c["customInstructions"].Str()))); break;
            case "set_auto_compaction": s.Settings.Set("compaction.enabled", c["enabled"].Bool() ?? throw new ArgumentException("Missing \"enabled\"")); Ok(); break;
            case "set_auto_retry": s.Settings.Set("retry.enabled", c["enabled"].Bool() ?? throw new ArgumentException("Missing \"enabled\"")); Ok(); break;
            case "abort_retry": s.AbortRetry(); Ok(); break;
            case "bash":
                _bashId = id;
                try
                {
                    var r = await s.ExecuteBashAsync(Need(c, "command"), c["excludeFromContext"].Bool() ?? false);
                    var o = new JsonObject { ["output"] = r.Output, ["exitCode"] = r.ExitCode, ["cancelled"] = r.Cancelled, ["truncated"] = r.Truncated };
                    if (r.FullOutputPath is { } p) o["fullOutputPath"] = p;
                    Ok(o);
                }
                finally { _bashId = null; }
                break;
            case "abort_bash": s.AbortBash(); Ok(); break;
            case "get_session_stats":
                var x1 = s.Stats(); var u = x1.Usage;
                var stats = new JsonObject
                {
                    ["sessionFile"] = s.SessionFile, ["sessionId"] = s.SessionId, ["userMessages"] = x1.UserMessages, ["assistantMessages"] = x1.AssistantMessages, ["toolCalls"] = x1.ToolCalls, ["toolResults"] = x1.ToolResults, ["totalMessages"] = x1.TotalMessages,
                    ["tokens"] = new JsonObject { ["input"] = u.Input, ["output"] = u.Output, ["cacheRead"] = u.CacheRead, ["cacheWrite"] = u.CacheWrite, ["total"] = u.Input + u.Output + u.CacheRead + u.CacheWrite }, ["cost"] = u.Cost.Total,
                };
                if (s.GetContextUsage() is { } cu) stats["contextUsage"] = new JsonObject { ["tokens"] = cu.Tokens, ["contextWindow"] = cu.ContextWindow, ["percent"] = cu.Percent };
                Ok(stats); break;
            case "export_html": Ok(new JsonObject { ["path"] = SessionExport.Write(s, c["outputPath"].Str(), ExportFormat.WebPage) }); break;
            case "switch_session": Cancelled(await _runtime.SwitchSessionAsync(Need(c, "sessionPath"))); break;
            case "fork": { var done = await _runtime.ForkAsync(Need(c, "entryId")); Cancelled(done, done ? new() { ["text"] = _runtime.ForkedText } : null); break; }
            case "clone": Cancelled(await _runtime.CloneAsync()); break;
            case "get_fork_messages": Ok(new JsonObject { ["messages"] = new JsonArray([.. s.UserMessages.Select(m => new JsonObject { ["entryId"] = m.Id, ["text"] = m.Text })]) }); break;
            case "get_entries":
                var entries = s.Store.Entries.AsEnumerable();
                if (c["since"].Str() is { } since) entries = s.Store.Find(since) is null ? throw new ArgumentException($"Entry not found: {since}") : entries.SkipWhile(e => e.Id != since).Skip(1);
                Ok(new JsonObject { ["entries"] = new JsonArray([.. entries.Select(e => e.Raw.DeepClone())]), ["leafId"] = s.Store.LeafId }); break;
            case "get_tree": Ok(new JsonObject { ["tree"] = new JsonArray([.. s.Store.Tree().Select(Node)]), ["leafId"] = s.Store.LeafId }); break;
            case "get_last_assistant_text": Ok(new JsonObject { ["text"] = s.LastAssistantText }); break;
            case "set_session_name": s.Name = Need(c, "name").Trim() is { Length: > 0 } n ? n : throw new ArgumentException("Session name cannot be empty"); Ok(); break;
            case "get_commands":
                Ok(new JsonObject { ["commands"] = new JsonArray([.. s.Commands.Select(k =>
                {
                    var o = new JsonObject { ["name"] = k.Name, ["description"] = k.Description, ["source"] = k.Source, ["sourceInfo"] = new JsonObject { ["path"] = k.Path ?? "builtin" } };
                    if (Source(s, k) is { } src) { o["sourceInfo"]!["scope"] = src.Scope == "command line" ? "temporary" : src.Scope; o["sourceInfo"]!["origin"] = src.Package is null ? "top-level" : "package"; o["sourceInfo"]!["source"] = src.Package ?? "local"; }
                    return o;
                })]) }); break;
            default: throw new ArgumentException($"Unknown command: {type}");
        }
    }

    static ResourceSource? Source(AgentSession s, CommandInfo k) => k.Source switch { "prompt" => s.Resources.Prompts.FirstOrDefault(p => p.Name == k.Name)?.Source, "skill" => s.Resources.Skills.FirstOrDefault(p => "skill:" + p.Name == k.Name)?.Source, _ => s.Extensions.Commands.GetValueOrDefault(k.Name)?.Extension.Factory.Source };

    static JsonNode Node(SessionTreeNode n)
    {
        var o = new JsonObject { ["entry"] = n.Entry.Raw.DeepClone(), ["children"] = new JsonArray([.. n.Children.Select(Node)]) };
        if (n.Label is not null) o["label"] = n.Label;
        return o;
    }

    // ---- Extension UI ----

    string Request(string method, Action<JsonObject> fill, string? id = null)
    {
        id ??= Guid.NewGuid().ToString();
        var o = new JsonObject { ["type"] = "extension_ui_request", ["id"] = id, ["method"] = method };
        fill(o); _out.Write(o);
        return id;
    }

    async Task<JsonObject?> AskAsync(string method, DialogOptions? d, Action<JsonObject> fill)
    {
        var id = Guid.NewGuid().ToString(); var t = _dialogs[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var c = CancellationTokenSource.CreateLinkedTokenSource(d?.Cancel ?? default);
        if (d?.Timeout is { } time) c.CancelAfter(time);
        using var _ = c.Token.Register(() => t.TrySetResult(new() { ["cancelled"] = true }));
        Request(method, o => { fill(o); if (d?.Timeout is { } x) o["timeout"] = (long)x.TotalMilliseconds; }, id);
        var r = await t.Task;
        _dialogs.TryRemove(id, out var _2);
        return r["cancelled"].Bool() == true ? null : r;
    }

    public async Task<string?> SelectAsync(string title, IReadOnlyList<string> options, DialogOptions? d) => (await AskAsync("select", d, o => { o["title"] = title; o["options"] = Json.ToNode(options); }))?["value"].Str();
    public async Task<bool> ConfirmAsync(string title, string message, DialogOptions? d) => (await AskAsync("confirm", d, o => { o["title"] = title; o["message"] = message; }))?["confirmed"].Bool() ?? false;
    public async Task<string?> InputAsync(string title, string? placeholder, DialogOptions? d, bool secret) => (await AskAsync("input", d, o => { o["title"] = title; if (placeholder is not null) o["placeholder"] = placeholder; if (secret) o["secret"] = true; }))?["value"].Str();
    public async Task<string?> EditorAsync(string title, string? prefill, DialogOptions? d) => (await AskAsync("editor", d, o => { o["title"] = title; if (prefill is not null) o["prefill"] = prefill; }))?["value"].Str();
    public void Notify(string message, NotifyLevel level) => Request("notify", o => { o["message"] = message; o["notifyType"] = level.ToString().ToLowerInvariant(); });
    public void SetStatus(string key, string? text) => Request("setStatus", o => { o["statusKey"] = key; if (text is not null) o["statusText"] = text; });
    public void SetWidget(string key, IReadOnlyList<string>? lines, WidgetPlacement p) => Request("setWidget", o => { o["widgetKey"] = key; if (lines is not null) o["widgetLines"] = Json.ToNode(lines); o["widgetPlacement"] = p == WidgetPlacement.AboveEditor ? "aboveEditor" : "belowEditor"; });
    public void SetTitle(string title) => Request("setTitle", o => o["title"] = title);
    public string EditorText { get => ""; set => Request("set_editor_text", o => o["text"] = value); }
    public void SetWorkingMessage(string? message) { }
    public bool OpenUrl(string url) => false;
    public ITheme Theme { get; } = Plain();
    static Theme Plain() { var t = TauSharp.CodingAgent.Theme.Copy(TauSharp.CodingAgent.Theme.Dark); t.Enabled = false; return t; }
    public Task<T?> CustomAsync<T>(Func<ITheme, Action<T?>, IFocusable> factory, bool overlay) => Task.FromResult<T?>(default);
    public void SetWidget(string key, Func<ITheme, IComponent> factory, WidgetPlacement p) { }
    public void SetFooter(Func<ITheme, IComponent>? f) { }
    public void SetHeader(Func<ITheme, IComponent>? f) { }
    public void RequestRender() { }
}
