using System.Text;
using System.Text.Json.Nodes;

namespace TauSharp.Ai.Apis;

/// <summary>OpenAI Responses. Subclasses only change the endpoint and a few request fields.</summary>
public class OpenAIResponsesApi : IChatApi
{
    public virtual string Id => "openai-responses";

    protected virtual string Url(Model model, StreamOptions o) => model.BaseUrl.TrimEnd('/') + "/responses";
    protected virtual string ModelName(Model model, StreamOptions o) => model.Id;
    protected virtual void Headers(Dictionary<string, string?> h, Model model, StreamOptions o)
    {
        h["Authorization"] = "Bearer " + ProviderHttp.RequireKey(model, o);
        if (o.SessionId is not { } sid || o.CacheRetention == CacheRetention.None) return;
        var format = model.Compat("sessionAffinityFormat", model.BaseUrl.Contains("openrouter.ai") ? "openrouter" : "openai");
        if (format == "openrouter") { h["x-session-id"] = sid; return; }
        h["x-client-request-id"] = sid;
        if (format == "openai") h["session-id"] = sid;
    }
    protected virtual void Adjust(JsonObject body, Model model, StreamOptions o) { }

    public AssistantStream Stream(Model model, IReadOnlyList<Message> messages, StreamOptions options, CancellationToken ct) =>
        AssistantStream.Run(model, b => RunAsync(b, model, messages, options, ct), ct);

    async Task RunAsync(ResponseBuilder b, Model model, IReadOnlyList<Message> messages, StreamOptions o, CancellationToken ct)
    {
        var headers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (o.Headers?.Keys.Any(k => k.Equals("cf-aig-authorization", StringComparison.OrdinalIgnoreCase)) != true) Headers(headers, model, o);
        var body = BuildBody(model, messages, o);
        using var res = await ProviderHttp.PostAsync(model, Url(model, o), body, headers, o, ct);
        var m = b.Message;
        var finished = false;
        await foreach (var (_, e) in ProviderHttp.ReadJsonSse(model, res, o, ct))
        {
            var item = e.Get("item");
            var key = e.Get("output_index").Int()?.ToString() ?? item.Get("id").Str() ?? "0";
            switch (e.Get("type").Str())
            {
                case "response.created": m.ResponseId = e.Get("response").Get("id").Str(); b.Start(); break;
                case "response.output_item.added":
                    b.CloseOpen();
                    if (item.Get("type").Str() == "function_call") { b.ToolStart(key, CallId(item), item.Get("name").Str() ?? ""); b.ToolDelta(key, item.Get("arguments").Str()); }
                    break;
                case "response.reasoning_summary_part.added":
                    if (m.Content.LastOrDefault() is ThinkingContent { Thinking.Length: > 0 }) b.Thinking("\n\n");
                    break;
                case "response.reasoning_summary_text.delta" or "response.reasoning_text.delta": b.Thinking(e.Get("delta").Str()); break;
                case "response.output_text.delta" or "response.refusal.delta": b.Text(e.Get("delta").Str()); break;
                case "response.function_call_arguments.delta": b.ToolDelta(key, e.Get("delta").Str()); break;
                case "response.output_item.done":
                    switch (item.Get("type").Str())
                    {
                        // The whole reasoning item, with its encrypted content, is what later requests replay.
                        case "reasoning": b.ThinkingSignature(item!.ToJsonString()); b.CloseOpen(); break;
                        case "message":
                            b.TextSignature(new JsonObject { ["v"] = 1, ["id"] = item.Get("id").Str(), ["phase"] = item.Get("phase").Str() }.ToJsonString());
                            b.CloseOpen();
                            break;
                        case "function_call":
                            if (!b.HasTool(key)) b.ToolStart(key, CallId(item), item.Get("name").Str() ?? "");
                            b.ToolEnd(key, item.Get("arguments").Str());
                            break;
                    }
                    break;
                case "response.completed" or "response.incomplete" or "response.done":
                    finished = true;
                    var r = e.Get("response");
                    m.ResponseId = r.Get("id").Str() ?? m.ResponseId;
                    m.ResponseModel = r.Get("model").Str();
                    var u = r.Get("usage");
                    m.Usage.CacheRead = u.Get("input_tokens_details").Get("cached_tokens").Long();
                    m.Usage.CacheWrite = u.Get("input_tokens_details").Get("cache_write_tokens").Long();
                    m.Usage.Input = Math.Max(0, u.Get("input_tokens").Long() - m.Usage.CacheRead - m.Usage.CacheWrite);
                    m.Usage.Output = u.Get("output_tokens").Long();
                    m.Usage.Reasoning = u.Get("output_tokens_details").Get("reasoning_tokens").Long();
                    m.Usage.TotalTokens = u.Get("total_tokens").Long();
                    var reason = r.Get("incomplete_details").Get("reason").Str();
                    m.RawStopReason = reason ?? r.Get("status").Str();
                    if (reason == "content_filter") throw new ProviderException("Provider stopped the response: content_filter");
                    m.StopReason = r.Get("status").Str() == "incomplete" ? StopReason.Length : m.ToolCalls.Any() ? StopReason.ToolUse : StopReason.Stop;
                    break;
                case "response.failed":
                    throw new ProviderException(ProviderHttp.Summarize(new JsonObject { ["error"] = e.Get("response").Get("error")?.DeepClone() ?? "Response failed" }.ToJsonString()));
                case "error": throw new ProviderException(ProviderHttp.Summarize(e.ToJsonString()));
            }
            if (finished) break;
        }
        if (!finished) throw new ProviderException("Provider stream ended before the response was complete");
    }

