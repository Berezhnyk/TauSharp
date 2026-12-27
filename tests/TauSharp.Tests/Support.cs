using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace TauSharp.Tests;

/// <summary>A directory that is deleted afterwards.</summary>
sealed class TempDir : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("tausharp-test-").FullName;
    public string this[string relative] => System.IO.Path.Combine(Path, relative);
    public string Write(string relative, string text)
    {
        var p = this[relative];
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!); File.WriteAllText(p, text);
        return p;
    }
    public string Read(string relative) => File.ReadAllText(this[relative]);
    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(Path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

sealed record Request(string Method, string Url, WebHeaderCollection Headers, byte[] Bytes)
{
    public string Text => Encoding.UTF8.GetString(Bytes);
    public JsonNode Json => JsonNode.Parse(Text)!;
}

/// <summary>A web server that answers with queued replies and keeps the requests.</summary>
sealed class StubServer : IDisposable
{
    readonly HttpListener _listener;
    readonly ConcurrentQueue<(int Status, string Type, byte[] Body, (string, string)[] Headers)> _replies = [];
    public ConcurrentQueue<Request> Requests { get; } = [];
    public string Url { get; }
    /// <summary>Answers by path, before the queue is asked.</summary>
    public ConcurrentDictionary<string, byte[]> Files { get; } = [];

    public StubServer()
    {
        for (var port = Random.Shared.Next(20000, 60000); ; port = Random.Shared.Next(20000, 60000))
        {
            Url = $"http://127.0.0.1:{port}";
            // On Windows a listener cannot be used again after its port was taken.
            _listener = new(); _listener.Prefixes.Add(Url + "/");
            try { _listener.Start(); break; } catch (HttpListenerException) { }
        }
        _ = Task.Run(async () => { while (_listener.IsListening) try { var c = await _listener.GetContextAsync(); _ = Task.Run(() => Serve(c)); } catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { } });
    }

    void Serve(HttpListenerContext c)
    {
        var body = new MemoryStream(); c.Request.InputStream.CopyTo(body);
        Requests.Enqueue(new(c.Request.HttpMethod, c.Request.RawUrl!, (WebHeaderCollection)c.Request.Headers, body.ToArray()));
        var (status, type, bytes, headers) = Files.TryGetValue(c.Request.Url!.AbsolutePath, out var f) ? (200, "application/octet-stream", f, []) : _replies.TryDequeue(out var r) ? r : (404, "text/plain", "no reply"u8.ToArray(), []);
        (c.Response.StatusCode, c.Response.ContentType, c.Response.ContentLength64) = (status, type, bytes.Length);
        foreach (var (k, v) in headers) c.Response.Headers[k] = v;
        try { c.Response.OutputStream.Write(bytes); c.Response.Close(); } catch (HttpListenerException) { }
    }

    public StubServer Reply(string body, int status = 200, string type = "application/json", params (string, string)[] headers) { _replies.Enqueue((status, type, Encoding.UTF8.GetBytes(body), headers)); return this; }
    public StubServer Reply(byte[] body, string type) { _replies.Enqueue((200, type, body, [])); return this; }
    /// <summary>A stream of server-sent events. Each line is the data of one; <c>name|data</c> also names it.</summary>
    public StubServer Sse(string lines) => Reply(string.Concat(lines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => l.IndexOf('|') is > 0 and var i && !l.StartsWith('{') ? $"event: {l[..i]}\ndata: {l[(i + 1)..]}\n\n" : $"data: {l}\n\n")), type: "text/event-stream");
    public Request Last => Requests.Last();
    public void Dispose() => _listener.Close();
}

/// <summary>A runtime with a scripted model and no project files.</summary>
sealed class Harness : IAsyncDisposable
{
    public TempDir Dir { get; } = new();
    public FauxApi Model { get; } = new();
    public AgentRuntime Runtime { get; private set; } = null!;
    public AgentSession Session => Runtime.Session;
    public ConcurrentQueue<ExtensionEvent> Events { get; } = [];
    public string Cwd => Dir["project"];
    public string AgentDir => Dir["agent"];

    public static async Task<Harness> StartAsync(string? settings = null, IReadOnlyList<ExtensionFactory>? extensions = null, SessionStore? store = null, Model? model = null, bool persist = false, bool? trust = true, Action<Harness>? prepare = null, IReadOnlyList<string>? tools = null, ResourceOptions? resources = null, RunMode mode = RunMode.Print, Dictionary<string, object?>? flags = null, bool log = false, Func<string, Task<bool>>? askTrust = null)
    {
        var h = new Harness();
        Directory.CreateDirectory(h.Cwd); Directory.CreateDirectory(h.AgentDir);
        if (settings is not null) h.Dir.Write("agent/settings.json", settings);
        prepare?.Invoke(h);
        var registry = new ModelRegistry(new MemoryCredentialStore(), providers: []); // No built-in providers, so that keys in the environment are never used.
        registry.Register(h.Model); registry.Register(FauxApi.Provider(model ?? FauxApi.Model(reasoning: true), FauxApi.Model("faux-2")));
        var services = new AgentServices { AgentDir = h.AgentDir, Models = registry, Loader = new(h.Dir["cache"]), BuiltIns = extensions ?? [], Log = log ? new(h.Dir["logs"]) { SlowMs = 200 } : null };
        h.Runtime = await AgentRuntime.CreateAsync(services, new() { Cwd = h.Cwd, Trust = trust, AskTrust = askTrust, Tools = new(tools), Resources = resources ?? new(), Mode = mode, Flags = flags ?? [] }, store ?? (persist ? SessionStore.Create(h.Cwd, SessionStore.DirectoryFor(h.Cwd, h.AgentDir)) : SessionStore.InMemory(h.Cwd)));
        h.Runtime.Subscribe(h.Events.Enqueue);
        await h.Runtime.StartAsync();
        return h;
    }

    public async Task<string> AskAsync(string text) { await Session.PromptAsync(text); await Session.WaitForIdleAsync(); return Session.LastAssistantText ?? ""; }
    public async ValueTask DisposeAsync() { await Runtime.DisposeAsync(); Dir.Dispose(); }
}

/// <summary>An extension from a function.</summary>
sealed class Inline(Action<IExtensionApi> setup) : IExtension
{
    public Task InitializeAsync(IExtensionApi tau) { setup(tau); return Task.CompletedTask; }
    public static ExtensionFactory Of(Action<IExtensionApi> setup, string name = "test") => new(name, () => new Inline(setup));
}
