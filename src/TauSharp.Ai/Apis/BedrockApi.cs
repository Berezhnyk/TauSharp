using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TauSharp.Ai.Apis;

/// <summary>Amazon Bedrock ConverseStream, signed with SigV4 or a Bedrock bearer token.</summary>
public sealed class BedrockApi : IChatApi
{
    public string Id => "bedrock-converse-stream";

    public AssistantStream Stream(Model model, IReadOnlyList<Message> messages, StreamOptions options, CancellationToken ct) =>
        AssistantStream.Run(model, b => RunAsync(b, model, messages, options, ct), ct);

    static async Task RunAsync(ResponseBuilder b, Model model, IReadOnlyList<Message> messages, StreamOptions o, CancellationToken ct)
    {
        var bearer = o.ApiKey is { Length: > 0 } ? o.ApiKey : o.GetEnv("AWS_BEARER_TOKEN_BEDROCK");
        var creds = bearer is null ? await AwsCredentials.ResolveAsync(o, ct) : null;
        var region = Regex.Match(model.Id, @"^arn:aws[\w-]*:bedrock:([\w-]+):") is { Success: true } arn ? arn.Groups[1].Value
            : o.GetEnv("AWS_REGION") ?? o.GetEnv("AWS_DEFAULT_REGION") ?? AwsCredentials.ProfileRegion(o) ?? "us-east-1";
        var root = o.GetEnv("AWS_ENDPOINT_URL_BEDROCK_RUNTIME") ?? $"https://bedrock-runtime.{region}.amazonaws.com";
        var url = $"{root.TrimEnd('/')}/model/{Uri.EscapeDataString(model.Id)}/converse-stream";
        var headers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (bearer is not null) headers["Authorization"] = "Bearer " + bearer;
        using var res = await ProviderHttp.PostAsync(model, url, BuildBody(model, messages, o), headers, o, ct, "application/vnd.amazon.eventstream",
            creds is null ? null : (req, bytes) => { SigV4.Sign(req, bytes, creds, region, "bedrock", DateTimeOffset.UtcNow); return Task.CompletedTask; });

        var m = b.Message;
        b.Start();
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        await foreach (var (type, isException, data) in EventStream.ReadAsync(stream, ct))
        {
            if (isException) throw new ProviderException($"{type}: {data.Get("message").Str() ?? data?.ToJsonString()}");
            if (data is not null && o.OnProviderEvent is not null) await o.OnProviderEvent(data, model);
            var key = (data.Get("contentBlockIndex").Int() ?? 0).ToString();
            switch (type)
            {
                case "contentBlockStart":
                    if (data.Get("start").Get("toolUse") is { } tu) b.ToolStart(key, tu.Get("toolUseId").Str() ?? "", tu.Get("name").Str() ?? "");
                    break;
                case "contentBlockDelta":
                    var d = data.Get("delta");
                    b.Text(d.Get("text").Str());
                    b.ToolDelta(key, d.Get("toolUse").Get("input").Str());
                    if (d.Get("reasoningContent") is { } rc)
                    {
                        b.Thinking(rc.Get("text").Str());
                        if (rc.Get("signature").Str() is { } sig) b.ThinkingSignature(sig, append: true);
                        if (rc.Get("redactedContent").Str() is { } red) b.ThinkingSignature(red, redacted: true);
                    }
                    break;
                case "contentBlockStop": if (b.HasTool(key)) b.ToolEnd(key); else b.CloseOpen(); break;
                case "messageStop":
                    m.RawStopReason = data.Get("stopReason").Str();
                    m.StopReason = m.RawStopReason switch
                    {
                        "tool_use" => StopReason.ToolUse, "max_tokens" => StopReason.Length, "end_turn" or "stop_sequence" => StopReason.Stop,
                        "model_context_window_exceeded" => throw new ProviderException("model_context_window_exceeded"),
                        _ => throw new ProviderException("Provider stopped the response: " + m.RawStopReason),
                    };
                    break;
                case "metadata":
                    var u = data.Get("usage");
                    m.Usage.Input = u.Get("inputTokens").Long(); m.Usage.Output = u.Get("outputTokens").Long();
                    m.Usage.CacheRead = u.Get("cacheReadInputTokens").Long(); m.Usage.CacheWrite = u.Get("cacheWriteInputTokens").Long();
                    m.Usage.TotalTokens = u.Get("totalTokens").Long();
                    break;
            }
        }
        if (m.StopReason == StopReason.Pending) throw new ProviderException("Provider stream ended before the response was complete");
    }

