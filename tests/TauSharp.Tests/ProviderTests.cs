using System.Buffers.Binary;
using System.Text;

namespace TauSharp.Tests;

/// <summary>Each API against replies in the format of its real service: what is sent, and what becomes of the answer.</summary>
public sealed class ProviderTests : IDisposable
{
    readonly StubServer _server = new();
    public void Dispose() => _server.Dispose();

    static readonly Tool Weather = new() { Name = "weather", Description = "Weather of a city", Parameters = S.Object(("city", S.String("City"), true)) };
    static List<Message> Conversation(params Message[] more) => Transcript.Of("Be brief.", [Weather], [new UserMessage("Weather in Paris?"), .. more]);
    Model Model(string api, string provider = "test", bool reasoning = true, string? url = null) => new()
    {
        Id = "m-1", Name = "M", Api = api, Provider = provider, BaseUrl = url ?? _server.Url, Reasoning = reasoning, ContextWindow = 100_000, MaxTokens = 32_000, Input = ["text", "image"],
        Cost = new() { Input = 1, Output = 10 },
    };

    static ModelRegistry Registry()
    {
        var r = new ModelRegistry(new MemoryCredentialStore(), providers: []); // No built-in providers, so that keys in the environment are never used.
        return r;
    }

    async Task<AssistantMessage> Ask(Model m, List<Message>? messages = null, StreamOptions? o = null)
    {
        var registry = Registry();
        registry.Register(new ProviderDefinition { Id = m.Provider, Name = m.Provider, Models = [m], ResolveAuth = _ => new("key-1") });
        var env = new Dictionary<string, string> { ["AWS_ENDPOINT_URL_BEDROCK_RUNTIME"] = _server.Url, ["AWS_ACCESS_KEY_ID"] = "AK", ["AWS_SECRET_ACCESS_KEY"] = "SK", ["AWS_REGION"] = "eu-west-1" };
        var stream = registry.Stream(m, messages ?? Conversation(), (o ?? new()) with { Reasoning = ThinkingLevel.Medium, SessionId = "s-1", Env = env });
        var kinds = new List<string>();
        await foreach (var e in stream) kinds.Add(e.Type);
        var result = await stream.Result;
        if (result.StopReason != StopReason.Error) Assert.Equal("start", kinds[0]);
        Assert.Equal(result.StopReason is StopReason.Error or StopReason.Aborted ? "error" : "done", kinds[^1]);
        return result;
    }

    /// <summary>Every format says the same: a thought, a sentence and a tool call.</summary>
    static void AssertAnswer(AssistantMessage m, bool thinking = true)
    {
        Assert.True(m.ErrorMessage is null, m.ErrorMessage);
        Assert.Equal(StopReason.ToolUse, m.StopReason);
        if (thinking) Assert.Equal("Let me look.", string.Concat(m.Content.OfType<ThinkingContent>().Select(t => t.Thinking)));
        Assert.Equal("Checking Paris.", m.Text);
        var call = Assert.Single(m.ToolCalls);
        Assert.Equal("weather", call.Name); Assert.Equal("Paris", call.Arguments["city"]!.GetValue<string>()); Assert.NotEmpty(call.Id);
        Assert.Equal(20, m.Usage.Output); Assert.Equal(70, m.Usage.Input); Assert.Equal(30, m.Usage.CacheRead);
        Assert.True(m.Usage.Cost.Total > 0);
    }

    static List<Message> WithResult(AssistantMessage answer) => Conversation(answer,
        new ToolResultMessage { ToolCallId = answer.ToolCalls.First().Id, ToolName = "weather", Content = [new TextContent("18 degrees"), new ImageContent("iVBORw0KGgo=", "image/png")] });

    [Fact]
    public async Task A_reported_cost_replaces_the_list_price()
    {
        const string answer = """{"choices":[{"index":0,"delta":{"content":"Hi"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1000,"completion_tokens":10""";
        _server.Sse(answer + ""","cost":0.0004}}""" + "\n[DONE]");
        var reported = (await Ask(Model("openai-completions"))).Usage.Cost;
        Assert.Equal((0.0004, true), (reported.Total, reported.TotalFromProvider));
        _server.Sse(answer + "}}\n[DONE]");
        var listed = (await Ask(Model("openai-completions"))).Usage.Cost;
        Assert.Equal(0.0011, listed.Total, 6);
        Assert.NotEqual(true, listed.TotalFromProvider);
    }

