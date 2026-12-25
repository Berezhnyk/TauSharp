using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TauSharp.Ai;
using TauSharp.Ai.Apis;
using TauSharp.Extensibility;
using TauSharp.Extensions.BuiltIn.Discovery;
using TauSharp.Extensions.BuiltIn.Llama;
using TauSharp.Tui;

namespace TauSharp.Extensions.BuiltIn.Tests;

public class LlamaTests
{
    static readonly LlamaModel[] RouterCatalog =
    [
        Entry("qwen3.8-27b", "preset", "unloaded", "--hf-repo-draft", "z-lab/Qwen3.8-27B-DFlash2-GGUF", "--alias", "qwen3.8-27b", "--hf-repo", "unsloth/Qwen3.8-27B-GGUF", "--hf-file", "Qwen3.8-27B-UD-Q4_K_M.gguf"),
        Entry("gemma-3-12b", "preset", "loaded", "--hf-repo", "ggml-org/gemma-3-12b-it-GGUF"), Entry("my-finetune", "models_dir", "unloaded"),
        Entry("unsloth/Qwen3.8-27B-GGUF:Q4_K_M", "cache", "unloaded"), Entry("z-lab/Qwen3.8-27B-DFlash2-GGUF:Q4_K_M", "cache", "unloaded"), Entry("ggml-org/gemma-3-12b-it-GGUF:Q4_K_M", "cache", "unloaded"),
        Entry("ggml-org/gemma-3-12b-it-GGUF:Q8_0", "cache", "unloaded"), Entry("bartowski/Llama-3.2-3B-Instruct-GGUF:Q4_K_M", "cache", "loaded"),
    ];
    static LlamaModel Entry(string id, string source, string status, params string[] args) => new(id, status, args, Source: source);

    [Fact]
    public void NormalizesUrls()
    {
        Assert.Equal("http://127.0.0.1:9931", LlamaClient.NormalizeUrl("http://127.0.0.1:9931/v1/"));
        Assert.Equal("https://example.com/prefix", LlamaClient.NormalizeUrl(" https://example.com/prefix/v1?x=1#y "));
        Assert.Throws<ArgumentException>(() => LlamaClient.NormalizeUrl("file:///tmp/llama"));
        Assert.Throws<ArgumentException>(() => LlamaClient.NormalizeUrl("nonsense"));
    }

    [Fact]
    public async Task NamesTheServerThatCannotBeReached()
    {
        var e = await Assert.ThrowsAsync<LlamaConnectionException>(() => new LlamaClient("http://127.0.0.1:1").ListAsync());
        Assert.StartsWith("Could not reach llama.cpp server at http://127.0.0.1:1: ", e.Message);
    }

    /// <summary>Serves a router: its catalog, server properties and the properties of each model.</summary>
    static Server Router(Func<string> catalog, bool autoload = true, Dictionary<string, string>? props = null, string? key = null, ConcurrentQueue<string>? asked = null) => new(async (q, _, r) =>
    {
        if (key is not null) Assert.Equal("Bearer " + key, q.Headers["Authorization"]);
        if (q.Url!.AbsolutePath == "/models") await Server.Json(r, $"{{\"data\":{catalog()}}}");
        else if (q.Url.PathAndQuery == "/props") await Server.Json(r, $"{{\"models_autoload\":{(autoload ? "true" : "false")}}}");
        else if (Regex.Match(q.Url.PathAndQuery, @"^/props\?model=([^&]+)&autoload=false$") is { Success: true } m) { asked?.Enqueue(m.Groups[1].Value); await Server.Json(r, props?.GetValueOrDefault(m.Groups[1].Value) ?? "{}"); }
        else r.StatusCode = 404;
    });

    static async Task<IReadOnlyList<Model>> Refresh(Server server, IEnumerable<Model>? known = null, string? key = null) =>
        await new LlamaProvider(() => known ?? []).Definition.RefreshModels!(LlamaProvider.ResolveAuth(Credential.ApiKey(key!, new() { ["LLAMA_BASE_URL"] = server.Url })), default);

    static IEnumerable<string> List(IEnumerable<Model> models, string type = "chat") => models.Where(m => m.Type == type).Select(m => m.Id);