    static JsonObject BuildBody(Model model, IReadOnlyList<Message> messages, StreamOptions o)
    {
        var (system, tools, rest) = Transcript.Resolve(messages);
        var claude = model.Id.Contains("anthropic") || model.Id.Contains("claude");
        var cache = o.CacheRetention != CacheRetention.None && (claude || model.PromptCache is not null);
        JsonObject Point()
        {
            var p = new JsonObject { ["type"] = "default" };
            if (o.CacheRetention == CacheRetention.Long && claude) p["ttl"] = "1h";
            return new JsonObject { ["cachePoint"] = p };
        }
        static JsonNode Part(ContentBlock c) => c is ImageContent i
            ? new JsonObject { ["image"] = new JsonObject { ["format"] = i.MimeType.Split('/')[^1].Replace("jpg", "jpeg"), ["source"] = new JsonObject { ["bytes"] = i.Data } } }
            : new JsonObject { ["text"] = ((TextContent)c).Text };

        var msgs = new List<JsonObject>();
        void Add(string role, IEnumerable<JsonNode> parts)
        {
            var list = parts.ToList();
            if (list.Count == 0) return;
            if (msgs.LastOrDefault() is { } last && last["role"].Str() == role) foreach (var p in list) ((JsonArray)last["content"]!).Add(p);
            else msgs.Add(new JsonObject { ["role"] = role, ["content"] = new JsonArray([.. list]) });
        }
        foreach (var msg in MessageTransform.Apply(rest, model, id => Regex.Replace(id, "[^a-zA-Z0-9_-]", "_") is var s && s.Length > 64 ? s[..64] : s))
            switch (msg)
            {
                case UserMessage u: Add("user", u.Content.Where(c => c is not TextContent { Text: var t } || !string.IsNullOrWhiteSpace(t)).Select(Part)); break;
                case AssistantMessage a:
                    Add("assistant", a.Content.Select(JsonNode? (c) => c switch
                    {
                        TextContent t when !string.IsNullOrWhiteSpace(t.Text) => Part(t),
                        ThinkingContent when !model.Compat("supportsReasoningReplay", true) => null,
                        ThinkingContent { Redacted: true } t => new JsonObject { ["reasoningContent"] = new JsonObject { ["redactedContent"] = t.ThinkingSignature } },
                        ThinkingContent { Thinking.Length: > 0 } t when !claude || t.ThinkingSignature is not null => new JsonObject { ["reasoningContent"] = new JsonObject { ["reasoningText"] = Reasoning(t) } },
                        ToolCall tc => new JsonObject { ["toolUse"] = new JsonObject { ["toolUseId"] = tc.Id, ["name"] = tc.Name, ["input"] = tc.Arguments.DeepClone() } },
                        _ => null,
                    }).OfType<JsonNode>());
                    break;
                case ToolResultMessage t:
                    var inner = t.Content.Where(c => c is ImageContent && !(claude && t.IsError) || c is TextContent { Text: var x } && !string.IsNullOrWhiteSpace(x)).Select(Part).ToList();
                    if (inner.Count == 0) inner.Add(new JsonObject { ["text"] = "(no tool output)" });
                    Add("user", [new JsonObject { ["toolResult"] = new JsonObject { ["toolUseId"] = t.ToolCallId, ["content"] = new JsonArray([.. inner]), ["status"] = t.IsError ? "error" : "success" } }]);
                    break;
            }
        if (cache && msgs.LastOrDefault(x => x["role"].Str() == "user") is { } lu) ((JsonArray)lu["content"]!).Add(Point());

        var max = o.OutputLimit(model, messages);
        var body = new JsonObject { ["messages"] = new JsonArray([.. msgs]) };
        if (system.Length > 0) { var s = new JsonArray(new JsonObject { ["text"] = system }); if (cache) s.Add(Point()); body["system"] = s; }
        if (tools.Count > 0)
            body["toolConfig"] = new JsonObject { ["tools"] = new JsonArray(tools.Select(t => (JsonNode)new JsonObject { ["toolSpec"] = new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["inputSchema"] = new JsonObject { ["json"] = t.Parameters.DeepClone() } } }).ToArray()) };
        var extra = new JsonObject();
        if (model.Reasoning && o.Reasoning != ThinkingLevel.Off && claude)
        {
            if (model.ThinkingLevelMap?.Count > 0 && model.ThinkingLevelMap.Keys.Any(k => k is "xhigh" or "max"))
            {
                extra["thinking"] = new JsonObject { ["type"] = "adaptive", ["display"] = "summarized" };
                extra["output_config"] = new JsonObject { ["effort"] = o.Reasoning == ThinkingLevel.Minimal ? "low" : model.Effort(o.Reasoning) };
            }
            else
            {
                var budget = Math.Min(ThinkingLevels.Budget(o.Reasoning, o.ThinkingBudgets), Math.Max(0, max - 1024));
                if (budget >= 1024) { extra["thinking"] = new JsonObject { ["type"] = "enabled", ["budget_tokens"] = budget }; extra["anthropic_beta"] = new JsonArray("interleaved-thinking-2025-05-14"); }
            }
        }
        else if (model.Reasoning && o.Reasoning != ThinkingLevel.Off && model.Id.Contains("openai.")) extra["reasoning_effort"] = model.Effort(o.Reasoning);
        var inf = new JsonObject { ["maxTokens"] = max };
        if (o.Temperature is { } temp && extra.Count == 0) inf["temperature"] = temp;
        body["inferenceConfig"] = inf;
        if (extra.Count > 0) body["additionalModelRequestFields"] = extra;
        return body;
    }

    static JsonObject Reasoning(ThinkingContent t)
    {
        var o = new JsonObject { ["text"] = t.Thinking };
        if (t.ThinkingSignature is { Length: > 0 } s) o["signature"] = s;
        return o;
    }
}