    [Fact]
    public async Task Sessions_that_share_a_registry_do_not_remove_each_others_providers()
    {
        var r = Registry();
        object first = new(), second = new();
        ProviderDefinition Local() => new()
        {
            Id = "local", ResolveAuth = _ => new("none"),
            RefreshModels = (_, _) => Task.FromResult<IReadOnlyList<Model>>([new Model { Id = "m", Name = "m", Provider = "local", Api = "openai-completions", BaseUrl = "http://local" }]),
        };
        r.Register(Local(), first);
        Assert.Empty(await r.RefreshAsync(["local"]));
        r.Register(Local(), second);
        Assert.Single(r.GetModels("local"));
        r.Unregister("local", first);
        Assert.Single(r.GetModels("local"));
        r.Unregister("local", second);
        Assert.Null(r.GetProvider("local"));
    }

    [Fact]
    public async Task Anthropic()
    {
        const string stream = """
            message_start|{"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"m-1","content":[],"stop_reason":null,"usage":{"input_tokens":70,"cache_read_input_tokens":30,"cache_creation_input_tokens":0,"output_tokens":1}}}
            content_block_start|{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}
            ping|{"type":"ping"}
            content_block_delta|{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"Let me "}}
            content_block_delta|{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"look."}}
            content_block_delta|{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"c2ln"}}
            content_block_stop|{"type":"content_block_stop","index":0}
            content_block_start|{"type":"content_block_start","index":1,"content_block":{"type":"text","text":""}}
            content_block_delta|{"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"Checking Paris."}}
            content_block_stop|{"type":"content_block_stop","index":1}
            content_block_start|{"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"toolu_1","name":"weather","input":{}}}
            content_block_delta|{"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"{\"city\": \"Pa"}}
            content_block_delta|{"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"ris\"}"}}
            content_block_stop|{"type":"content_block_stop","index":2}
            message_delta|{"type":"message_delta","delta":{"stop_reason":"tool_use","stop_sequence":null},"usage":{"output_tokens":20}}
            message_stop|{"type":"message_stop"}
            """;
        var model = Model("anthropic-messages", "anthropic");
        var m = await Ask(_server.Sse(stream) is var _ ? model : model);
        AssertAnswer(m);
        Assert.Equal("c2ln", m.Content.OfType<ThinkingContent>().Single().ThinkingSignature);
        var r = _server.Last;
        Assert.Equal("/v1/messages", r.Url); Assert.Equal("key-1", r.Headers["x-api-key"]); Assert.NotNull(r.Headers["anthropic-version"]);
        Assert.Contains("Be brief.", r.Json["system"]!.ToJsonString()); Assert.Equal("weather", r.Json["tools"]![0]!["name"]!.GetValue<string>());
        Assert.Contains("city", r.Json["tools"]![0]!["input_schema"]!["properties"]!.ToJsonString());

        _server.Sse(stream); await Ask(model, WithResult(m));
        var messages = _server.Last.Json["messages"]!.AsArray();
        Assert.Equal(["user", "assistant", "user"], messages.Select(x => x!["role"]!.GetValue<string>()));
        Assert.Equal(["thinking", "text", "tool_use"], messages[1]!["content"]!.AsArray().Select(x => x!["type"]!.GetValue<string>()));
        var result = messages[2]!["content"]![0]!;
        Assert.Equal("tool_result", result["type"]!.GetValue<string>()); Assert.Equal("toolu_1", result["tool_use_id"]!.GetValue<string>()); Assert.Contains("image/png", result.ToJsonString());
    }

    [Fact]
    public async Task OpenAICompletions()
    {
        const string stream = """
            {"id":"c1","model":"m-1","choices":[{"index":0,"delta":{"role":"assistant","reasoning_content":"Let me "}}]}
            {"id":"c1","model":"m-1","choices":[{"index":0,"delta":{"reasoning_content":"look."}}]}
            {"id":"c1","model":"m-1","choices":[{"index":0,"delta":{"content":"Checking Paris."}}]}
            {"id":"c1","model":"m-1","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"weather","arguments":""}}]}}]}
            {"id":"c1","model":"m-1","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{\"city\":"}}]}}]}
            {"id":"c1","model":"m-1","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"Paris\"}"}}]}}]}
            {"id":"c1","model":"m-1","choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}
            {"id":"c1","model":"m-1","choices":[],"usage":{"prompt_tokens":100,"completion_tokens":20,"total_tokens":120,"prompt_tokens_details":{"cached_tokens":30}}}
            [DONE]
            """;
        _server.Sse(stream); var model = Model("openai-completions", url: _server.Url + "/v1");
        var m = await Ask(model); AssertAnswer(m);
        var r = _server.Last;
        Assert.Equal("/v1/chat/completions", r.Url); Assert.Equal("Bearer key-1", r.Headers["Authorization"]);
        Assert.Equal("weather", r.Json["tools"]![0]!["function"]!["name"]!.GetValue<string>());
        _server.Sse(stream); await Ask(model, WithResult(m));
        var roles = _server.Last.Json["messages"]!.AsArray().Select(x => x!["role"]!.GetValue<string>()).ToList();
        Assert.Equal("user", roles[1]); Assert.Equal("assistant", roles[2]); Assert.Equal("tool", roles[3]);
        Assert.Contains("data:image/png;base64,iVBORw0KGgo=", _server.Last.Text);
        Assert.Equal("call_1", _server.Last.Json["messages"]![3]!["tool_call_id"]!.GetValue<string>());
    }

