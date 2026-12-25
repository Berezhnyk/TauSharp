using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TauSharp.Ai.Apis;

/// <summary>Gemini <c>generateContent</c>, with an API key.</summary>
public class GoogleGenerativeAIApi : IChatApi
{
    public virtual string Id => "google-generative-ai";

    protected virtual Task<string> PrepareAsync(Model model, StreamOptions o, Dictionary<string, string?> headers, CancellationToken ct)
    {
        headers["x-goog-api-key"] = ProviderHttp.RequireKey(model, o);
        return Task.FromResult($"{model.BaseUrl.TrimEnd('/')}/models/{model.Id}:streamGenerateContent?alt=sse");
    }

    public AssistantStream Stream(Model model, IReadOnlyList<Message> messages, StreamOptions options, CancellationToken ct) =>
        AssistantStream.Run(model, b => RunAsync(b, model, messages, options, ct), ct);

    async Task RunAsync(ResponseBuilder b, Model model, IReadOnlyList<Message> messages, StreamOptions o, CancellationToken ct)
    {
        var headers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var url = await PrepareAsync(model, o, headers, ct);
        using var res = await ProviderHttp.PostAsync(model, url, BuildBody(model, messages, o), headers, o, ct);
        var m = b.Message;
        var n = 0;
        b.Start();
        await foreach (var (_, e) in ProviderHttp.ReadJsonSse(model, res, o, ct))
        {
            if (e.Get("error") is not null) throw new ProviderException(ProviderHttp.Summarize(e.ToJsonString()));
            m.ResponseId ??= e.Get("responseId").Str();
            m.ResponseModel ??= e.Get("modelVersion").Str();
            var c = (e.Get("candidates") as JsonArray)?.FirstOrDefault();
            foreach (var part in c.Get("content").Get("parts") as JsonArray ?? [])
            {
                var sig = part.Get("thoughtSignature").Str();
                if (part.Get("functionCall") is JsonObject fc)
                {
                    var key = "g" + n++;
                    var call = b.ToolStart(key, fc["id"].Str() ?? $"{fc["name"].Str()}_{Guid.NewGuid():N}"[..Math.Min(48, (fc["name"].Str()?.Length ?? 0) + 33)], fc["name"].Str() ?? "");
                    call.ThoughtSignature = sig;
                    var json = (fc["args"] ?? new JsonObject()).ToJsonString();
                    b.ToolDelta(key, json);
                    b.ToolEnd(key, json);
                    continue;
                }
                if (part.Get("thought").Bool() == true) { b.Thinking(part.Get("text").Str()); if (sig is not null) b.ThinkingSignature(sig); }
                else { b.Text(part.Get("text").Str()); if (sig is not null) b.TextSignature(sig); }
            }
            if (c.Get("finishReason").Str() is { } reason)
            {
                m.RawStopReason = reason;
                m.StopReason = reason switch
                {
                    "STOP" => m.ToolCalls.Any() ? StopReason.ToolUse : StopReason.Stop,
                    "MAX_TOKENS" => StopReason.Length,
                    _ => throw new ProviderException("Provider stopped the response: " + reason + (c.Get("finishMessage").Str() is { } fm ? " " + fm : "")),
                };
            }
            if (e.Get("promptFeedback").Get("blockReason").Str() is { } block) throw new ProviderException("Prompt was blocked: " + block);
            if (e.Get("usageMetadata") is { } u)
            {
                m.Usage.CacheRead = u.Get("cachedContentTokenCount").Long();
                m.Usage.Input = Math.Max(0, u.Get("promptTokenCount").Long() + u.Get("toolUsePromptTokenCount").Long() - m.Usage.CacheRead);
                m.Usage.Reasoning = u.Get("thoughtsTokenCount").Long();
                m.Usage.Output = u.Get("candidatesTokenCount").Long() + m.Usage.Reasoning.Value;
                m.Usage.TotalTokens = u.Get("totalTokenCount").Long();
            }
        }
        if (m.StopReason == StopReason.Pending) throw new ProviderException("Provider stream ended before the response was complete");
    }

    static bool IsGemini3Plus(string id) => Regex.Match(id, @"gemini-(\d+)") is { Success: true } v && int.Parse(v.Groups[1].Value) >= 3;