/// <summary>Decoder for the binary <c>vnd.amazon.eventstream</c> framing.</summary>
public static class EventStream
{
    public static async IAsyncEnumerable<(string Type, bool IsException, JsonNode? Data)> ReadAsync(Stream s, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var prelude = new byte[12];
        while (true)
        {
            var read = await s.ReadAtLeastAsync(prelude, 12, false, ct);
            if (read == 0) yield break;
            if (read < 12) throw new IOException("truncated event stream");
            var total = BinaryPrimitives.ReadInt32BigEndian(prelude);
            var headerLen = BinaryPrimitives.ReadInt32BigEndian(prelude.AsSpan(4));
            if (total < 16 || total > 32 << 20 || headerLen > total - 16) throw new IOException("invalid event stream frame");
            var rest = new byte[total - 12];
            await s.ReadExactlyAsync(rest, ct);
            string type = "", kind = "event";
            for (var i = 0; i < headerLen;)
            {
                var nameLen = rest[i++];
                var name = Encoding.UTF8.GetString(rest, i, nameLen); i += nameLen;
                var vt = rest[i++];
                if (vt == 7)
                {
                    var len = BinaryPrimitives.ReadUInt16BigEndian(rest.AsSpan(i)); i += 2;
                    var value = Encoding.UTF8.GetString(rest, i, len); i += len;
                    if (name is ":event-type" or ":exception-type" or ":error-code") type = value;
                    if (name == ":message-type") kind = value;
                }
                else i += vt switch { 0 or 1 => 0, 2 => 1, 3 => 2, 4 => 4, 5 or 8 => 8, 9 => 16, 6 => 2 + BinaryPrimitives.ReadUInt16BigEndian(rest.AsSpan(i)), _ => throw new IOException("invalid event stream header") };
            }
            var payload = rest.AsSpan(headerLen, rest.Length - headerLen - 4);
            yield return (type, kind != "event", payload.Length == 0 ? null : JsonNode.Parse(payload));
        }
    }
}

public sealed record AwsCredentialSet(string AccessKey, string SecretKey, string? SessionToken);

/// <summary>The common parts of the AWS credential chain: environment, shared profile files, <c>credential_process</c>, the CLI (SSO, assumed roles) and container roles.</summary>
public static class AwsCredentials
{
    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    static Dictionary<string, Dictionary<string, string>> ReadIni(string path)
    {
        var r = new Dictionary<string, Dictionary<string, string>>();
        if (!File.Exists(path)) return r;
        Dictionary<string, string>? cur = null;
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line[0] == '[') { var n = line.Trim('[', ']').Trim(); if (n.StartsWith("profile ")) n = n[8..].Trim(); r[n] = cur = []; }
            else if (cur is not null && line.IndexOf('=') is > 0 and var eq) cur[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        return r;
    }

    static string Profile(StreamOptions o) => o.GetEnv("AWS_PROFILE") ?? "default";
    static Dictionary<string, string>? Config(StreamOptions o) => ReadIni(o.GetEnv("AWS_CONFIG_FILE") ?? Path.Combine(Home, ".aws", "config")).GetValueOrDefault(Profile(o));
    public static string? ProfileRegion(StreamOptions o) => Config(o)?.GetValueOrDefault("region");

