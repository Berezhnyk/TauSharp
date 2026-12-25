using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TauSharp.Ai.Apis;

/// <summary>Anthropic Messages, also used by compatible gateways, GitHub Copilot and OpenCode.</summary>
public sealed class AnthropicMessagesApi : IChatApi
{
    public string Id => "anthropic-messages";

    public AssistantStream Stream(Model model, IReadOnlyList<Message> messages, StreamOptions options, CancellationToken ct) =>
        AssistantStream.Run(model, b => RunAsync(b, model, messages, options, ct), ct);

    static async Task RunAsync(ResponseBuilder b, Model model, IReadOnlyList<Message> messages, StreamOptions o, CancellationToken ct)
    {
        var betas = new List<string>();
        var body = BuildBody(model, messages, o, betas);
        var headers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["anthropic-version"] = "2023-06-01" };
        var suppliesAuth = o.Headers?.Keys.Any(k => k.ToLowerInvariant() is "authorization" or "x-api-key" or "cf-aig-authorization") == true;
        if (o.ApiKey is { Length: > 0 } key)
        {
            if (model.Provider == "github-copilot") headers["Authorization"] = "Bearer " + key;
            else headers["x-api-key"] = key;
        }
        else if (!suppliesAuth) ProviderHttp.RequireKey(model, o);
        if (betas.Count > 0) headers["anthropic-beta"] = string.Join(",", betas);
        if (o.SessionId is { } sid && o.CacheRetention != CacheRetention.None && model.Compat("sendSessionAffinityHeaders", model.BaseUrl.Contains("openrouter.ai")))
            headers[model.Compat("sessionAffinityFormat", (string?)null) == "openrouter" || model.BaseUrl.Contains("openrouter.ai") ? "x-session-id" : "x-session-affinity"] = sid;

        var root = model.BaseUrl.TrimEnd('/');
        var url = root.EndsWith("/v1") ? root + "/messages" : root + "/v1/messages";
        using var res = await ProviderHttp.PostAsync(model, url, body, headers, o, ct);

