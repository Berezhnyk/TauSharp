using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace TauSharp.Ai.Apis;

/// <summary>Mistral's native chat API, which returns thinking as content parts and requires nine-character tool call ids.</summary>
public sealed class MistralApi : IChatApi
{
    public string Id => "mistral-conversations";

    public AssistantStream Stream(Model model, IReadOnlyList<Message> messages, StreamOptions options, CancellationToken ct) =>
        AssistantStream.Run(model, b => RunAsync(b, model, messages, options, ct), ct);

    static async Task RunAsync(ResponseBuilder b, Model model, IReadOnlyList<Message> messages, StreamOptions o, CancellationToken ct)
    {
        var headers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["Authorization"] = "Bearer " + ProviderHttp.RequireKey(model, o) };
        if (o.SessionId is { } sid && o.CacheRetention != CacheRetention.None) headers["x-affinity"] = sid;
        var root = model.BaseUrl.TrimEnd('/');
        using var res = await ProviderHttp.PostAsync(model, (root.EndsWith("/v1") ? root : root + "/v1") + "/chat/completions", BuildBody(model, messages, o), headers, o, ct);
        var m = b.Message;
        b.Start();
        await foreach (var (_, e) in ProviderHttp.ReadJsonSse(model, res, o, ct))
        {
            m.ResponseId ??= e.Get("id").Str();
            m.ResponseModel ??= e.Get("model").Str();
            if (e.Get("usage") is { } u)
            {
                m.Usage.CacheRead = (long)(u.Get("prompt_tokens_details").Get("cached_tokens").Num() ?? u.Get("num_cached_tokens").Num() ?? 0);
                m.Usage.Input = Math.Max(0, u.Get("prompt_tokens").Long() - m.Usage.CacheRead);
                m.Usage.Output = u.Get("completion_tokens").Long();
                m.Usage.TotalTokens = u.Get("total_tokens").Long();
            }
            var c = (e.Get("choices") as JsonArray)?.FirstOrDefault();
            var d = c.Get("delta");
            if (d.Get("content") is JsonArray parts)
                foreach (var p in parts)
                    if (p.Get("type").Str() == "thinking") foreach (var t in p.Get("thinking") as JsonArray ?? []) b.Thinking(t.Get("text").Str());
                    else b.Text(p.Get("text").Str());
            else b.Text(d.Get("content").Str());
            foreach (var tc in d.Get("tool_calls") as JsonArray ?? [])
            {
                var key = (tc.Get("index").Int() ?? 0).ToString();
                if (!b.HasTool(key)) b.ToolStart(key, tc.Get("id").Str() is { Length: > 0 } id && id != "null" ? id : ShortId(Guid.NewGuid().ToString()), tc.Get("function").Get("name").Str() ?? "");
                var args = tc.Get("function").Get("arguments");
                b.ToolDelta(key, args is JsonObject ? args.ToJsonString() : args.Str());
            }
            if (c.Get("finish_reason").Str() is { } r)
            {
                m.RawStopReason = r;
                m.StopReason = r switch { "tool_calls" => StopReason.ToolUse, "length" or "model_length" => StopReason.Length, "error" => throw new ProviderException("Provider returned error"), _ => StopReason.Stop };
            }
        }
        if (m.StopReason == StopReason.Pending) throw new ProviderException("Provider stream ended before the response was complete");
    }

    static string ShortId(string id)
    {
        if (id.Length == 9 && id.All(char.IsAsciiLetterOrDigit)) return id;
        return System.Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..9].ToLowerInvariant();
    }

    static JsonObject BuildBody(Model model, IReadOnlyList<Message> messages, StreamOptions o)
    {
        var (system, tools, rest) = Transcript.Resolve(messages, model.Compat("supportsMidConvoSystemMessages"));
        var msgs = new JsonArray();
        if (system.Length > 0) msgs.Add(new JsonObject { ["role"] = "system", ["content"] = system });
        JsonNode Part(ContentBlock c) => c is ImageContent i ? new JsonObject { ["type"] = "image_url", ["image_url"] = $"data:{i.MimeType};base64,{i.Data}" } : new JsonObject { ["type"] = "text", ["text"] = ((TextContent)c).Text };
        foreach (var msg in MessageTransform.Apply(rest, model, ShortId))
            switch (msg)
            {
                case SystemMessage s: msgs.Add(new JsonObject { ["role"] = "system", ["content"] = Transcript.RenderUpdate(s) }); break;
                case UserMessage u: msgs.Add(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(u.Content.Where(c => c is not TextContent { Text: "" }).Select(Part).ToArray()) }); break;
                case AssistantMessage a:
                    var content = new JsonArray();
                    foreach (var c in a.Content)
                        if (c is ThinkingContent { Thinking.Length: > 0 } th) content.Add(new JsonObject { ["type"] = "thinking", ["thinking"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = th.Thinking }) });
                        else if (c is TextContent { Text.Length: > 0 } t) content.Add(Part(t));
                    var am = new JsonObject { ["role"] = "assistant" };
                    if (content.Count > 0) am["content"] = content;
                    if (a.ToolCalls.Any()) am["tool_calls"] = new JsonArray(a.ToolCalls.Select(c => (JsonNode)new JsonObject { ["id"] = ShortId(c.Id), ["type"] = "function", ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Arguments.ToJsonString(Json.Options) } }).ToArray());
                    if (am.Count > 1) msgs.Add(am);
                    break;
                case ToolResultMessage t:
                    var text = t.Content.PlainText();
                    msgs.Add(new JsonObject
                    {
                        ["role"] = "tool", ["tool_call_id"] = ShortId(t.ToolCallId), ["name"] = t.ToolName,
                        ["content"] = new JsonArray([new JsonObject { ["type"] = "text", ["text"] = (t.IsError ? "[tool error] " : "") + (text.Length > 0 ? text : "(no tool output)") }, .. t.Content.OfType<ImageContent>().Select(Part)]),
                    });
                    break;
            }
        var body = new JsonObject { ["model"] = model.Id, ["messages"] = msgs, ["stream"] = true, ["max_tokens"] = o.OutputLimit(model, messages) };
        if (o.Temperature is { } temp) body["temperature"] = temp;
        if (tools.Count > 0)
        {
            body["tools"] = new JsonArray(tools.Select(x => (JsonNode)OpenAITools.Function(x, model.Compat("supportsStrictMode"), nested: true)).ToArray());
            if (o.ToolChoice is { } tc) body["tool_choice"] = tc;
        }
        if (model.Reasoning)
        {
            if (model.ThinkingLevelMap is { Count: > 0 }) { if (o.Reasoning != ThinkingLevel.Off) body["reasoning_effort"] = model.Effort(o.Reasoning); else if (model.ThinkingLevelMap.GetValueOrDefault("off") is { } off) body["reasoning_effort"] = off; }
            else if (o.Reasoning != ThinkingLevel.Off) body["prompt_mode"] = "reasoning";
        }
        return body;
    }
}