    public static async Task<AwsCredentialSet> ResolveAsync(StreamOptions o, CancellationToken ct)
    {
        if (o.Env?.ContainsKey("AWS_PROFILE") != true && o.GetEnv("AWS_ACCESS_KEY_ID") is { } ak && o.GetEnv("AWS_SECRET_ACCESS_KEY") is { } sk) return new(ak, sk, o.GetEnv("AWS_SESSION_TOKEN"));
        var profile = Profile(o);
        var file = ReadIni(o.GetEnv("AWS_SHARED_CREDENTIALS_FILE") ?? Path.Combine(Home, ".aws", "credentials")).GetValueOrDefault(profile);
        var config = Config(o);
        foreach (var p in new[] { file, config })
            if (p is not null && p.TryGetValue("aws_access_key_id", out var a) && p.TryGetValue("aws_secret_access_key", out var s)) return new(a, s, p.GetValueOrDefault("aws_session_token"));
        if (o.GetEnv("AWS_CONTAINER_CREDENTIALS_RELATIVE_URI") is { } rel) return Parse(await ProviderHttp.Client(o).GetStringAsync("http://169.254.170.2" + rel, ct));
        if (o.GetEnv("AWS_CONTAINER_CREDENTIALS_FULL_URI") is { } full)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, full);
            var auth = o.GetEnv("AWS_CONTAINER_AUTHORIZATION_TOKEN") ?? (o.GetEnv("AWS_CONTAINER_AUTHORIZATION_TOKEN_FILE") is { } tf ? (await File.ReadAllTextAsync(tf, ct)).Trim() : null);
            if (auth is not null) req.Headers.TryAddWithoutValidation("Authorization", auth);
            using var res = await ProviderHttp.Client(o).SendAsync(req, ct);
            return Parse(await res.EnsureSuccessStatusCode().Content.ReadAsStringAsync(ct));
        }
        if (config is not null)
        {
            // SSO sessions and assumed roles are resolved by the AWS CLI, which owns their caches.
            var psi = config.TryGetValue("credential_process", out var cp)
                ? (OperatingSystem.IsWindows() ? new ProcessStartInfo("cmd.exe", ["/c", cp]) : new ProcessStartInfo("/bin/sh", ["-c", cp]))
                : new ProcessStartInfo("aws", ["configure", "export-credentials", "--profile", profile, "--format", "process"]);
            psi.RedirectStandardOutput = psi.RedirectStandardError = true;
            try
            {
                using var p = Process.Start(psi)!;
                var err = p.StandardError.ReadToEndAsync(ct);
                var text = await p.StandardOutput.ReadToEndAsync(ct);
                await p.WaitForExitAsync(ct);
                if (p.ExitCode == 0) return Parse(text);
                throw new ProviderException("AWS credentials could not be resolved: " + (await err).Trim());
            }
            catch (System.ComponentModel.Win32Exception) { }
        }
        throw new ProviderException("No AWS credentials found. Set AWS_BEARER_TOKEN_BEDROCK, AWS_PROFILE or AWS access keys.");
    }

    static AwsCredentialSet Parse(string json)
    {
        var n = JsonNode.Parse(json);
        return new(n.Get("AccessKeyId").Str() ?? throw new ProviderException("AWS credential source returned no access key"), n.Get("SecretAccessKey").Str()!, (n.Get("SessionToken") ?? n.Get("Token")).Str());
    }
}

public static class SigV4
{
    static byte[] Hmac(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));
    static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    public static void Sign(HttpRequestMessage req, byte[] body, AwsCredentialSet c, string region, string service, DateTimeOffset now)
    {
        var amzDate = now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'");
        var day = amzDate[..8];
        req.Headers.Remove("Authorization");
        req.Headers.Remove("x-amz-date");
        req.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        if (c.SessionToken is not null) { req.Headers.Remove("x-amz-security-token"); req.Headers.TryAddWithoutValidation("x-amz-security-token", c.SessionToken); }
        var signed = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["host"] = req.RequestUri!.IsDefaultPort ? req.RequestUri.Host : req.RequestUri.Authority, ["x-amz-date"] = amzDate };
        if (c.SessionToken is not null) signed["x-amz-security-token"] = c.SessionToken;
        // Every service except S3 signs the path with each already-escaped segment escaped once more.
        var path = string.Join("/", req.RequestUri.AbsolutePath.Split('/').Select(Uri.EscapeDataString));
        var query = string.Join("&", req.RequestUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));
        var names = string.Join(";", signed.Keys);
        var canonical = $"{req.Method}\n{path}\n{query}\n{string.Concat(signed.Select(h => $"{h.Key}:{h.Value.Trim()}\n"))}\n{names}\n{Hex(SHA256.HashData(body))}";
        var scope = $"{day}/{region}/{service}/aws4_request";
        var toSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{scope}\n{Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";
        var key = Hmac(Hmac(Hmac(Hmac(Encoding.UTF8.GetBytes("AWS4" + c.SecretKey), day), region), service), "aws4_request");
        req.Headers.TryAddWithoutValidation("Authorization", $"AWS4-HMAC-SHA256 Credential={c.AccessKey}/{scope}, SignedHeaders={names}, Signature={Hex(Hmac(key, toSign))}");
    }
}