    // Both ids are needed to replay a call, so they are joined into one.
    static string CallId(JsonNode? item) => item.Get("id").Str() is { Length: > 0 } id ? $"{item.Get("call_id").Str()}|{id}" : item.Get("call_id").Str() ?? "";

    public JsonObject BuildBody(Model model, IReadOnlyList<Message> messages, StreamOptions o)
    {
        var (system, tools, rest) = Transcript.Resolve(messages, model.Compat("supportsMidConvoSystemMessages"));
        var body = new JsonObject
        {
            ["model"] = ModelName(model, o), ["input"] = Convert(model, system, MessageTransform.Apply(rest, model, id => id)), ["stream"] = true, ["store"] = false,
        };
        if (o.CacheRetention != CacheRetention.None && o.SessionId is { } sid && model.Compat("promptCacheKeyMode", "auto") != "disabled") body["prompt_cache_key"] = sid.Length > 64 ? sid[..64] : sid;
        if (o.CacheRetention == CacheRetention.Long && model.Compat("supportsLongCacheRetention", true))
        {
            if (model.Compat("supportsExplicitPromptCacheMode")) body["prompt_cache_options"] = new JsonObject { ["ttl"] = "30m" };
            else body["prompt_cache_retention"] = "24h";
        }
        if (model.Compat("supportsMaxOutputTokens", true)) body["max_output_tokens"] = Math.Max(16, o.OutputLimit(model, messages));
        if (o.Temperature is { } t) body["temperature"] = t;
        if (tools.Count > 0)
        {
            body["tools"] = new JsonArray(tools.Select(x => (JsonNode)OpenAITools.Function(x, model.Compat("supportsStrictMode"), nested: false)).ToArray());
            if (o.ToolChoice is { } tc) body["tool_choice"] = tc;
        }
        if (model.Reasoning)
        {
            if (o.Reasoning != ThinkingLevel.Off)
            {
                body["reasoning"] = new JsonObject { ["effort"] = model.Effort(o.Reasoning), ["summary"] = "auto" };
                body["include"] = new JsonArray("reasoning.encrypted_content");
            }
            else if (model.Provider != "github-copilot" && model.CanDisableThinking)
                body["reasoning"] = new JsonObject { ["effort"] = model.ThinkingLevelMap?.GetValueOrDefault("off") ?? "none" };
            if (model.Provider == "xai") body["include"] = new JsonArray("reasoning.encrypted_content");
        }
        Json.Merge(body, model.SamplingParams);
        Json.Merge(body, o.SamplingParams);
        Adjust(body, model, o);
        return body;
    }

    static JsonNode Part(ContentBlock c) => c is ImageContent i
        ? new JsonObject { ["type"] = "input_image", ["detail"] = "auto", ["image_url"] = $"data:{i.MimeType};base64,{i.Data}" }
        : new JsonObject { ["type"] = "input_text", ["text"] = ((TextContent)c).Text };

    static JsonArray Convert(Model model, string system, List<Message> messages)
    {
        var role = model.Reasoning && model.Compat("supportsDeveloperRole", true) ? "developer" : "system";
        var r = new JsonArray();
        if (system.Length > 0) r.Add(new JsonObject { ["role"] = role, ["content"] = system });
        var n = 0;
        foreach (var msg in messages)
        {
            n++;
            switch (msg)
            {
                case SystemMessage s: r.Add(new JsonObject { ["role"] = role, ["content"] = Transcript.RenderUpdate(s) }); break;
                case UserMessage u:
                    var content = new JsonArray(u.Content.Where(c => c is not TextContent { Text: "" }).Select(Part).ToArray());
                    if (content.Count > 0) r.Add(new JsonObject { ["role"] = "user", ["content"] = content });
                    break;
                case AssistantMessage a:
                    var same = a.Provider == model.Provider && a.Api == model.Api && a.Model == model.Id;
                    var k = 0;
                    foreach (var c in a.Content)
                        switch (c)
                        {
                            case ThinkingContent { ThinkingSignature: { Length: > 0 } sig } when sig[0] == '{':
                                r.Add(JsonNode.Parse(sig)); break;
                            case TextContent { Text.Length: > 0 } t:
                                var meta = t.TextSignature is { Length: > 0 } ts && ts[0] == '{' ? JsonNode.Parse(ts) : null;
                                var id = meta.Get("id").Str() ?? $"msg_{n}_{k++}";
                                var o = new JsonObject
                                {
                                    ["type"] = "message", ["role"] = "assistant", ["status"] = "completed", ["id"] = id.Length > 64 ? id[..64] : id,
                                    ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = t.Text, ["annotations"] = new JsonArray() }),
                                };
                                if (meta.Get("phase").Str() is { } phase) o["phase"] = phase;
                                r.Add(o);
                                break;
                            case ToolCall tc:
                                var ids = tc.Id.Split('|', 2);
                                var call = new JsonObject { ["type"] = "function_call", ["call_id"] = Short(ids[0]), ["name"] = tc.Name, ["arguments"] = tc.Arguments.ToJsonString(Json.Options) };
                                // The item id is tied to a reasoning item, which is only replayed to the same model.
                                if (same && ids.Length == 2 && ids[1].StartsWith("fc_")) call["id"] = ids[1];
                                r.Add(call);
                                break;
                        }
                    break;
                case ToolResultMessage t:
                    var text = t.Content.PlainText();
                    var images = t.Content.OfType<ImageContent>().ToList();
                    JsonNode output = images.Count == 0
                        ? (string.IsNullOrWhiteSpace(text) ? "(no tool output)" : text)
                        : new JsonArray([.. (text.Length > 0 ? [Part(new TextContent(text))] : Array.Empty<JsonNode>()), .. images.Select(Part)]);
                    r.Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = Short(t.ToolCallId.Split('|', 2)[0]), ["output"] = output });
                    break;
            }
        }
        return r;
    }

    static string Short(string id) => id.Length > 64 ? id[..64] : id;
}

