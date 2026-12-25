using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TauSharp.Ai.Apis;

/// <summary>OpenAI Chat Completions and the many compatible servers. Differences are driven by the model's <c>compat</c> settings.</summary>
public sealed class OpenAICompletionsApi : IChatApi
{
    public string Id => "openai-completions";

    /// <summary>Resolved protocol quirks: explicit <c>compat</c> values first, then detection from provider and URL.</summary>
    sealed class Quirks
    {
        public bool Store, DeveloperRole, ReasoningEffort, UsageInStreaming, FinishReason, MaxTokensLegacy, ToolResultName, AssistantAfterToolResult,
            NonNullContent, ToolsWithHistory, ThinkingAsText, ReasoningContentRequired, Strict, MidSystem, LongCache, AffinityHeaders, AnthropicCache;
        public string ThinkingFormat = "openai", AffinityFormat = "openai", CacheKeyMode = "auto";

        public static Quirks For(Model m)
        {
            string p = m.Provider, u = m.BaseUrl.ToLowerInvariant();
            bool zai = p.StartsWith("zai") || u.Contains("api.z.ai") || u.Contains("open.bigmodel.cn"), together = p == "together" || u.Contains("api.together."),
                moonshot = p.StartsWith("moonshotai") || u.Contains("api.moonshot."), router = p == "openrouter" || u.Contains("openrouter.ai"),
                cfWorkers = p == "cloudflare-workers-ai" || u.Contains("api.cloudflare.com"), cfGateway = p == "cloudflare-ai-gateway" || u.Contains("gateway.ai.cloudflare.com"),
                nvidia = p == "nvidia" || u.Contains("integrate.api.nvidia.com"), ant = p == "ant-ling" || u.Contains("api.ant-ling.com"),
                cerebras = p == "cerebras" || u.Contains("cerebras.ai"), deepseek = p == "deepseek" || u.Contains("deepseek.com"), grok = p == "xai" || u.Contains("api.x.ai"),
                chutes = u.Contains("chutes.ai"), opencode = p == "opencode" || u.Contains("opencode.ai"), openai = p == "openai" || u.Contains("api.openai.com");
            return new Quirks
            {
                Store = m.Compat("supportsStore", !(nvidia || cerebras || grok || together || chutes || deepseek || zai || moonshot || opencode || cfWorkers || cfGateway || ant)),
                DeveloperRole = m.Compat("supportsDeveloperRole", openai),
                ReasoningEffort = m.Compat("supportsReasoningEffort", !(grok || zai || moonshot || together || cfGateway || nvidia || ant)),
                UsageInStreaming = m.Compat("supportsUsageInStreaming", true),
                FinishReason = m.Compat("supportsFinishReason", true),
                MaxTokensLegacy = m.Compat("maxTokensField", chutes || deepseek || moonshot || cfGateway || together || nvidia || ant || zai ? "max_tokens" : "") == "max_tokens",
                ToolResultName = m.Compat("requiresToolResultName"),
                AssistantAfterToolResult = m.Compat("requiresAssistantAfterToolResult"),
                NonNullContent = m.Compat("requiresNonNullAssistantContent"),
                ToolsWithHistory = m.Compat("requiresToolsWithToolHistory"),
                ThinkingAsText = m.Compat("requiresThinkingAsText"),
                ReasoningContentRequired = m.Compat("requiresReasoningContentOnAssistantMessages", deepseek),
                Strict = m.Compat("supportsStrictMode"),
                MidSystem = m.Compat("supportsMidConvoSystemMessages"),
                LongCache = m.Compat("supportsLongCacheRetention", !(together || cfWorkers || cfGateway || nvidia || ant)),
                AffinityHeaders = m.Compat("sendSessionAffinityHeaders", router),
                AffinityFormat = m.Compat("sessionAffinityFormat", router ? "openrouter" : "openai")!,
                CacheKeyMode = m.Compat("promptCacheKeyMode", "auto")!,
                AnthropicCache = m.Compat("cacheControlFormat", p == "openrouter" && m.Id.StartsWith("anthropic/") ? "anthropic" : "") == "anthropic",
                ThinkingFormat = m.Compat("thinkingFormat", deepseek || ant ? "deepseek" : zai ? "zai" : together ? "together" : router ? "openrouter" : "openai")!,
            };
        }
    }