    const string Responses = """
        response.created|{"type":"response.created","response":{"id":"resp_1","status":"in_progress","model":"m-1"}}
        response.output_item.added|{"type":"response.output_item.added","output_index":0,"item":{"type":"reasoning","id":"rs_1","summary":[]}}
        response.reasoning_summary_part.added|{"type":"response.reasoning_summary_part.added","item_id":"rs_1","output_index":0,"summary_index":0,"part":{"type":"summary_text","text":""}}
        response.reasoning_summary_text.delta|{"type":"response.reasoning_summary_text.delta","item_id":"rs_1","output_index":0,"summary_index":0,"delta":"Let me look."}
        response.reasoning_summary_part.done|{"type":"response.reasoning_summary_part.done","item_id":"rs_1","output_index":0,"summary_index":0,"part":{"type":"summary_text","text":"Let me look."}}
        response.output_item.done|{"type":"response.output_item.done","output_index":0,"item":{"type":"reasoning","id":"rs_1","summary":[{"type":"summary_text","text":"Let me look."}],"encrypted_content":"ZW5j"}}
        response.output_item.added|{"type":"response.output_item.added","output_index":1,"item":{"type":"message","id":"msg_1","role":"assistant","status":"in_progress","content":[]}}
        response.content_part.added|{"type":"response.content_part.added","item_id":"msg_1","output_index":1,"content_index":0,"part":{"type":"output_text","text":"","annotations":[]}}
        response.output_text.delta|{"type":"response.output_text.delta","item_id":"msg_1","output_index":1,"content_index":0,"delta":"Checking "}
        response.output_text.delta|{"type":"response.output_text.delta","item_id":"msg_1","output_index":1,"content_index":0,"delta":"Paris."}
        response.output_item.done|{"type":"response.output_item.done","output_index":1,"item":{"type":"message","id":"msg_1","role":"assistant","status":"completed","content":[{"type":"output_text","text":"Checking Paris.","annotations":[]}]}}
        response.output_item.added|{"type":"response.output_item.added","output_index":2,"item":{"type":"function_call","id":"fc_1","call_id":"call_1","name":"weather","arguments":""}}
        response.function_call_arguments.delta|{"type":"response.function_call_arguments.delta","item_id":"fc_1","output_index":2,"delta":"{\"city\":\"Paris\"}"}
        response.function_call_arguments.done|{"type":"response.function_call_arguments.done","item_id":"fc_1","output_index":2,"arguments":"{\"city\":\"Paris\"}"}
        response.output_item.done|{"type":"response.output_item.done","output_index":2,"item":{"type":"function_call","id":"fc_1","call_id":"call_1","name":"weather","arguments":"{\"city\":\"Paris\"}","status":"completed"}}
        response.completed|{"type":"response.completed","response":{"id":"resp_1","status":"completed","model":"m-1","usage":{"input_tokens":100,"input_tokens_details":{"cached_tokens":30},"output_tokens":20,"output_tokens_details":{"reasoning_tokens":5},"total_tokens":120}}}
        """;