/// <summary>Azure OpenAI and Foundry: per-resource endpoint, deployment names and the <c>api-key</c> header.</summary>
public sealed class AzureOpenAIResponsesApi : OpenAIResponsesApi
{
    public override string Id => "azure-openai-responses";
    protected override string Url(Model model, StreamOptions o) => BaseUrl(model, o) + "/responses?api-version=" + (o.GetEnv("AZURE_OPENAI_API_VERSION") ?? "v1");
    protected override string ModelName(Model model, StreamOptions o) => Deployment(model, o);
    protected override void Headers(Dictionary<string, string?> h, Model model, StreamOptions o) => h["api-key"] = ProviderHttp.RequireKey(model, o);

    public static string Deployment(Model model, StreamOptions o) =>
        (o.GetEnv("AZURE_OPENAI_DEPLOYMENT_NAME_MAP") ?? "").Split(',').Select(p => p.Split('=', 2)).FirstOrDefault(p => p.Length == 2 && p[0].Trim() == model.Id)?[1].Trim() ?? model.Id;

    public static string BaseUrl(Model model, StreamOptions o)
    {
        var url = o.GetEnv("AZURE_OPENAI_BASE_URL")
            ?? (o.GetEnv("AZURE_OPENAI_RESOURCE_NAME") is { } r ? $"https://{r}.openai.azure.com/openai/v1" : model.BaseUrl);
        if (string.IsNullOrWhiteSpace(url)) throw new ProviderException("Azure OpenAI base URL is required. Set AZURE_OPENAI_BASE_URL or AZURE_OPENAI_RESOURCE_NAME.");
        var u = new UriBuilder(url.TrimEnd('/'));
        if ((u.Host.EndsWith(".openai.azure.com") || u.Host.EndsWith(".cognitiveservices.azure.com") || u.Host.EndsWith(".ai.azure.com"))
            && u.Path.TrimEnd('/') is "" or "/openai" or "/openai/v1/responses") u.Path = "/openai/v1";
        return u.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }
}

/// <summary>The Responses dialect of the ChatGPT backend, used with ChatGPT subscription tokens.</summary>
public sealed class OpenAICodexResponsesApi : OpenAIResponsesApi
{
    public override string Id => "openai-codex-responses";
    protected override string Url(Model model, StreamOptions o)
    {
        var b = model.BaseUrl.TrimEnd('/');
        return b.EndsWith("/codex/responses") ? b : b.EndsWith("/codex") ? b + "/responses" : b + "/codex/responses";
    }
    protected override void Headers(Dictionary<string, string?> h, Model model, StreamOptions o)
    {
        var token = ProviderHttp.RequireKey(model, o);
        h["Authorization"] = "Bearer " + token;
        h["chatgpt-account-id"] = AccountId(token) ?? throw new ProviderException("The ChatGPT token has no account id. Sign in again.");
        h["OpenAI-Beta"] = "responses=experimental";
        if (o.SessionId is { } sid) { h["session-id"] = sid; h["x-client-request-id"] = sid; }
    }
    protected override void Adjust(JsonObject body, Model model, StreamOptions o)
    {
        body["text"] = new JsonObject { ["verbosity"] = "low" };
        body["include"] = new JsonArray("reasoning.encrypted_content");
        body["tool_choice"] = o.ToolChoice ?? "auto";
        body["parallel_tool_calls"] = true;
        body.Remove("prompt_cache_retention");
    }
    public static string? AccountId(string jwt)
    {
        try
        {
            var p = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
            return JsonNode.Parse(Encoding.UTF8.GetString(System.Convert.FromBase64String(p.PadRight((p.Length + 3) / 4 * 4, '='))))
                .Get("https://api.openai.com/auth").Get("chatgpt_account_id").Str();
        }
        catch { return null; }
    }
}