    public AssistantStream Stream(Model model, IReadOnlyList<Message> messages, StreamOptions options, CancellationToken ct) =>
        AssistantStream.Run(model, b => RunAsync(b, model, messages, options, ct), ct);

    static async Task RunAsync(ResponseBuilder b, Model model, IReadOnlyList<Message> messages, StreamOptions o, CancellationToken ct)
    {
        var q = Quirks.For(model);
        var headers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        // Local servers often need no key, so a missing one is only an error on the server's side.
        if (o.ApiKey is { Length: > 0 }) headers["Authorization"] = "Bearer " + o.ApiKey;
        if (q.AffinityHeaders && o.SessionId is { } sid && o.CacheRetention != CacheRetention.None)
            switch (q.AffinityFormat)
            {
                case "openrouter": headers["x-session-id"] = sid; break;
                case "openai-nosession": headers["x-client-request-id"] = sid; break;
                default: headers["session-id"] = sid; headers["x-client-request-id"] = sid; break;
            }

        using var res = await ProviderHttp.PostAsync(model, model.BaseUrl.TrimEnd('/') + "/chat/completions", BuildBody(model, messages, o), headers, o, ct);
        var m = b.Message;
        var details = new JsonArray();
        string? field = null, opaque = null;
        b.Start();
        await foreach (var (_, e) in ProviderHttp.ReadJsonSse(model, res, o, ct))
        {
            if (e.Get("error") is { } err) throw new ProviderException(ProviderHttp.Summarize(new JsonObject { ["error"] = err.DeepClone() }.ToJsonString()));
            m.ResponseId ??= e.Get("id").Str();
            m.ResponseModel ??= e.Get("model").Str();
            if (e.Get("usage") is JsonObject u) ReadUsage(m.Usage, u);
            if (e.Get("choices") is not JsonArray { Count: > 0 } choices) continue;
            var choice = choices[0];
            if (choice.Get("usage") is JsonObject cu) ReadUsage(m.Usage, cu);
            var d = choice.Get("delta") ?? choice.Get("message");

            foreach (var rd in d.Get("reasoning_details") as JsonArray ?? []) if (rd is JsonObject rdo) AppendDetail(details, rdo);
            opaque = d.Get("reasoning_opaque").Str() ?? opaque;
            foreach (var f in new[] { "reasoning_content", "reasoning", "reasoning_text" })
                if (d.Get(f).Str() is { Length: > 0 } think) { field ??= f; b.Thinking(think); break; }
            if (d.Get("content") is JsonArray parts) foreach (var part in parts) b.Text(part.Get("text").Str());
            else b.Text(d.Get("content").Str());

            foreach (var tc in d.Get("tool_calls") as JsonArray ?? [])
            {
                var key = (tc.Get("index").Int() ?? 0).ToString();
                var id = tc.Get("id").Str();
                // Some servers reuse index 0 for several calls and only change the id.
                if (id is { Length: > 0 } && b.Tool(key) is { } existing && existing.Id != id && existing.Id.Length > 0) key = id;
                var fn = tc.Get("function");
                if (!b.HasTool(key)) b.ToolStart(key, id is { Length: > 0 } ? id : "call_" + Guid.NewGuid().ToString("N")[..24], fn.Get("name").Str() ?? "");
                else if (fn.Get("name").Str() is { Length: > 0 } name && b.Tool(key)!.Name.Length == 0) b.Tool(key)!.Name = name;
                b.ToolDelta(key, fn.Get("arguments") is JsonObject ao ? ao.ToJsonString() : fn.Get("arguments").Str());
            }
            if (choice.Get("finish_reason").Str() is { } reason)
            {
                m.RawStopReason = reason;
                m.StopReason = reason switch
                {
                    "stop" or "end" or "eos" => StopReason.Stop,
                    "length" or "max_tokens" => StopReason.Length,
                    "tool_calls" or "function_call" => StopReason.ToolUse,
                    "content_filter" => throw new ProviderException("Provider stopped the response: content_filter"),
                    "network_error" => throw new ProviderException("Provider network error"),
                    "error" => throw new ProviderException("Provider returned error"),
                    "model_context_window_exceeded" => throw new ProviderException("model_context_window_exceeded"),
                    _ => StopReason.Stop,
                };
            }
        }
        if (m.StopReason == StopReason.Pending && q.FinishReason && m.Content.Count == 0) throw new ProviderException("Provider stream ended without a response");
        if (m.StopReason == StopReason.Stop && m.ToolCalls.Any()) m.StopReason = StopReason.ToolUse;

        // Remember how the reasoning arrived so that it can be replayed the same way.
        var signature = details.Count > 0 ? details.ToJsonString() : opaque is not null ? new JsonObject { ["field"] = field, ["reasoning_opaque"] = opaque }.ToJsonString() : field;
        if (signature is not null)
        {
            if (m.Content.OfType<ThinkingContent>().FirstOrDefault() is { } th) th.ThinkingSignature = signature;
            else m.Content.Insert(0, new ThinkingContent { ThinkingSignature = signature });
            foreach (var other in m.Content.OfType<ThinkingContent>().Skip(1)) other.ThinkingSignature = field;
        }
    }

