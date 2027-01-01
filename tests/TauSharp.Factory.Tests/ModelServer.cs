using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TauSharp.Factory.Tests;

/// <summary>Speaks like a model: writes the files that the step requires, delivers them, and stops.</summary>
internal sealed partial class ModelServer : IDisposable
{
    private readonly HttpListener _listener;
    public readonly string Url;
    public readonly ConcurrentQueue<string> Requests = new();
    public int DelayMs;

    public ModelServer()
    {
        for (; ; )
        {
            Url = $"http://127.0.0.1:{Random.Shared.Next(20000, 60000)}";
            _listener = new();
            _listener.Prefixes.Add(Url + "/");
            try { _listener.Start(); break; } catch (HttpListenerException) { }
        }
        _ = Task.Run(async () =>
        {
            while (_listener.IsListening)
                try { var c = await _listener.GetContextAsync(); _ = Task.Run(() => ServeAsync(c)); } catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { }
        });
    }

    private async Task ServeAsync(HttpListenerContext c)
    {
        try
        {
            var body = await new StreamReader(c.Request.InputStream).ReadToEndAsync();
            Requests.Enqueue(body);
            if (DelayMs > 0) await Task.Delay(Random.Shared.Next(DelayMs / 2, DelayMs));
            var messages = JsonNode.Parse(body)?["messages"]?.AsArray() ?? [];
            c.Response.ContentType = "text/event-stream";
            var chunk = new JsonObject { ["id"] = "x", ["object"] = "chat.completion.chunk", ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = Reply(messages) }) };
            var end = """{"id":"x","object":"chat.completion.chunk","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}""";
            await c.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes($"data: {chunk.ToJsonString()}\n\ndata: {end}\n\ndata: [DONE]\n\n"));
            c.Response.Close();
        }
        catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException or InvalidOperationException) { } // It was killed.
    }

    private static string Text(JsonNode? m) => m?["content"] switch { JsonArray parts => string.Concat(parts.Select(p => (string?)p?["text"])), { } text => (string?)text ?? "", _ => "" };

    private static JsonObject Reply(JsonArray messages)
    {
        static JsonObject Calls(params (string Name, JsonObject Args)[] calls) => new()
        {
            ["role"] = "assistant",
            ["tool_calls"] = new JsonArray([.. calls.Select((c, i) => (JsonNode)new JsonObject { ["index"] = i, ["id"] = "c" + Guid.NewGuid().ToString("N")[..12], ["type"] = "function", ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Args.ToJsonString() } })]),
        };
        static string[] Called(JsonNode? m) => [.. m?["tool_calls"]?.AsArray().Select(t => (string)t!["function"]!["name"]!) ?? []];
        var task = messages.Select(Text).FirstOrDefault(t => OutputPattern().IsMatch(t));
        if (task is null) return new() { ["role"] = "assistant", ["content"] = "ok" };
        var output = OutputPattern().Match(task).Groups[1].Value.Trim();
        var files = RequiredPattern().Match(task) is { Success: true } r ? r.Groups[1].Value.Trim().Split(", ") : [];
        var calls = messages.LastOrDefault(m => (string?)m!["role"] == "assistant");
        if ((string?)messages[^1]!["role"] == "tool" && Called(calls).Contains("step_finish") && !Text(messages[^1]).Contains("rror")) return new() { ["role"] = "assistant", ["content"] = "done" };
        if (task.Contains("ASK") && !messages.Any(m => Text(m).Contains("The person answered")))
            return Called(calls).Contains("step_ask") ? new() { ["role"] = "assistant", ["content"] = "waiting" } : Calls(("step_ask", new() { ["question"] = "Which one?" }));
        return files.All(f => File.Exists(Path.Combine(output, f)))
            ? Calls(("step_finish", new() { ["result"] = $"made {files.Length}", ["files"] = new JsonArray([.. files.Select(f => (JsonNode)f)]) }))
            : Calls([.. files.Select(f => ("write", new JsonObject { ["path"] = Path.Combine(output, f), ["content"] = $"# {f}\n\nText" }))]);
    }

    public void Dispose() => _listener.Close();

    [GeneratedRegex(@"Write the files you deliver into ([^\n]+)")] private static partial Regex OutputPattern();
    [GeneratedRegex(@"\nRequired: ([^\n]+)")] private static partial Regex RequiredPattern();
}