    public static JsonObject BuildBody(Model model, IReadOnlyList<Message> messages, StreamOptions o)
    {
        var (system, tools, rest) = Transcript.Resolve(messages);
        var withIds = model.Compat("requiresToolCallId", IsGemini3Plus(model.Id) || model.Id.StartsWith("claude-") || model.Id.StartsWith("gpt-oss-"));
        var config = new JsonObject { ["maxOutputTokens"] = o.OutputLimit(model, messages) };
        if (o.Temperature is { } t) config["temperature"] = t;
        if (model.Reasoning)
        {
            var levels = model.Compat("thinkingConfig", IsGemini3Plus(model.Id) || model.Id.Contains("gemma-4") || model.Id.EndsWith("-latest") ? "level" : "budget") == "level";
            var th = new JsonObject();
            if (o.Reasoning != ThinkingLevel.Off)
            {
                th["includeThoughts"] = true;
                if (levels) th["thinkingLevel"] = (model.ThinkingLevelMap?.GetValueOrDefault(o.Reasoning.Wire()) ?? (o.Reasoning > ThinkingLevel.High ? "high" : o.Reasoning.Wire())).ToUpperInvariant();
                else th["thinkingBudget"] = ThinkingLevels.Budget(o.Reasoning, o.ThinkingBudgets);
            }
            else if (levels) th["thinkingLevel"] = (model.ThinkingLevelMap?.GetValueOrDefault("off") ?? "low").ToUpperInvariant();
            else th["thinkingBudget"] = model.Id.Contains("2.5-pro") ? 128 : 0;
            config["thinkingConfig"] = th;
        }
        var body = new JsonObject { ["contents"] = Convert(model, MessageTransform.Apply(rest, model, id => Regex.Replace(id, "[^a-zA-Z0-9_-]", "_") is var s && s.Length > 64 ? s[..64] : s), withIds), ["generationConfig"] = config };
        if (system.Length > 0) body["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = system }) };
        if (tools.Count > 0)
        {
            body["tools"] = new JsonArray(new JsonObject
            {
                ["functionDeclarations"] = new JsonArray(tools.Select(x => (JsonNode)new JsonObject { ["name"] = x.Name, ["description"] = x.Description, ["parametersJsonSchema"] = x.Parameters.DeepClone() }).ToArray()),
            });
            if (o.ToolChoice is { } tc) body["toolConfig"] = new JsonObject { ["functionCallingConfig"] = new JsonObject { ["mode"] = tc.ToUpperInvariant() } };
        }
        return body;
    }

    static JsonNode Part(ContentBlock c) => c is ImageContent i
        ? new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = i.MimeType, ["data"] = i.Data } }
        : new JsonObject { ["text"] = ((TextContent)c).Text };

    static JsonArray Convert(Model model, List<Message> messages, bool withIds)
    {
        var r = new JsonArray();
        void Add(string role, IEnumerable<JsonNode> parts)
        {
            var list = parts.ToList();
            if (list.Count == 0) return;
            // Gemini wants alternating roles, and all function responses of a turn together.
            if (r.LastOrDefault() is JsonObject last && last["role"].Str() == role && role == "user") foreach (var p in list) ((JsonArray)last["parts"]!).Add(p);
            else r.Add(new JsonObject { ["role"] = role, ["parts"] = new JsonArray([.. list]) });
        }
        foreach (var msg in messages)
            switch (msg)
            {
                case UserMessage u: Add("user", u.Content.Where(c => c is not TextContent { Text: "" }).Select(Part)); break;
                case AssistantMessage a:
                    var same = a.Provider == model.Provider && a.Model == model.Id;
                    Add("model", a.Content.Select(c =>
                    {
                        JsonObject? p = c switch
                        {
                            TextContent { Text.Length: > 0 } t => new JsonObject { ["text"] = t.Text },
                            ThinkingContent { Thinking.Length: > 0 } t => new JsonObject { ["thought"] = true, ["text"] = t.Thinking },
                            ToolCall tc => new JsonObject { ["functionCall"] = Call(tc.Id, tc.Name, "args", tc.Arguments.DeepClone(), withIds) },
                            _ => null,
                        };
                        var sig = c switch { TextContent t => t.TextSignature, ThinkingContent t => t.ThinkingSignature, ToolCall t => t.ThoughtSignature, _ => null };
                        if (p is not null && same && sig is { Length: > 0 }) p["thoughtSignature"] = sig;
                        // Gemini 3 rejects unsigned calls from other models; this documented value skips the check.
                        else if (p is not null && c is ToolCall && IsGemini3Plus(model.Id)) p["thoughtSignature"] = "skip_thought_signature_validator";
                        return p;
                    }).OfType<JsonNode>());
                    break;
                case ToolResultMessage t:
                    var text = t.Content.PlainText();
                    if (string.IsNullOrWhiteSpace(text)) text = t.Content.Any(c => c is ImageContent) ? "(see attached image)" : "(no tool output)";
                    Add("user", [new JsonObject { ["functionResponse"] = Call(t.ToolCallId, t.ToolName, "response", new JsonObject { [t.IsError ? "error" : "output"] = text }, withIds) }, .. t.Content.OfType<ImageContent>().Select(Part)]);
                    break;
            }
        return r;
    }

    static JsonObject Call(string id, string name, string prop, JsonNode value, bool withId)
    {
        var o = new JsonObject { ["name"] = name, [prop] = value };
        if (withId) o["id"] = id;
        return o;
    }
}