        var kinds = new Dictionary<int, string>();
        var m = b.Message;
        var stopped = false;
        await foreach (var (_, e) in ProviderHttp.ReadJsonSse(model, res, o, ct))
        {
            var index = e.Get("index").Int() ?? 0;
            switch (e.Get("type").Str())
            {
                case "message_start":
                    m.ResponseId = e.Get("message").Get("id").Str();
                    m.ResponseModel = e.Get("message").Get("model").Str();
                    ReadUsage(m.Usage, e.Get("message").Get("usage"));
                    b.Start();
                    break;
                case "content_block_start":
                    var cb = e.Get("content_block");
                    kinds[index] = cb.Get("type").Str() ?? "";
                    b.CloseOpen();
                    if (kinds[index] == "text") b.Text(cb.Get("text").Str());
                    else if (kinds[index] == "thinking") { b.Thinking(cb.Get("thinking").Str()); if (cb.Get("signature").Str() is { Length: > 0 } s0) b.ThinkingSignature(s0); }
                    else if (kinds[index] == "redacted_thinking") b.ThinkingSignature(cb.Get("data").Str() ?? "", redacted: true);
                    else if (kinds[index] == "tool_use")
                    {
                        var call = b.ToolStart(index.ToString(), cb.Get("id").Str() ?? "", cb.Get("name").Str() ?? "");
                        if (cb.Get("input") is JsonObject { Count: > 0 } input) call.Arguments = (JsonObject)input.DeepClone();
                    }
                    break;
                case "content_block_delta":
                    var d = e.Get("delta");
                    switch (d.Get("type").Str())
                    {
                        case "text_delta": b.Text(d.Get("text").Str()); break;
                        case "thinking_delta": b.Thinking(d.Get("thinking").Str()); break;
                        case "signature_delta": b.ThinkingSignature(d.Get("signature").Str() ?? "", append: true); break;
                        case "input_json_delta": b.ToolDelta(index.ToString(), d.Get("partial_json").Str()); break;
                    }
                    break;
                case "content_block_stop":
                    if (kinds.GetValueOrDefault(index) == "tool_use") b.ToolEnd(index.ToString()); else b.CloseOpen();
                    break;
                case "message_delta":
                    if (e.Get("delta").Get("stop_reason").Str() is { } reason)
                    {
                        m.RawStopReason = reason;
                        m.StopReason = reason switch
                        {
                            "end_turn" or "stop_sequence" or "pause_turn" => StopReason.Stop,
                            "max_tokens" => StopReason.Length,
                            "tool_use" => StopReason.ToolUse,
                            "refusal" => throw new ProviderException("The model refused to respond" + (e.Get("delta").Get("stop_details").Get("explanation").Str() is { } x ? ": " + x : "")),
                            "model_context_window_exceeded" => throw new ProviderException("model_context_window_exceeded"),
                            _ => StopReason.Stop,
                        };
                    }
                    ReadUsage(m.Usage, e.Get("usage"));
                    break;
                case "message_stop": stopped = true; break;
                case "error":
                    throw new ProviderException(ProviderHttp.Summarize(e.ToJsonString()));
            }
        }
        if (!stopped && m.StopReason == StopReason.Pending) throw new ProviderException("Provider stream ended before the response was complete");
    }

    static void ReadUsage(Usage u, JsonNode? n)
    {
        if (n is null) return;
        if (n.Get("input_tokens").Num() is { } i) u.Input = (long)i;
        if (n.Get("output_tokens").Num() is { } o) u.Output = (long)o;
        if (n.Get("cache_read_input_tokens").Num() is { } r) u.CacheRead = (long)r;
        if (n.Get("cache_creation_input_tokens").Num() is { } w) u.CacheWrite = (long)w;
        if (n.Get("cache_creation").Get("ephemeral_1h_input_tokens").Num() is { } h) u.CacheWrite1h = (long)h;
        if (n.Get("output_tokens_details").Get("thinking_tokens").Num() is { } t) u.Reasoning = (long)t;
        u.TotalTokens = u.Input + u.Output + u.CacheRead + u.CacheWrite;
    }

    public static JsonObject BuildBody(Model model, IReadOnlyList<Message> messages, StreamOptions o, List<string> betas)
    {
        JsonObject? Cache()
        {
            if (o.CacheRetention == CacheRetention.None) return null;
            var c = new JsonObject { ["type"] = "ephemeral" };
            if (o.CacheRetention == CacheRetention.Long && model.Compat("supportsLongCacheRetention", true)) c["ttl"] = "1h";
            return c;
        }
        var keepUpdates = model.Compat("supportsMidConvoSystemMessages");
        var (system, tools, rest) = Transcript.Resolve(messages, keepUpdates);
        var converted = Convert(MessageTransform.Apply(rest, model, NormalizeId), model.Compat("allowEmptySignature"));

        // The breakpoint on the last user message caches the whole conversation so far.
        if (Cache() is { } cc && converted.LastOrDefault(x => x["role"].Str() == "user")?["content"] is JsonArray { Count: > 0 } last)
            last[^1]!["cache_control"] = cc;

        var body = new JsonObject { ["model"] = model.Id, ["messages"] = new JsonArray([.. converted]), ["stream"] = true };
        if (system.Length > 0)
        {
            var block = new JsonObject { ["type"] = "text", ["text"] = system };
            if (Cache() is { } c) block["cache_control"] = c;
            body["system"] = new JsonArray(block);
        }
        if (tools.Count > 0)
        {
            var eager = model.Compat("supportsEagerToolInputStreaming", true);
            if (!eager) betas.Add("fine-grained-tool-streaming-2025-05-14");
            var arr = new JsonArray();
            foreach (var t in tools)
            {
                var def = new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["input_schema"] = t.Parameters.DeepClone() };
                if (eager) def["eager_input_streaming"] = true;
                arr.Add(def);
            }
            if (model.Compat("supportsCacheControlOnTools", true) && Cache() is { } tc) arr[^1]!["cache_control"] = tc;
            body["tools"] = arr;
            if (o.ToolChoice is { } choice) body["tool_choice"] = new JsonObject { ["type"] = choice };
        }

        var max = o.OutputLimit(model, messages);
        if (model.Reasoning && o.Reasoning != ThinkingLevel.Off)
        {
            if (model.Compat("forceAdaptiveThinking"))
            {
                body["thinking"] = new JsonObject { ["type"] = "adaptive", ["display"] = "summarized" };
                body["output_config"] = new JsonObject { ["effort"] = model.ThinkingLevelMap?.GetValueOrDefault(o.Reasoning.Wire()) ?? (o.Reasoning <= ThinkingLevel.Low ? "low" : o.Reasoning == ThinkingLevel.Medium ? "medium" : "high") };
            }
            else
            {
                var budget = ThinkingLevels.Budget(o.Reasoning, o.ThinkingBudgets);
                if (o.MaxTokens is { } asked) max = Math.Min(asked + budget, model.MaxTokens);
                budget = Math.Min(budget, Math.Max(0, max - 1024));
                if (budget >= 1024)
                {
                    body["thinking"] = new JsonObject { ["type"] = "enabled", ["budget_tokens"] = budget };
                    betas.Add("interleaved-thinking-2025-05-14");
                }
            }
        }
        else
        {
            if (model.Reasoning && model.CanDisableThinking) body["thinking"] = new JsonObject { ["type"] = "disabled" };
            if (o.Temperature is { } temp && model.Compat("supportsTemperature", true)) body["temperature"] = temp;
        }
        body["max_tokens"] = max;
        return body;
    }

    static string NormalizeId(string id)
    {
        var s = Regex.Replace(id, "[^a-zA-Z0-9_-]", "_");
        return s.Length > 64 ? s[..64] : s;
    }

    static JsonNode Block(ContentBlock c) => c is ImageContent i
        ? new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = i.MimeType, ["data"] = i.Data } }
        : new JsonObject { ["type"] = "text", ["text"] = ((TextContent)c).Text };

    static JsonArray Blocks(IEnumerable<ContentBlock> content) =>
        new(content.Where(c => c is ImageContent || c is TextContent { Text: var t } && !string.IsNullOrWhiteSpace(t)).Select(Block).ToArray());

    static List<JsonObject> Convert(List<Message> messages, bool allowEmptySignature)
    {
        var r = new List<JsonObject>();
        for (var i = 0; i < messages.Count; i++)
        {
            switch (messages[i])
            {
                case SystemMessage s:
                    r.Add(new JsonObject { ["role"] = "system", ["content"] = Transcript.RenderUpdate(s) });
                    break;
                case UserMessage u:
                    if (Blocks(u.Content) is { Count: > 0 } ub) r.Add(new JsonObject { ["role"] = "user", ["content"] = ub });
                    break;
                case AssistantMessage a:
                    var blocks = new JsonArray();
                    foreach (var c in a.Content)
                        switch (c)
                        {
                            case TextContent t when !string.IsNullOrWhiteSpace(t.Text): blocks.Add(Block(t)); break;
                            case ThinkingContent { Redacted: true } th: blocks.Add(new JsonObject { ["type"] = "redacted_thinking", ["data"] = th.ThinkingSignature }); break;
                            case ThinkingContent th when !string.IsNullOrEmpty(th.ThinkingSignature) || allowEmptySignature:
                                blocks.Add(new JsonObject { ["type"] = "thinking", ["thinking"] = th.Thinking, ["signature"] = th.ThinkingSignature ?? "" }); break;
                            // An unsigned block (interrupted stream) cannot be replayed as thinking.
                            case ThinkingContent th when !string.IsNullOrWhiteSpace(th.Thinking): blocks.Add(new JsonObject { ["type"] = "text", ["text"] = th.Thinking }); break;
                            case ToolCall tc: blocks.Add(new JsonObject { ["type"] = "tool_use", ["id"] = tc.Id, ["name"] = tc.Name, ["input"] = tc.Arguments.DeepClone() }); break;
                        }
                    if (blocks.Count > 0) r.Add(new JsonObject { ["role"] = "assistant", ["content"] = blocks });
                    break;
                case ToolResultMessage:
                    // All results of one turn go into a single user message. Error results may not carry images.
                    var results = new JsonArray();
                    var after = new List<JsonNode>();
                    for (; i < messages.Count && messages[i] is ToolResultMessage t; i++)
                    {
                        var content = t.Content;
                        if (t.IsError && content.Any(c => c is ImageContent))
                        {
                            after.Add(Block(new TextContent($"Images from the error result of tool call {t.ToolCallId} ({t.ToolName}):")));
                            after.AddRange(content.Where(c => c is ImageContent).Select(Block));
                            content = [.. content.Where(c => c is not ImageContent), new TextContent("(image attached below)")];
                        }
                        var inner = Blocks(content);
                        if (inner.Count == 0) inner.Add(Block(new TextContent("(no tool output)")));
                        var tr = new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = t.ToolCallId, ["content"] = inner };
                        if (t.IsError) tr["is_error"] = true;
                        results.Add(tr);
                    }
                    i--;
                    foreach (var n in after) results.Add(n);
                    r.Add(new JsonObject { ["role"] = "user", ["content"] = results });
                    break;
            }
        }
        return r;
    }
}