    static void AppendDetail(JsonArray details, JsonObject d)
    {
        var type = d["type"].Str();
        if (type is not ("reasoning.text" or "reasoning.summary" or "reasoning.encrypted")) return;
        var prop = type == "reasoning.text" ? "text" : "summary";
        if (type != "reasoning.encrypted" && details.LastOrDefault() is JsonObject last && last["type"].Str() == type
            && (last["index"] is null || d["index"] is null || last["index"].Int() == d["index"].Int()))
        {
            last[prop] = last[prop].Str() + d[prop].Str();
            foreach (var k in new[] { "signature", "id", "format", "index" }) if (last[k] is null && d[k] is { } v) last[k] = v.DeepClone();
            return;
        }
        details.Add(d.DeepClone());
    }

    static void ReadUsage(Usage u, JsonNode n)
    {
        var prompt = n.Get("prompt_tokens").Long();
        var cached = n.Get("prompt_tokens_details").Get("cached_tokens").Num() ?? n.Get("prompt_cache_hit_tokens").Num() ?? n.Get("cached_tokens").Num() ?? 0;
        u.CacheRead = (long)cached;
        u.CacheWrite = n.Get("prompt_tokens_details").Get("cache_write_tokens").Long();
        u.Input = Math.Max(0, prompt - u.CacheRead - u.CacheWrite);
        u.Output = n.Get("completion_tokens").Long();
        if (n.Get("completion_tokens_details").Get("reasoning_tokens").Num() is { } r) u.Reasoning = (long)r;
        u.TotalTokens = u.Input + u.Output + u.CacheRead + u.CacheWrite;
        if (n.Get("cost").Num() is { } cost && cost > 0) { u.Cost.Total = cost; u.Cost.TotalFromProvider = true; }
    }

    public static JsonObject BuildBody(Model model, IReadOnlyList<Message> messages, StreamOptions o)
    {
        var q = Quirks.For(model);
        var (system, tools, rest) = Transcript.Resolve(messages, q.MidSystem);
        var msgs = Convert(model, q, system, MessageTransform.Apply(rest, model, id => NormalizeId(id, model)));
        var body = new JsonObject { ["model"] = model.Id, ["messages"] = msgs, ["stream"] = true };
        var caching = o.CacheRetention != CacheRetention.None;
        var longCache = o.CacheRetention == CacheRetention.Long && q.LongCache;
        if (caching && o.SessionId is { } sid && (q.CacheKeyMode == "enabled" || q.CacheKeyMode == "auto" && (model.BaseUrl.Contains("api.openai.com") || longCache)))
            body["prompt_cache_key"] = sid.Length > 64 ? sid[..64] : sid;
        if (longCache) body["prompt_cache_retention"] = "24h";
        if (q.UsageInStreaming) body["stream_options"] = new JsonObject { ["include_usage"] = true };
        if (q.Store) body["store"] = false;
        body[q.MaxTokensLegacy ? "max_tokens" : "max_completion_tokens"] = o.OutputLimit(model, messages);
        if (o.Temperature is { } t) body["temperature"] = t;
        if (tools.Count > 0)
        {
            body["tools"] = new JsonArray(tools.Select(x => (JsonNode)OpenAITools.Function(x, q.Strict, nested: true)).ToArray());
            if (model.Compat("zaiToolStream")) body["tool_stream"] = true;
            if (o.ToolChoice is { } tc) body["tool_choice"] = tc;
        }
        else if (q.ToolsWithHistory && rest.Any(m => m is ToolResultMessage)) body["tools"] = new JsonArray();
        if (q.AnthropicCache && caching) AddCacheControl(msgs, body["tools"] as JsonArray);
        if (model.Compat("vllmPriority", (string?)null) is null && model.CompatSettings.Get("vllmPriority") is { } prio) body["priority"] = prio.DeepClone();
        if (model.Reasoning) AddReasoning(body, model, q, o);
        if (model.CompatSettings.Get("openRouterRouting") is JsonObject { Count: > 0 } routing) body["provider"] = routing.DeepClone();
        if (model.CompatSettings.Get("vercelGatewayRouting") is JsonObject { Count: > 0 } vercel) body["providerOptions"] = new JsonObject { ["gateway"] = vercel.DeepClone() };
        Json.Merge(body, model.SamplingParams);
        Json.Merge(body, o.SamplingParams);
        return body;
    }