/// <summary>Gemini on Vertex AI, with an API key or Application Default Credentials.</summary>
public sealed class GoogleVertexApi : GoogleGenerativeAIApi
{
    public override string Id => "google-vertex";
    static readonly SemaphoreSlim Gate = new(1);
    static readonly Dictionary<string, (string Token, DateTimeOffset Expires)> Tokens = [];

    protected override async Task<string> PrepareAsync(Model model, StreamOptions o, Dictionary<string, string?> headers, CancellationToken ct)
    {
        if (o.ApiKey is { Length: > 0 } key)
        {
            headers["x-goog-api-key"] = key;
            return $"https://aiplatform.googleapis.com/v1/publishers/google/models/{model.Id}:streamGenerateContent?alt=sse";
        }
        var project = o.GetEnv("GOOGLE_CLOUD_PROJECT") ?? o.GetEnv("GCLOUD_PROJECT") ?? throw new ProviderException("Vertex AI requires a project. Set GOOGLE_CLOUD_PROJECT.");
        var location = o.GetEnv("GOOGLE_CLOUD_LOCATION") ?? throw new ProviderException("Vertex AI requires a location. Set GOOGLE_CLOUD_LOCATION.");
        headers["Authorization"] = "Bearer " + await TokenAsync(o, ct);
        headers["x-goog-user-project"] = project;
        var host = location == "global" ? "aiplatform.googleapis.com" : $"{location}-aiplatform.googleapis.com";
        return $"https://{host}/v1/projects/{project}/locations/{location}/publishers/google/models/{model.Id}:streamGenerateContent?alt=sse";
    }

    public static string CredentialsPath(Func<string, string?> env) => env("GOOGLE_APPLICATION_CREDENTIALS") ?? Path.Combine(
        OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"),
        "gcloud", "application_default_credentials.json");

    static async Task<string> TokenAsync(StreamOptions o, CancellationToken ct)
    {
        var path = CredentialsPath(o.GetEnv);
        await Gate.WaitAsync(ct);
        try
        {
            if (Tokens.TryGetValue(path, out var t) && t.Expires > DateTimeOffset.UtcNow.AddMinutes(1)) return t.Token;
            if (!File.Exists(path)) throw new ProviderException("No Google Cloud credentials. Run `gcloud auth application-default login` or set GOOGLE_APPLICATION_CREDENTIALS.");
            var c = Json.ParseObject(await File.ReadAllTextAsync(path, ct))!;
            var tokenUri = c["token_uri"].Str() ?? "https://oauth2.googleapis.com/token";
            Dictionary<string, string> form;
            switch (c["type"].Str())
            {
                case "authorized_user":
                    form = new() { ["grant_type"] = "refresh_token", ["client_id"] = c["client_id"].Str()!, ["client_secret"] = c["client_secret"].Str()!, ["refresh_token"] = c["refresh_token"].Str()! };
                    break;
                case "service_account":
                    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    static string B64(byte[] b) => System.Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                    var head = B64(Encoding.UTF8.GetBytes("""{"alg":"RS256","typ":"JWT"}"""));
                    var claims = B64(Encoding.UTF8.GetBytes(new JsonObject { ["iss"] = c["client_email"].Str(), ["scope"] = "https://www.googleapis.com/auth/cloud-platform", ["aud"] = tokenUri, ["iat"] = now, ["exp"] = now + 3600 }.ToJsonString()));
                    using (var rsa = RSA.Create())
                    {
                        rsa.ImportFromPem(c["private_key"].Str());
                        var sig = B64(rsa.SignData(Encoding.UTF8.GetBytes($"{head}.{claims}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
                        form = new() { ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer", ["assertion"] = $"{head}.{claims}.{sig}" };
                    }
                    break;
                default: throw new ProviderException($"Unsupported Google credential type: {c["type"].Str()}");
            }
            using var res = await ProviderHttp.Client(o).PostAsync(tokenUri, new FormUrlEncodedContent(form), ct);
            var text = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode) throw new ProviderException("Google token request failed: " + ProviderHttp.Summarize(text), (int)res.StatusCode);
            var n = JsonNode.Parse(text);
            var token = n.Get("access_token").Str()!;
            Tokens[path] = (token, DateTimeOffset.UtcNow.AddSeconds(n.Get("expires_in").Num() ?? 3000));
            return token;
        }
        finally { Gate.Release(); }
    }
}