    [Fact]
    public async Task ListsModelsByStateRankAndId()
    {
        static string Args(LlamaModel m) => string.Join(",", m.Args.Select(a => $"\"{a}\""));
        var catalog = $"[{string.Join(",", RouterCatalog.Select(m => $"{{\"id\":\"{m.Id}\",\"source\":\"{m.Source}\",\"status\":{{\"value\":\"{m.Status}\",\"args\":[{Args(m)}]}}}}"))}]";
        await using var server = Router(() => catalog);
        var models = await Refresh(server);
        string[] expected =
        [
            "gemma-3-12b|0|preset", "bartowski/Llama-3.2-3B-Instruct-GGUF:Q4_K_M|1|hf cache", "my-finetune|0|models-dir", "qwen3.8-27b|0|preset", "ggml-org/gemma-3-12b-it-GGUF:Q4_K_M|2|hf cache · same repo as gemma-3-12b",
            "ggml-org/gemma-3-12b-it-GGUF:Q8_0|2|hf cache · same repo as gemma-3-12b", "unsloth/Qwen3.8-27B-GGUF:Q4_K_M|2|hf cache · same repo as qwen3.8-27b", "z-lab/Qwen3.8-27B-DFlash2-GGUF:Q4_K_M|3|hf cache · draft for qwen3.8-27b",
        ];
        Assert.Equal(expected, models.Where(m => m.Type == "chat").Select(m => $"{m.Id}|{m.Rank}|{m.Label}"));
        Assert.Equal(expected, models.Where(m => m.Type == "classifier").Select(m => $"{m.Id}|{m.Rank}|{m.Label}"));
        // Without autoload, unloaded models cannot be selected.
        await using var manual = Router(() => catalog, autoload: false);
        Assert.Equal(["gemma-3-12b", "bartowski/Llama-3.2-3B-Instruct-GGUF:Q4_K_M"], List(await Refresh(manual)));
    }

    [Fact]
    public async Task ReadsContextSizesThinkingAndKinds()
    {
        var asked = new ConcurrentQueue<string>();
        await using var server = Router(() => """
            [{"id":"graded","status":{"value":"loaded"},"architecture":{"input_modalities":["text","image"]},"meta":{"n_ctx":65536,"n_ctx_train":131072}},
             {"id":"switch","status":{"value":"sleeping"}}, {"id":"plain","status":{"value":"loaded"}},
             {"id":"kev","status":{"value":"loaded"},"architecture":{"input_modalities":["text","image"],"output_modalities":["decisions"]},"meta":{"n_ctx":8192}},
             {"id":"hybrid","status":{"value":"loaded"},"architecture":{"output_modalities":["text","decisions"]}},
             {"id":"failed","status":{"value":"unloaded","failed":true}}, {"id":"busy","status":{"value":"loading"}},
             {"id":"trained","status":{"value":"unloaded"},"context_length":32768}, {"id":"configured","status":{"value":"unloaded","args":["x","--ctx-size","16384"]},"context_length":32768}]
            """, props: new()
        {
            ["graded"] = """{"chat_template":"{{ reasoning_effort }}","chat_template_caps":{"reasoning_effort_levels":["none","low","high"]}}""",
            ["switch"] = """{"chat_template":"{% if enable_thinking %}","chat_template_caps":{"reasoning_effort_levels":["none"]}}""",
        }, key: "secret", asked: asked);
        var models = await Refresh(server, key: "secret");
        Assert.Empty(server.Failures);
        Assert.Equal(["graded", "hybrid", "plain", "switch", "configured", "trained"], List(models));
        Assert.Equal(["graded", "hybrid", "plain", "switch"], asked.Order());
        var graded = models[0];
        Assert.Equal((65536, 65536, server.Url + "/v1", true, "text,image"), (graded.ContextWindow, graded.MaxTokens, graded.BaseUrl, graded.Reasoning, string.Join(",", graded.Input)));
        Assert.Equal("""{"off":"none","minimal":null,"low":"low","medium":null,"high":"high","xhigh":null,"max":null}""", Js.Stringify(Json.ToNode(graded.ThinkingLevelMap)));
        Assert.Equal("""{"enable_thinking":{"$var":"thinking.enabled"},"reasoning_effort":{"$var":"thinking.effort"}}""", Js.Stringify(graded.CompatSettings!["chatTemplateKwargs"]));
        Assert.Equal([ThinkingLevel.Off, ThinkingLevel.Medium], models.Single(m => m is { Id: "switch", Type: "chat" }).SupportedThinkingLevels);
        Assert.False(models.Single(m => m is { Id: "plain", Type: "chat" }).Reasoning);
        Assert.Equal([16384, 32768], models.Where(m => m is { Type: "chat", Id: "configured" or "trained" }).Select(m => m.ContextWindow));
        Assert.Equal(["graded:llama-cpp-classify", "hybrid:typesafe-system-one", "kev:typesafe-system-one"], models.Where(m => m is { Type: "classifier", Id: "graded" or "hybrid" or "kev" }).Select(m => $"{m.Id}:{m.Api}"));
        Assert.Equal(["text", "image"], models.Single(m => m.Id == "kev").Input);
    }

    [Fact]
    public async Task RemembersModelsThatWereUnloaded()
    {
        var running = """[{"id":"qwen","status":{"value":"loaded"},"meta":{"n_ctx":65536}}]""";
        var catalog = running;
        await using var server = Router(() => catalog, props: new() { ["qwen"] = """{"chat_template_caps":{"reasoning_effort_levels":["low"]}}""" });
        var first = await Refresh(server);
        catalog = """[{"id":"qwen","status":{"value":"unloaded"},"context_length":128000},{"id":"new","status":{"value":"unloaded"}}]""";
        var second = await Refresh(server, first);
        var qwen = second.Single(m => m is { Id: "qwen", Type: "chat" });
        Assert.Equal(65536, qwen.ContextWindow);
        Assert.Equal(Js.Stringify(Json.ToNode(first[0])), Js.Stringify(Json.ToNode(qwen)));
        Assert.False(second.Single(m => m is { Id: "new", Type: "chat" }).Reasoning);
    }

    [Fact]
    public void ReadsConfiguration()
    {
        Assert.Null(LlamaProvider.ResolveAuth(null));
        Assert.Null(LlamaProvider.ResolveAuth(Credential.ApiKey("", new() { ["LLAMA_BASE_URL"] = "nonsense" })));
        var auth = LlamaProvider.ResolveAuth(Credential.ApiKey("", new() { ["LLAMA_BASE_URL"] = "http://a:1/v1/" }))!;
        Assert.Equal(("http://a:1/v1", "local", "stored credential"), (auth.BaseUrl, auth.ApiKey, auth.Source));
        try
        {
            Environment.SetEnvironmentVariable("LLAMA_BASE_URL", "http://b:2");
            Environment.SetEnvironmentVariable("LLAMA_API_KEY", "env-secret");
            auth = LlamaProvider.ResolveAuth(null)!;
            Assert.Equal(("http://b:2/v1", "env-secret", "LLAMA_BASE_URL"), (auth.BaseUrl, auth.ApiKey, auth.Source));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LLAMA_BASE_URL", null);
            Environment.SetEnvironmentVariable("LLAMA_API_KEY", null);
        }
    }

    [Fact]
    public async Task ClassifiesWithAChatModel()
    {
        var completions = new ConcurrentQueue<JsonNode>();
        await using var server = new Server(async (q, body, r) =>
        {
            Assert.Equal("qwen", body!["model"].Str());
            switch (q.Url!.AbsolutePath)
            {
                case "/tokenize": await Server.Json(r, $"{{\"tokens\":[{string.Join(",", body["content"].Str()!.Select(c => (int)c))}]}}"); break;
                case "/apply-template": Assert.False(body["chat_template_kwargs"]!["enable_thinking"].Bool()); await Server.Json(r, """{"prompt":"<think>"}"""); break;
                case "/completion":
                    completions.Enqueue(body);
                    var deep = body["n_probs"].Int() > 1000;
                    await Server.Json(r, $"{{\"completion_probabilities\":[{{\"top_logprobs\":[{{\"id\":66,\"logprob\":-0.1}}{(deep ? ",{\"id\":65,\"logprob\":-2.4}" : "")}]}}]}}");
                    break;
                default: r.StatusCode = 404; break;
            }
        });
        var model = new Model { Id = "qwen", Provider = "llama.cpp", BaseUrl = server.Url + "/v1", Type = "classifier" };
        var questions = (JsonObject)Js.Parse("""{"kind":{"type":"choice","instructions":"What is this about?","criteria":{"billing":"","ci":"Builds"}}}""")!;
        var answers = await new LlamaClassifyApi().ClassifyAsync(model, new() { ["message"] = "red" }, questions, new() { ApiKey = "local" }, default);
        Assert.Empty(server.Failures);
        Assert.Equal("ci", answers["kind"]!["choice"].Str());
        Assert.Equal(Math.Exp(-0.1) / (Math.Exp(-0.1) + Math.Exp(-2.4)), answers["kind"]!["probabilities"]!["ci"].Num()!.Value, 9);
        Assert.Equal([256, 4096], completions.Select(c => c["n_probs"].Int()!.Value));
        Assert.All(completions, c => Assert.Equal("<think></think>", c["prompt"].Str()));
        var one = await Assert.ThrowsAsync<ProviderException>(() => new LlamaClassifyApi().ClassifyAsync(model, [], (JsonObject)Js.Parse("""{"k":{"type":"choice","instructions":"","criteria":{"a":""}}}""")!, new(), default));
        Assert.Contains("needs 2 to 62 options, got 1", one.Message);
        var image = new StreamOptions { ApiKey = "local", ClassifierImages = [new("eA==", "image/png")] };
        Assert.Contains("does not support images", (await Assert.ThrowsAsync<ProviderException>(() => new LlamaClassifyApi().ClassifyAsync(model, [], questions, image, default))).Message);
    }

    [Fact]
    public async Task SendsImagesToDecisionModels()
    {
        JsonNode? sent = null;
        string? optIn = null;
        await using var server = new Server(async (q, body, r) =>
        {
            if (q.Url!.AbsolutePath == "/models") await Server.Json(r, """{"data":[{"id":"clef","status":{"value":"loaded"},"architecture":{"input_modalities":["text","image"],"output_modalities":["decisions"]}}]}""");
            else { Assert.Equal("/v1/systemone", q.Url.AbsolutePath); (sent, optIn) = (body, q.Headers["typesafe-danger-zone-images"]); await Server.Json(r, """{"answers":{"shot":{"type":"noul","noul":0.9}}}"""); }
        });
        var model = Assert.Single(await Refresh(server));
        var questions = (JsonObject)Js.Parse("""{"shot":{"type":"bool","instructions":"Is this a screenshot?","criteria":{"true":"","false":""}}}""")!;
        var answers = await new SystemOneApi().ClassifyAsync(model, new() { ["task"] = "check" }, questions, new() { ApiKey = "local", ClassifierImages = [new("iVBORw0KGgo=", "image/png")] }, default);
        Assert.Empty(server.Failures);
        Assert.Equal(0.9, answers["shot"]!["probability"].Num());
        Assert.Equal("""["data:image/png;base64,iVBORw0KGgo="]""", Js.Stringify(sent!["images"]));
        Assert.Null(optIn);
    }

    [Fact]
    public async Task SearchesHuggingFace()
    {
        await using var server = new Server(async (q, _, r) =>
        {
            Assert.Equal("Bearer hf-secret", q.Headers["Authorization"]);
            if (q.Url!.AbsolutePath == "/api/models/limited/x") { r.Headers["Retry-After"] = "30"; await Server.Json(r, "{}", 429); }
            else if (q.Url.AbsolutePath == "/api/models/owner/model-GGUF")
                await Server.Json(r, """{"id":"owner/model-GGUF","gated":"manual","siblings":[{"rfilename":"model-Q5_K_M.gguf","size":6000},{"rfilename":"a/model-Q4_K_M-00001-of-00002.gguf","size":2000},{"rfilename":"model-Q4_K_M-00002-of-00002.gguf","size":3000},{"rfilename":"mmproj-F16.gguf","size":1000},{"rfilename":"model.UD-IQ2_M.gguf"},{"rfilename":"README.md"}]}""");
            else { Assert.Equal(("qwen coder", "gguf"), (q.QueryString["search"], q.QueryString["filter"])); await Server.Json(r, """[{"id":"owner/model-GGUF","downloads":1200}]"""); }
        });
        var client = new HuggingFaceClient("hf-secret", server.Url);
        Assert.Equal([new HubModel("owner/model-GGUF", 1200)], await client.SearchAsync("qwen coder"));
        var details = await client.DetailsAsync("owner/model-GGUF");
        Assert.Equal("manual", details.Gated);
        Assert.Equal([new("Q4_K_M", 5000), new("Q5_K_M", 6000), new("UD-IQ2_M", null)], details.Quantizations);
        Assert.Equal("Hugging Face rate limit reached; retry in 30s", (await Assert.ThrowsAsync<InvalidOperationException>(() => client.DetailsAsync("limited/x"))).Message);
    }

    /// <summary>A router whose models can be loaded, unloaded and downloaded, with progress events.</summary>
    sealed class LiveRouter : IAsyncDisposable
    {
        public readonly ConcurrentDictionary<string, string> Status = [];
        public readonly ConcurrentQueue<string> Log = [];
        public bool Hang, Fail;
        readonly ConcurrentDictionary<HttpListenerResponse, byte> _streams = [];
        readonly CancellationTokenSource _end = new();
        public readonly Server Server;

        public LiveRouter() => Server = new(async (q, body, r) =>
        {
            var path = q.Url!.AbsolutePath;
            if (path == "/models/sse")
            {
                r.ContentType = "text/event-stream"; r.SendChunked = true;
                await r.OutputStream.WriteAsync(": hi\n\n"u8.ToArray()); await r.OutputStream.FlushAsync();
                _streams[r] = 0;
                Interlocked.Increment(ref _listeners);
                try { await Task.Delay(-1, _end.Token); } catch (OperationCanceledException) { }
                return;
            }
            var model = body.Get("model").Str();
            if (q.HttpMethod == "POST")
            {
                Log.Enqueue($"{path} {model}");
                await Server.Json(r, "{\"success\":true}");
                if (path == "/models/unload") Status[model!] = "unloaded";
                else
                {
                    Status[model!] = path == "/models" ? "downloading" : "loading";
                    if (!Hang) _ = Progress(model!, path == "/models");
                }
                return;
            }
            await Server.Json(r, $"{{\"data\":[{string.Join(",", Status.OrderBy(s => s.Key).Select(s => $"{{\"id\":\"{s.Key}\",\"status\":{{\"value\":\"{s.Value}\"{(Fail && s.Value == "unloaded" ? ",\"failed\":true,\"exit_code\":7" : "")}}}}}"))}]}}");
        });

        int _listeners, _served;

        async Task Progress(string model, bool download)
        {
            // The client opens its event stream at the same time as it asks for the model, and on a busy machine later than that.
            for (var i = 0; i < 500 && Volatile.Read(ref _listeners) <= _served; i++) await Task.Delay(10);
            _served = Volatile.Read(ref _listeners);
            await Send((download ? """{"model":"MODEL","event":"download_progress","data":{"progress":{"f":{"done":512,"total":1024}}}}""" : """{"model":"MODEL","event":"status_change","data":{"status":"loading","progress":{"stages":["text_model","mmproj_model"],"current":"text_model","value":0.5}}}""").Replace("MODEL", model));
            await Task.Delay(100);
            Status[model] = download || Fail ? "unloaded" : "loaded";
            await Send("""{"model":"MODEL","event":"EVENT","data":{"status":"STATUS"}}""".Replace("MODEL", model).Replace("EVENT", download ? "download_finished" : "status_change").Replace("STATUS", Status[model]));
        }

        async Task Send(string json)
        {
            foreach (var (r, _) in _streams)
                try { await r.OutputStream.WriteAsync(Encoding.UTF8.GetBytes($"data: {json}\n\n")); await r.OutputStream.FlushAsync(); }
                catch (Exception) { _streams.TryRemove(r, out _); }
        }

        public async ValueTask DisposeAsync() { await _end.CancelAsync(); await Server.DisposeAsync(); }
    }

    [Fact]
    public async Task LoadsAndDownloadsWithProgress()
    {
        await using var router = new LiveRouter { Status = { ["test"] = "unloaded" } };
        var client = new LlamaClient(router.Server.Url);
        var progress = new ConcurrentQueue<LlamaProgress>();
        Assert.Equal("loaded", (await client.LoadAndWaitAsync("test", progress.Enqueue)).Status);
        Assert.Contains(new LlamaProgress("Loading text model", 0.25), progress);
        Assert.Equal(["o/r:Q4", "test"], (await client.DownloadAndWaitAsync("o/r:Q4", progress.Enqueue)).Select(m => m.Id));
        Assert.Contains(new LlamaProgress("Downloading model", 0.5, "512 B / 1.00 KiB"), progress);
        router.Fail = true;
        await client.UnloadAndWaitAsync("test");
        Assert.Contains((await Assert.ThrowsAsync<InvalidOperationException>(() => client.LoadAndWaitAsync("test", _ => { }))).Message, new[] { "Model exited with code 7", "Model failed to load" });
    }

    // ---- /llama ----

    static string Screen(IComponent view) => string.Join("\n", view.Render(140));
    static async Task WaitFor(Func<bool> condition, Func<string> state)
    {
        for (var i = 0; i < 200; i++) { if (condition()) return; await Task.Delay(50); }
        Assert.Fail("Timed out at:\n" + state());
    }
    static Task WaitForScreen(Host host, string text) => WaitFor(() => host.View is { } v && Screen(v).Contains(text), () => $"waiting for \"{text}\"\n{(host.View is { } v ? Screen(v) : "no view")}");
    static void Press(Host host, params string[] keys) { foreach (var k in keys) host.View!.HandleKey(new(k, k.Length == 1 ? k : null)); }

    [Fact]
    public async Task CommandLoadsReplacesStopsAndUnloads()
    {
        await using var router = new LiveRouter { Status = { ["a"] = "loaded", ["b"] = "unloaded" } };
        var host = new Host();
        await new LlamaExtension().InitializeAsync(host.Api);
        Assert.Equal(["llama.cpp"], host.Providers.Select(p => p.Id));
        Assert.Equal(["llama-cpp-classify"], host.Classifiers.Select(c => c.Id));
        await host.Commands["llama"].Handler("", host.Context);
        Assert.Equal(["Configure llama.cpp with /login llama.cpp"], host.Notes);
        await host.Credentials.ModifyAsync("llama.cpp", _ => Task.FromResult<Credential?>(Credential.ApiKey("", new() { ["LLAMA_BASE_URL"] = router.Server.Url })));

        var command = host.Commands["llama"].Handler("", host.Context);
        await WaitForScreen(host, "→ a");
        Assert.Contains("loaded", Screen(host.View!));
        Press(host, "down", "enter");
        await WaitForScreen(host, "1 model is loaded");
        Press(host, "enter");
        await WaitFor(() => host.Notes.Contains("Loaded b"), () => string.Join("\n", host.Notes) + Screen(host.View!));
        Assert.Equal(["/models/unload a", "/models/load b"], router.Log);

        // Stopping a load restores what was loaded before.
        router.Hang = true;
        await WaitForScreen(host, "→ b");
        Press(host, "down", "enter");
        await WaitForScreen(host, "1 model is loaded");
        Press(host, "enter");
        await WaitForScreen(host, "Loading model");
        await WaitForScreen(host, "esc stop");
        Press(host, "escape");
        await WaitForScreen(host, "Stop loading?");
        router.Hang = false;
        Press(host, "enter");
        await WaitFor(() => router.Log.Count == 6 && router.Status["b"] == "loaded", () => string.Join("\n", router.Log) + Screen(host.View!));
        Assert.Equal(["/models/unload b", "/models/load a", "/models/unload a", "/models/load b"], router.Log.Skip(2));

        await WaitForScreen(host, "→ b");
        Press(host, "enter");
        await WaitForScreen(host, "Unload model?");
        Press(host, "enter");
        await WaitFor(() => host.Notes.Contains("Unloaded b"), () => string.Join("\n", host.Notes));
        await WaitForScreen(host, "Download model…");
        Press(host, "escape");
        await command.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task CommandOffersToRetry()
    {
        var host = new Host();
        await new LlamaExtension().InitializeAsync(host.Api);
        await host.Credentials.ModifyAsync("llama.cpp", _ => Task.FromResult<Credential?>(Credential.ApiKey("", new() { ["LLAMA_BASE_URL"] = "http://127.0.0.1:1" })));
        var command = host.Commands["llama"].Handler("", host.Context);
        await WaitForScreen(host, "llama.cpp unavailable");
        Press(host, "down", "enter");
        await command.WaitAsync(TimeSpan.FromSeconds(5));
        host.Mode = RunMode.Print;
        await host.Commands["llama"].Handler("", host.Context);
        Assert.Equal("/llama is available in interactive mode", host.Notes[^1]);
    }

    [Fact]
    public void ModelListShowsKinds()
    {
        var view = new LlamaView(new PlainTheme(), () => { });
        _ = view.ShowModelsAsync("http://127.0.0.1:9931", RouterCatalog);
        var rows = Screen(view).Split('\n').Where(l => Regex.IsMatch(l, @"^(→ |  )\S+\s{2,}\S")).Select(l => Regex.Replace(l[2..].Trim(), @"\s{2,}", " | "));
        Assert.Equal(
        [
            "gemma-3-12b | preset · loaded", "bartowski/Llama-3.2-3B-Instruct-GGUF:Q4_K_M | hf cache · loaded", "my-finetune | models-dir", "qwen3.8-27b | preset", "ggml-org/gemma-3-12b-it-GGUF:Q4_K_M | hf cache · same repo as gemma-3-12b",
            "ggml-org/gemma-3-12b-it-GGUF:Q8_0 | hf cache · same repo as gemma-3-12b", "unsloth/Qwen3.8-27B-GGUF:Q4_K_M | hf cache · same repo as qwen3.8-27b", "z-lab/Qwen3.8-27B-DFlash2-GGUF:Q4_K_M | hf cache · draft for qwen3.8-27b",
        ], rows);
        Assert.All(view.Render(30), l => Assert.True(TextLines.Width(l) <= 30, l));
    }

    // Down, then the next result: the browsed model stays selected; without browsing, the best match is; a typed repository wins until the user browses.
    [Theory]
    [InlineData("qw", "e", 2, "qwen/new,qwen/a,qwen/b,qwen/c", "qwen/c")]
    [InlineData("qw", "e", 0, "qwen/new,qwen/a,qwen/b,qwen/c", "qwen/new")]
    [InlineData("qw", "e", 1, "qwen/new,qwen/a", "qwen/new")]
    [InlineData("qwen/", "x", 0, "qwen/x1,qwen/x2", "qwen/x")]
    public async Task SearchKeepsTheBrowsedModel(string first, string more, int downs, string next, string expected)
    {
        var pending = new ConcurrentDictionary<string, TaskCompletionSource<IReadOnlyList<HubModel>>>();
        var view = new LlamaView(new PlainTheme(), () => { });
        var selected = view.SearchModelsAsync((q, _) => pending.GetOrAdd(q, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task);
        async Task Finish(string query, string ids)
        {
            await WaitFor(() => pending.ContainsKey(query), () => Screen(view));
            pending[query].SetResult(ids.Split(',').Select(i => new HubModel(i, 1000)).ToList());
            await WaitFor(() => !Screen(view).Contains("Searching"), () => Screen(view));
        }
        foreach (var c in first) view.HandleKey(new(c.ToString(), c.ToString()));
        await Finish(first, "qwen/a,qwen/b,qwen/c");
        foreach (var c in more) view.HandleKey(new(c.ToString(), c.ToString()));
        for (var i = 0; i < downs; i++) view.HandleKey(new("down"));
        await Finish(first + more, next);
        view.HandleKey(new("enter"));
        Assert.Equal(expected, await selected.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
