using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Extensibility;
using TauSharp.Extensions.BuiltIn.LocalModels;

namespace TauSharp.Extensions.BuiltIn.Tests;

/// <summary>Local servers through the real registry and login, against servers that answer like LM Studio, Ollama and vLLM.</summary>
public sealed class LocalModelsTests
{
    sealed class Answers(params string[] answers) : ILoginInteraction
    {
        readonly Queue<string> _answers = new(answers);
        public readonly List<LoginPrompt> Prompts = [];
        public Task<string> PromptAsync(LoginPrompt prompt, CancellationToken ct) { Prompts.Add(prompt); return Task.FromResult(_answers.Dequeue()); }
        public void ShowUrl(string url, string? instructions) => throw new NotImplementedException();
        public void ShowDeviceCode(string userCode, string verificationUri, string? completeUri) => throw new NotImplementedException();
        public void Progress(string message) { }
    }

    /// <summary>A server with fixed pages. Like LM Studio, it can answer unknown paths with 200 and an error.</summary>
    sealed class Pages : IAsyncDisposable
    {
        public readonly ConcurrentDictionary<string, string> Json = [];
        public readonly ConcurrentQueue<string> Log = [];
        public string? Key;
        public bool UnknownIsOk;
        public readonly Server Server;
        public string Url => Server.Url;
        public Pages() => Server = new(async (request, body, response) =>
        {
            var path = request.Url!.AbsolutePath + (body.Get("model").Str() is { } m ? " " + m : "");
            Log.Enqueue(path);
            if (Key is not null && request.Headers["Authorization"] != "Bearer " + Key) await Server.Json(response, """{"error":"unauthorized"}""", 401);
            else if (Json.TryGetValue(path, out var json)) await Server.Json(response, json);
            else await Server.Json(response, """{"error":"Unexpected endpoint or method."}""", UnknownIsOk ? 200 : 404);
        });
        public ValueTask DisposeAsync() => Server.DisposeAsync();
    }

    static async Task<(ModelRegistry Registry, Host Host)> Setup(string? modelsJson = null)
    {
        var host = new Host();
        await new LocalModelsExtension().InitializeAsync(host.Api);
        var registry = new ModelRegistry(host.Credentials, modelsJson, providers: []);
        foreach (var p in host.Providers) registry.Register(p);
        return (registry, host);
    }

    static async Task<ModelRegistry> Connect(string provider, string url, string key = "")
    {
        var (registry, _) = await Setup();
        await Login.RunAsync(registry, provider, true, new Answers(url, key), default);
        return registry;
    }

    static async Task<IReadOnlyList<Model>> Models(ModelRegistry registry, string provider)
    {
        Assert.Empty(await registry.RefreshAsync([provider]));
        return registry.GetModels(provider);
    }

    const string LmStudio = """
        {"models":[
          {"type":"llm","key":"google/gemma-4-26b","display_name":"Gemma 4 26B","loaded_instances":[{"id":"google/gemma-4-26b","config":{"context_length":48000}}],"max_context_length":262144,
           "capabilities":{"vision":true,"trained_for_tool_use":true,"reasoning":{"allowed_options":["off","on"],"default":"on"}}},
          {"type":"llm","key":"openai/gpt-oss-20b","display_name":"GPT-OSS 20B","loaded_instances":[],"max_context_length":131072,
           "capabilities":{"vision":false,"trained_for_tool_use":true,"reasoning":{"allowed_options":["low","medium","high"],"default":"low"}}},
          {"type":"llm","key":"tiny","display_name":"Tiny","loaded_instances":[],"max_context_length":2048,"capabilities":{"vision":false,"trained_for_tool_use":false}},
          {"type":"embedding","key":"nomic-embed","display_name":"Nomic","loaded_instances":[],"max_context_length":2048}]}
        """;

    [Fact]
    public async Task NothingIsConfiguredUntilTheUserConnects()
    {
        var (registry, host) = await Setup();
        Assert.Equal(["lm-studio", "ollama", "openai-compatible"], host.Providers.Select(p => p.Id));
        Assert.All(host.Providers, p => { Assert.NotNull(p.LocalServer); Assert.False(registry.HasAuth(p.Id)); });
        Assert.Equal("http://127.0.0.1:1234", registry.GetProvider("lm-studio")!.LocalServer!.ResolveUrl(null));
        Assert.Null(registry.GetProvider("openai-compatible")!.LocalServer!.ResolveUrl(null));
    }