    static void AddReasoning(JsonObject body, Model model, Quirks q, StreamOptions o)
    {
        var on = o.Reasoning != ThinkingLevel.Off;
        var effort = model.Effort(o.Reasoning);
        var offValue = model.ThinkingLevelMap?.GetValueOrDefault("off");
        void Effort() { if (on && q.ReasoningEffort) body["reasoning_effort"] = effort; }
        int? budget = on ? Math.Min(ThinkingLevels.Budget(o.Reasoning, o.ThinkingBudgets), Math.Max(0, (body["max_tokens"] ?? body["max_completion_tokens"]).Int()!.Value - 1024)) : null;
        switch (q.ThinkingFormat)
        {
            case "zai": body["thinking"] = on ? new JsonObject { ["type"] = "enabled", ["clear_thinking"] = false } : new JsonObject { ["type"] = "disabled" }; Effort(); break;
            case "qwen": body["enable_thinking"] = on; Effort(); break;
            case "qwen-chat-template": body["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = on, ["preserve_thinking"] = true }; break;
            case "chat-template" or "baseten":
                var isBaseten = q.ThinkingFormat == "baseten";
                var args = Template(model.CompatSettings.Get(isBaseten ? "chatTemplateArgs" : "chatTemplateKwargs") as JsonObject, on, on ? effort : offValue, budget);
                if (args is not null) body[isBaseten ? "chat_template_args" : "chat_template_kwargs"] = args;
                if (isBaseten && q.ReasoningEffort && (on ? effort : offValue) is { } be) body["reasoning_effort"] = be;
                break;
            case "deepseek":
                if (on) body["thinking"] = new JsonObject { ["type"] = "enabled" };
                else if (model.CanDisableThinking) body["thinking"] = new JsonObject { ["type"] = "disabled" };
                Effort();
                break;
            case "openrouter":
                if (on) body["reasoning"] = new JsonObject { ["effort"] = effort };
                else if (model.CanDisableThinking) body["reasoning"] = new JsonObject { ["effort"] = offValue ?? "none" };
                break;
            case "together": body["reasoning"] = new JsonObject { ["enabled"] = on }; Effort(); break;
            case "string-thinking":
                if (on) body["thinking"] = effort; else if (model.CanDisableThinking) body["thinking"] = offValue ?? "none";
                break;
            default:
                if (on) Effort(); else if (q.ReasoningEffort && offValue is not null) body["reasoning_effort"] = offValue;
                break;
        }
        var budgetField = model.Compat("thinkingTokenBudgetField", model.Compat("supportsThinkingTokenBudget") ? "thinking_token_budget" : null);
        if (budgetField is not null && budget is { } bv) body[budgetField] = bv;
    }

    /// <summary>Resolves <c>{"$var":"thinking.enabled|effort|budget"}</c> placeholders in chat template arguments.</summary>
    static JsonObject? Template(JsonObject? spec, bool on, string? effort, int? budget)
    {
        if (spec is null) return null;
        var r = new JsonObject();
        foreach (var (k, v) in spec)
        {
            if (v is JsonObject vo && vo["$var"].Str() is { } name)
            {
                if (!on && vo["omitWhenOff"].Bool() == true) continue;
                JsonNode? value = name.Split('.')[^1].ToLowerInvariant() switch { "enabled" => on, "effort" or "level" => effort, "budget" or "budgettokens" => budget, _ => null };
                if (value is not null) r[k] = value;
            }
            else r[k] = v?.DeepClone();
        }
        return r.Count > 0 ? r : null;
    }

    static void AddCacheControl(JsonArray msgs, JsonArray? tools)
    {
        static void Mark(JsonNode? msg)
        {
            if (msg is null) return;
            if (msg["content"].Str() is { Length: > 0 } s) msg["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = s, ["cache_control"] = new JsonObject { ["type"] = "ephemeral" } });
            else if (msg["content"] is JsonArray { Count: > 0 } a) a[^1]!["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
        }
        Mark(msgs.FirstOrDefault(m => m.Get("role").Str() is "system" or "developer"));
        Mark(msgs.LastOrDefault(m => m.Get("role").Str() is "user" or "assistant" && m.Get("content") is not null));
        if (tools is { Count: > 0 }) tools[^1]!["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
    }

    /// <summary>Responses-style ids (<c>call|item</c>) are too long for Chat Completions, which allows 40 characters.</summary>
    static string NormalizeId(string id, Model model)
    {
        if (!id.Contains('|')) return model.Provider == "openai" && id.Length > 40 ? id[..40] : id;
        var clean = Regex.Replace(id.Replace('|', '_'), "[^a-zA-Z0-9_-]", "_");
        if (clean.Length <= 40) return clean;
        var hash = System.Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..8].ToLowerInvariant();
        return clean[..Math.Min(31, id.IndexOf('|'))] + "_" + hash;
    }

    static JsonNode Image(ImageContent i) => new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{i.MimeType};base64,{i.Data}" } };

    static JsonArray Convert(Model model, Quirks q, string system, List<Message> messages)
    {
        var r = new JsonArray();
        var role = model.Reasoning && q.DeveloperRole ? "developer" : "system";
        if (system.Length > 0) r.Add(new JsonObject { ["role"] = role, ["content"] = system });
        void Bridge() => r.Add(new JsonObject { ["role"] = "assistant", ["content"] = "I have processed the tool results." });
        for (var i = 0; i < messages.Count; i++)
        {
            switch (messages[i])
            {
                case SystemMessage s: r.Add(new JsonObject { ["role"] = role, ["content"] = Transcript.RenderUpdate(s) }); break;
                case UserMessage u:
                    if (q.AssistantAfterToolResult && r.LastOrDefault().Get("role").Str() == "tool") Bridge();
                    if (u.Content.All(c => c is TextContent)) { if (u.Content.PlainText() is { Length: > 0 } ut) r.Add(new JsonObject { ["role"] = "user", ["content"] = ut }); }
                    else r.Add(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(u.Content.Where(c => c is not TextContent { Text: "" }).Select(c => c is ImageContent im ? Image(im) : new JsonObject { ["type"] = "text", ["text"] = ((TextContent)c).Text }).ToArray()) });
                    break;
                case AssistantMessage a:
                    if (Assistant(model, q, a) is { } am) r.Add(am);
                    break;
                case ToolResultMessage:
                    var images = new JsonArray();
                    for (; i < messages.Count && messages[i] is ToolResultMessage t; i++)
                    {
                        var text = t.Content.PlainText();
                        var pics = t.Content.OfType<ImageContent>().ToList();
                        var msg = new JsonObject { ["role"] = "tool", ["content"] = !string.IsNullOrWhiteSpace(text) ? text : pics.Count > 0 ? "(see attached image)" : "(no tool output)", ["tool_call_id"] = t.ToolCallId };
                        if (q.ToolResultName) msg["name"] = t.ToolName;
                        r.Add(msg);
                        foreach (var p in pics) images.Add(Image(p));
                    }
                    i--;
                    if (images.Count > 0)
                    {
                        if (q.AssistantAfterToolResult) Bridge();
                        images.Insert(0, new JsonObject { ["type"] = "text", ["text"] = "Attached image(s) from tool result:" });
                        r.Add(new JsonObject { ["role"] = "user", ["content"] = images });
                    }
                    break;
            }
        }
        return r;
    }

    static JsonObject? Assistant(Model model, Quirks q, AssistantMessage a)
    {
        var msg = new JsonObject { ["role"] = "assistant", ["content"] = q.AssistantAfterToolResult || q.NonNullContent ? "" : null };
        // A plain string: some models imitate content-part arrays in their own output.
        var text = string.Concat(a.Content.OfType<TextContent>().Where(t => !string.IsNullOrWhiteSpace(t.Text)).Select(t => t.Text));
        var thinking = a.Content.OfType<ThinkingContent>().ToList();
        var thought = string.Join("\n", thinking.Select(t => t.Thinking).Where(t => !string.IsNullOrWhiteSpace(t)));
        if (q.ThinkingAsText && thought.Length > 0) text = text.Length > 0 ? thought + "\n\n" + text : thought;
        if (text.Length > 0) msg["content"] = text;

        if (!q.ThinkingAsText && thinking.FirstOrDefault(t => t.ThinkingSignature is not null)?.ThinkingSignature is { Length: > 0 } sig)
        {
            var field = sig;
            JsonNode? parsed = null;
            if (sig[0] is '[' or '{') try { parsed = JsonNode.Parse(sig); } catch (System.Text.Json.JsonException) { }
            if (parsed is JsonArray) { msg["reasoning_details"] = parsed; field = null; }
            else if (parsed is JsonObject po) { msg["reasoning_opaque"] = po["reasoning_opaque"]?.DeepClone(); field = po["field"].Str(); }
            if (model.Provider == "opencode-go" && field == "reasoning") field = "reasoning_content";
            if (field is "reasoning_content" or "reasoning" or "reasoning_text" && thought.Length > 0) msg[field] = thought;
        }
        if (q.ReasoningContentRequired && model.Reasoning && msg["reasoning_content"] is null) msg["reasoning_content"] = "";
        var calls = a.ToolCalls.ToList();
        if (calls.Count > 0)
            msg["tool_calls"] = new JsonArray(calls.Select(c => (JsonNode)new JsonObject { ["id"] = c.Id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Arguments.ToJsonString(Json.Options) } }).ToArray());
        return calls.Count == 0 && msg["content"].Str() is null or "" && calls.Count == 0 ? null : msg;
    }
}

public static class OpenAITools
{
    /// <summary>A function tool definition. Strict mode is used when the tool asks for it and its schema can satisfy OpenAI's rules.</summary>
    public static JsonObject Function(Tool t, bool supportsStrict, bool nested)
    {
        var parameters = (JsonObject)t.Parameters.DeepClone();
        var strict = supportsStrict && t.ConstrainedSampling.Get("type").Str() == "json_schema" && MakeStrict(parameters);
        if (!strict) parameters = (JsonObject)t.Parameters.DeepClone();
        var fn = new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = parameters };
        if (strict) fn["strict"] = true; else if (!nested) fn["strict"] = false;
        if (nested) return new JsonObject { ["type"] = "function", ["function"] = fn };
        fn.Insert(0, "type", "function");
        return fn;
    }

    /// <summary>Strict schemas need every property required and closed objects. Optional ones become nullable.</summary>
    static bool MakeStrict(JsonNode? n)
    {
        if (n is JsonArray a) return a.All(MakeStrict);
        if (n is not JsonObject o) return true;
        if (o["additionalProperties"] is JsonObject || o.ContainsKey("patternProperties")) return false;
        if (o["properties"] is JsonObject props)
        {
            var required = (o["required"] as JsonArray)?.Select(x => x.Str()).ToHashSet() ?? [];
            foreach (var (name, p) in props.ToList())
            {
                if (!MakeStrict(p)) return false;
                if (!required.Contains(name)) props[name] = new JsonObject { ["anyOf"] = new JsonArray(p!.DeepClone(), new JsonObject { ["type"] = "null" }) };
            }
            o["required"] = new JsonArray(props.Select(p => (JsonNode)p.Key!).ToArray());
            o["additionalProperties"] = false;
        }
        else if (o["type"].Str() == "object") return false;
        return MakeStrict(o["items"]) && MakeStrict(o["anyOf"]);
    }
}