    [Fact]
    public async Task OpenAIResponses()
    {
        _server.Sse(Responses); var model = Model("openai-responses", "openai", url: _server.Url + "/v1");
        var m = await Ask(model); AssertAnswer(m); Assert.Equal(5, m.Usage.Reasoning);
        Assert.Equal("/v1/responses", _server.Last.Url); Assert.Equal("weather", _server.Last.Json["tools"]![0]!["name"]!.GetValue<string>());
        _server.Sse(Responses); await Ask(model, WithResult(m));
        var types = _server.Last.Json["input"]!.AsArray().Select(x => x!["type"]?.GetValue<string>() ?? x!["role"]!.GetValue<string>()).ToList();
        Assert.Contains("reasoning", types); Assert.Contains("function_call", types); Assert.Contains("function_call_output", types);
        Assert.Contains("ZW5j", _server.Last.Text); Assert.Contains("data:image/png;base64,iVBORw0KGgo=", _server.Last.Text);
    }

    [Fact]
    public async Task AzureResponses()
    {
        _server.Sse(Responses); var m = await Ask(Model("azure-openai-responses", "azure-openai-responses", url: _server.Url + "/openai/v1")); AssertAnswer(m);
        Assert.StartsWith("/openai/v1/responses", _server.Last.Url); Assert.Equal("key-1", _server.Last.Headers["api-key"]);
    }

    [Fact]
    public async Task Google()
    {
        const string stream = """
            {"candidates":[{"content":{"role":"model","parts":[{"text":"Let me look.","thought":true}]}}],"modelVersion":"m-1","responseId":"r1"}
            {"candidates":[{"content":{"role":"model","parts":[{"text":"Checking Paris."}]}}]}
            {"candidates":[{"content":{"role":"model","parts":[{"functionCall":{"name":"weather","args":{"city":"Paris"}},"thoughtSignature":"c2ln"}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":100,"cachedContentTokenCount":30,"candidatesTokenCount":15,"thoughtsTokenCount":5,"totalTokenCount":120}}
            """;
        _server.Sse(stream); var model = Model("google-generative-ai", "google", url: _server.Url + "/v1beta");
        var m = await Ask(model); AssertAnswer(m);
        Assert.Equal("/v1beta/models/m-1:streamGenerateContent?alt=sse", _server.Last.Url); Assert.Equal("key-1", _server.Last.Headers["x-goog-api-key"]);
        Assert.Contains("Be brief.", _server.Last.Json["systemInstruction"]!.ToJsonString());
        _server.Sse(stream); await Ask(model, WithResult(m));
        var contents = _server.Last.Json["contents"]!.AsArray();
        Assert.Equal("model", contents[1]!["role"]!.GetValue<string>()); Assert.Contains("c2ln", contents[1]!.ToJsonString()); Assert.Contains("functionResponse", contents[2]!.ToJsonString());
    }

    [Fact]
    public async Task Mistral()
    {
        const string stream = """
            {"id":"m1","model":"m-1","choices":[{"index":0,"delta":{"role":"assistant","content":[{"type":"thinking","thinking":[{"type":"text","text":"Let me look."}]}]},"finish_reason":null}]}
            {"id":"m1","model":"m-1","choices":[{"index":0,"delta":{"content":"Checking Paris."},"finish_reason":null}]}
            {"id":"m1","model":"m-1","choices":[{"index":0,"delta":{"tool_calls":[{"id":"abcdefghi","function":{"name":"weather","arguments":"{\"city\":\"Paris\"}"},"index":0}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":100,"completion_tokens":20,"total_tokens":120,"prompt_tokens_details":{"cached_tokens":30}}}
            [DONE]
            """;
        _server.Sse(stream); var m = await Ask(Model("mistral-conversations", "mistral")); AssertAnswer(m);
        Assert.Equal("/v1/chat/completions", _server.Last.Url);
    }