    [Fact]
    public async Task ConnectingAsksForAddressAndOptionalKey()
    {
        var (registry, host) = await Setup();
        var ui = new Answers("", "");
        await Login.RunAsync(registry, "lm-studio", true, ui, default);
        Assert.Equal([LoginPromptKind.Text, LoginPromptKind.Secret], ui.Prompts.Select(p => p.Kind));
        Assert.Equal("http://127.0.0.1:1234", ui.Prompts[0].Placeholder);
        Assert.Equal("stored credential", registry.AuthSource("lm-studio"));
        Assert.Equal("http://127.0.0.1:1234/v1", (await registry.ResolveAuthAsync("lm-studio", TestContext.Current.CancellationToken))!.BaseUrl);

        // The next login offers the address in use.
        await Login.RunAsync(registry, "lm-studio", true, new Answers("studio:9000/v1/", "secret"), default);
        ui = new Answers("", "");
        await Login.RunAsync(registry, "lm-studio", true, ui, default);
        Assert.Equal("http://studio:9000", ui.Prompts[0].Placeholder);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Login.RunAsync(registry, "openai-compatible", true, new Answers("", ""), default));
        await Assert.ThrowsAsync<ArgumentException>(() => Login.RunAsync(registry, "openai-compatible", true, new Answers("ftp://x", ""), default));
        Assert.False(registry.HasAuth("openai-compatible"));
    }

    [Fact]
    public async Task LmStudioModels()
    {
        await using var server = new Pages { UnknownIsOk = true, Json = { ["/api/v1/models"] = LmStudio } };
        var registry = await Connect("lm-studio", server.Url);
        var changed = 0; registry.Changed += () => changed++;
        var models = await Models(registry, "lm-studio");
        Assert.True(changed > 0);
        Assert.Equal(["google/gemma-4-26b", "openai/gpt-oss-20b", "tiny"], models.Select(m => m.Id));
        var (gemma, oss, tiny) = (models[0], models[1], models[2]);
        Assert.Equal(("Gemma 4 26B", 48000, "loaded", true), (gemma.Name, gemma.ContextWindow, gemma.Label, gemma.SupportsImages));
        Assert.Equal([ThinkingLevel.Off, ThinkingLevel.Medium], gemma.SupportedThinkingLevels);
        Assert.Equal("none", gemma.ThinkingLevelMap!["off"]);
        Assert.Equal((LocalProvider.AssumedContext, null, false), (oss.ContextWindow, oss.Label, oss.SupportsImages));
        Assert.Equal([ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High], oss.SupportedThinkingLevels);
        Assert.Equal((2048, false), (tiny.ContextWindow, tiny.Reasoning));
        Assert.Equal(server.Url + "/v1", gemma.BaseUrl);
    }

    [Fact]
    public async Task OlderLmStudio()
    {
        await using var server = new Pages
        {
            UnknownIsOk = true,
            Json = { ["/api/v0/models"] = """{"object":"list","data":[{"id":"qwen-vl","type":"vlm","state":"loaded","max_context_length":32768,"loaded_context_length":4096},{"id":"llama","type":"llm","state":"not-loaded","max_context_length":131072},{"id":"nomic","type":"embeddings","state":"not-loaded"}]}""" },
        };
        var models = await Models(await Connect("lm-studio", server.Url), "lm-studio");
        Assert.Equal([("qwen-vl", 4096, true), ("llama", 32768, false)], models.Select(m => (m.Id, m.ContextWindow, m.SupportsImages)));
    }

    [Fact]
    public async Task OllamaModels()
    {
        await using var server = new Pages
        {
            Json =
            {
                ["/api/tags"] = """{"models":[{"name":"qwen3:8b"},{"name":"gpt-oss:20b"},{"name":"gemma:2b"},{"name":"nomic-embed-text"},{"name":"big:cloud"},{"name":"fixed"},{"name":"broken"}]}""",
                ["/api/ps"] = """{"models":[{"name":"qwen3:8b","context_length":4096}]}""",
                ["/api/show qwen3:8b"] = """{"capabilities":["completion","tools","thinking","vision"],"thinking":{"values":[true,false],"default":true},"model_info":{"qwen3.context_length":40960}}""",
                ["/api/show gpt-oss:20b"] = """{"capabilities":["completion","tools","thinking"],"thinking":{"values":["low","medium","high"],"default":"medium"},"model_info":{"gptoss.context_length":131072},"serving_context_length":65536}""",
                ["/api/show gemma:2b"] = """{"capabilities":["completion"],"model_info":{"gemma.context_length":8192}}""",
                ["/api/show nomic-embed-text"] = """{"capabilities":["embedding"],"model_info":{}}""",
                ["/api/show big:cloud"] = """{"capabilities":["completion","tools"],"remote_host":"https://ollama.com:443","model_info":{"big.context_length":262144}}""",
                ["/api/show fixed"] = """{"parameters":"stop \"x\"\nnum_ctx                        12000","model_info":{"llama.context_length":131072}}""",
            },
        };
        var models = await Models(await Connect("ollama", server.Url), "ollama");
        Assert.Equal([("qwen3:8b", 4096, "loaded"), ("gpt-oss:20b", 65536, null), ("gemma:2b", 8192, "no tools"), ("big:cloud", 262144, "cloud"), ("fixed", 12000, null), ("broken", 32768, null)],
            models.Select(m => (m.Id, m.ContextWindow, m.Label)));
        Assert.True(models[0].SupportsImages);
        Assert.Equal([ThinkingLevel.Off, ThinkingLevel.Medium], models[0].SupportedThinkingLevels);
        Assert.Equal([ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High], models[1].SupportedThinkingLevels);
        Assert.Equal(1, models[2].Rank);
    }

    [Theory]
    [InlineData(null, "http://127.0.0.1:11434")]
    [InlineData("0.0.0.0", "http://127.0.0.1:11434")]
    [InlineData("0.0.0.0:9999", "http://127.0.0.1:9999")]
    [InlineData(":8080", "http://127.0.0.1:8080")]
    [InlineData("box", "http://box:11434")]
    [InlineData("https://ai.example.com", "https://ai.example.com")]
    [InlineData("not a host", "http://127.0.0.1:11434")]
    public void OllamaHost(string? variable, string url) => Assert.Equal(url, OllamaProvider.UsualUrl(variable));

    [Fact]
    public async Task OtherServersAndKeys()
    {
        await using var server = new Pages { Key = "k1", Json = { ["/v1/models"] = """{"object":"list","data":[{"id":"Qwen/Qwen3-Coder","max_model_len":65536},{"id":"plain"},{"id":"bge-embed"}]}""" } };
        Assert.Equal([("Qwen/Qwen3-Coder", 65536), ("plain", 32768)], (await Models(await Connect("openai-compatible", server.Url + "/v1", "k1"), "openai-compatible")).Select(m => (m.Id, m.ContextWindow)));

        Assert.Equal($"OpenAI-compatible server at {server.Url} wants an API key. Connect again and enter it.", (await (await Connect("openai-compatible", server.Url)).RefreshAsync()).Single().Value);
        Assert.Equal($"OpenAI-compatible server at {server.Url} does not accept the API key.", (await (await Connect("openai-compatible", server.Url, "bad")).RefreshAsync()).Single().Value);
    }

    [Fact]
    public async Task ServersThatAreOffOrDifferent()
    {
        string url;
        await using (var server = new Pages { UnknownIsOk = true })
        {
            url = server.Url;
            var registry = await Connect("lm-studio", url);
            Assert.StartsWith($"The server at {url} answers, but not like LM Studio.", (await registry.RefreshAsync()).Single().Value);
            Assert.True(await registry.GetProvider("lm-studio")!.LocalServer!.IsRunningAsync(url, TestContext.Current.CancellationToken));
        }
        var off = await Connect("lm-studio", url);
        Assert.StartsWith($"LM Studio does not answer at {url}. Start the server", (await off.RefreshAsync()).Single().Value);
        Assert.False(await off.GetProvider("lm-studio")!.LocalServer!.IsRunningAsync(url, TestContext.Current.CancellationToken));
        Assert.False(await off.GetProvider("lm-studio")!.LocalServer!.IsRunningAsync("nonsense://", TestContext.Current.CancellationToken));
    }

    /// <summary>A provider that the user described in models.json before this extension existed keeps working.</summary>
    [Fact]
    public async Task ModelsJsonStillWorks()
    {
        await using var server = new Pages { Json = { ["/api/tags"] = """{"models":[{"name":"live"}]}""" } };
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, $$"""{"providers":{"ollama":{"baseUrl":"{{server.Url}}/v1","api":"openai-completions","models":[{"id":"mine","contextWindow":64000}],"modelOverrides":{"live":{"contextWindow":50000} } } } }""", TestContext.Current.CancellationToken);
            var (registry, _) = await Setup(file);
            Assert.Equal("no key needed", registry.AuthSource("ollama"));
            Assert.Equal([("mine", 64000)], registry.Available.Select(m => (m.Id, m.ContextWindow)));
            Assert.NotNull(await registry.ResolveAuthAsync("ollama", TestContext.Current.CancellationToken));
            Assert.Equal([("live", 50000), ("mine", 64000)], (await Models(registry, "ollama")).Select(m => (m.Id, m.ContextWindow)));
        }
        finally { File.Delete(file); }
    }
}
