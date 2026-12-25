using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace TauSharp.Projects.Tests;

/// <summary>
/// Runs threads on the real pi, with a local server in place of the model. Set TAUSHARP_TEST_PI to pi's
/// executable to include these; without it they are skipped.
/// </summary>
public class PiRpcTests
{
    private static readonly string? Pi = Environment.GetEnvironmentVariable("TAUSHARP_TEST_PI");

    [Fact]
    public async Task Threads_run_steer_stop_and_resume_on_pi()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Pi), "TAUSHARP_TEST_PI is not set.");
        await using var f = new Fixture();
        using var model = new FakeModel();
        var agentDir = Directory.CreateDirectory(Path.Combine(f.Root, "agent")).FullName;
        File.WriteAllText(Path.Combine(agentDir, "models.json"), $$$"""
            {"providers":{"fake":{"baseUrl":"{{{model.Url}}}","api":"openai-completions","apiKey":"none","models":[{"id":"m1"}] } } }
            """);
        f.Store.UpdateProject(p => p with { Settings = p.Settings with { ThreadModel = "fake/m1" } });
        await f.OpenAsync(new RpcAgentSessionFactory(new() { Command = [Pi!], ExtraArguments = ["--agent-dir", agentDir, "--offline"] }));

        await f.Start("One", "say hello");
        await f.Start("Two", "say hello too");
        var one = await f.Reaches(1, ThreadState.Idle, 40);
        await f.Reaches(2, ThreadState.Idle, 40);
        Assert.StartsWith("reply", one.LastText);
        Assert.True(one.Usage!.Total > 0);
        Assert.True(File.Exists(one.SessionFile));
        Assert.Contains(model.Requests, r => r.Contains("You work on thread #1") && r.Contains("say hello"));

        model.Delay = TimeSpan.FromSeconds(30);
        await f.Host.MessageThreadAsync(1, Author.Person, "slow one");
        await Fixture.Eventually(() => model.Requests.Any(r => r.Contains("slow one")) ? f : null, "request", 30);
        await f.Host.StopThreadAsync(1);
        await f.Reaches(1, ThreadState.Idle, 20);

        model.Delay = TimeSpan.Zero;
        await f.Host.DisposeAsync();
        await f.OpenAsync(new RpcAgentSessionFactory(new() { Command = [Pi!], ExtraArguments = ["--agent-dir", agentDir, "--offline"] }));
        await f.Host.MessageThreadAsync(1, Author.Person, "after restart");
        await Fixture.Eventually(() => model.Requests.Any(r => r.Contains("after restart") && r.Contains("say hello")) ? f : null, "history kept", 40);
        await f.Reaches(1, ThreadState.Idle, 20);
        Assert.Empty(f.Errors);
    }

    private sealed class FakeModel : IDisposable
    {
        private readonly HttpListener _http = new();
        private int _count;
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Requests = new();
        public TimeSpan Delay;
        public string Url { get; }

        public FakeModel()
        {
            var port = Random.Shared.Next(20000, 50000);
            Url = $"http://127.0.0.1:{port}/v1";
            _http.Prefixes.Add($"http://127.0.0.1:{port}/");
            _http.Start();
            _ = Task.Run(async () => { while (_http.IsListening) { var c = await _http.GetContextAsync(); _ = Task.Run(() => Answer(c)); } });
        }

        private async Task Answer(HttpListenerContext c)
        {
            using var reader = new StreamReader(c.Request.InputStream);
            Requests.Enqueue(System.Text.RegularExpressions.Regex.Unescape(await reader.ReadToEndAsync()));
            await Task.Delay(Delay);
            c.Response.ContentType = "text/event-stream";
            string Chunk(JsonObject delta, string? finish) => "data: " + new JsonObject
            {
                ["id"] = "x", ["object"] = "chat.completion.chunk", ["model"] = "m1",
                ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finish }),
                ["usage"] = finish is null ? null : new JsonObject { ["prompt_tokens"] = 10, ["completion_tokens"] = 5, ["total_tokens"] = 15 },
            }.ToJsonString() + "\n\n";
            var body = Chunk(new() { ["role"] = "assistant", ["content"] = $"reply {Interlocked.Increment(ref _count)}" }, null) + Chunk([], "stop") + "data: [DONE]\n\n";
            try { await c.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body)); c.Response.Close(); } catch (HttpListenerException) { }
        }
        public void Dispose() => _http.Close();
    }
}