    [Fact]
    public async Task Bedrock()
    {
        // The checksums stay zero, as the reader relies on TLS for that.
        static byte[] Frame(string type, string json)
        {
            var headers = new MemoryStream();
            foreach (var (k, v) in new[] { (":event-type", type), (":content-type", "application/json"), (":message-type", "event") })
            {
                headers.WriteByte((byte)k.Length); headers.Write(Encoding.ASCII.GetBytes(k)); headers.WriteByte(7);
                headers.Write([(byte)(v.Length >> 8), (byte)v.Length]); headers.Write(Encoding.ASCII.GetBytes(v));
            }
            var payload = Encoding.UTF8.GetBytes(json); var total = 12 + (int)headers.Length + payload.Length + 4; var frame = new byte[total];
            BinaryPrimitives.WriteInt32BigEndian(frame, total); BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), (int)headers.Length);
            headers.ToArray().CopyTo(frame, 12); payload.CopyTo(frame, 12 + (int)headers.Length);
            return frame;
        }
        byte[][] frames =
        [
            Frame("messageStart", """{"role":"assistant"}"""),
            Frame("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"reasoningContent":{"text":"Let me look."}}}"""),
            Frame("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"reasoningContent":{"signature":"c2ln"}}}"""),
            Frame("contentBlockStop", """{"contentBlockIndex":0}"""),
            Frame("contentBlockDelta", """{"contentBlockIndex":1,"delta":{"text":"Checking Paris."}}"""),
            Frame("contentBlockStop", """{"contentBlockIndex":1}"""),
            Frame("contentBlockStart", """{"contentBlockIndex":2,"start":{"toolUse":{"toolUseId":"tooluse_1","name":"weather"}}}"""),
            Frame("contentBlockDelta", """{"contentBlockIndex":2,"delta":{"toolUse":{"input":"{\"city\":\"Paris\"}"}}}"""),
            Frame("contentBlockStop", """{"contentBlockIndex":2}"""),
            Frame("messageStop", """{"stopReason":"tool_use"}"""),
            Frame("metadata", """{"usage":{"inputTokens":70,"outputTokens":20,"totalTokens":120,"cacheReadInputTokens":30}}"""),
        ];
        _server.Reply([.. frames.SelectMany(f => f)], "application/vnd.amazon.eventstream");
        var model = Model("bedrock-converse-stream", "amazon-bedrock") with { Id = "anthropic.claude-x-v1:0" };
        var m = await Ask(model); AssertAnswer(m);
        Assert.Equal("/model/anthropic.claude-x-v1%3A0/converse-stream", _server.Last.Url);
        Assert.Equal("weather", _server.Last.Json["toolConfig"]!["tools"]![0]!["toolSpec"]!["name"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("anthropic-messages"), InlineData("openai-completions"), InlineData("openai-responses"), InlineData("google-generative-ai"), InlineData("mistral-conversations"), InlineData("bedrock-converse-stream")]
    public async Task ErrorsKeepTheServersMessage(string api)
    {
        _server.Reply("""{"type":"error","message":"Model is overloaded","error":{"type":"overloaded_error","message":"Model is overloaded"}}""", 529);
        var m = await Ask(Model(api));
        Assert.Equal(StopReason.Error, m.StopReason); Assert.Contains("overloaded", m.ErrorMessage); Assert.True(ModelFailures.IsRetryable(m), m.ErrorMessage);
    }

    [Theory]
    [InlineData("anthropic-messages", 400, """{"type":"error","error":{"type":"invalid_request_error","message":"prompt is too long: 210000 tokens > 200000 maximum"}}""")]
    [InlineData("openai-completions", 400, """{"error":{"message":"This model's maximum context length is 128000 tokens. However, your messages resulted in 130000 tokens.","type":"invalid_request_error","code":"context_length_exceeded"}}""")]
    [InlineData("openai-responses", 400, """{"error":{"message":"Your input exceeds the context window of this model.","type":"invalid_request_error"}}""")]
    [InlineData("google-generative-ai", 400, """{"error":{"code":400,"message":"The input token count (1196265) exceeds the maximum number of tokens allowed (1048575).","status":"INVALID_ARGUMENT"}}""")]
    public async Task OverflowIsRecognized(string api, int status, string body)
    {
        _server.Reply(body, status);
        var m = await Ask(Model(api));
        Assert.True(ModelFailures.IsOverflow(m, 100_000), m.ErrorMessage); Assert.False(ModelFailures.IsRetryable(m));
    }

    [Fact]
    public async Task ABrokenStreamIsAnError()
    {
        _server.Sse("""message_start|{"type":"message_start","message":{"id":"msg_1","usage":{"input_tokens":1,"output_tokens":1}}}""");
        var m = await Ask(Model("anthropic-messages"));
        Assert.Equal(StopReason.Error, m.StopReason);
    }

    [Fact]
    public async Task ThoughtsOfAnotherModelAreNotReplayedAsItsOwn()
    {
        var other = new AssistantMessage { Api = "openai-responses", Provider = "openai", Model = "gpt", StopReason = StopReason.Stop, Content = [new ThinkingContent { Thinking = "Hm", ThinkingSignature = "{\"id\":\"rs\"}" }, new TextContent("Hello")] };
        _server.Sse("""message_start|{"type":"message_start","message":{"id":"m"}}""");
        await Ask(Model("anthropic-messages", "anthropic"), Conversation(other, new UserMessage("Go on")));
        Assert.DoesNotContain("\"signature\"", _server.Last.Text); Assert.Contains("Hello", _server.Last.Text);
    }
}
