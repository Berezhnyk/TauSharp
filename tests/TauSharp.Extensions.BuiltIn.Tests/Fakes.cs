using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using TauSharp.Agent;
using TauSharp.Ai;
using TauSharp.Extensibility;
using TauSharp.Tui;

namespace TauSharp.Extensions.BuiltIn.Tests;

/// <summary>Implements an interface with only the members a test needs; any other member throws.</summary>
public class Fake : DispatchProxy
{
    Dictionary<string, Func<object?[], object?>> _members = [];
    public static T Of<T>(params (string Member, Func<object?[], object?> Run)[] members) where T : class
    {
        var proxy = Create<T, Fake>();
        ((Fake)(object)proxy)._members = members.ToDictionary(m => m.Member, m => m.Run);
        return proxy;
    }
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        var name = method!.Name.StartsWith("get_", StringComparison.Ordinal) ? method.Name[4..] : method.Name;
        return _members.TryGetValue(name, out var run) ? run(args ?? []) : throw new NotImplementedException(name);
    }
}

sealed class PlainTheme : ITheme
{
    public string Name => "plain";
    public bool IsDark => true;
    public string Fg(string color, string text) => text;
    public string Bg(string color, string text) => text;
    public string Bold(string text) => text;
    public string Italic(string text) => text;
}

/// <summary>A small host: registered tools, the active set, events, session entries and notifications.</summary>
sealed class Host
{
    public readonly Dictionary<string, ToolDefinition> Tools = [];
    public HashSet<string> Active = [];
    public readonly List<PendingNamespace> Pending = [];
    public readonly List<JsonObject> Entries = [];
    public readonly List<string> Notes = [];
    public readonly List<IClassifierApi> Classifiers = [];
    public readonly Dictionary<string, CommandDefinition> Commands = [];
    public readonly List<ProviderDefinition> Providers = [];
    public readonly MemoryCredentialStore Credentials = new();
    public JsonObject Settings = [];
    public List<Model> Models = [];
    public Func<Task<IReadOnlyDictionary<string, string>>> Refresh = () => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
    public Func<Model, JsonObject, JsonObject, IReadOnlyList<ImageContent>?, Task<JsonObject>> Classify = (_, _, _, _) => throw new InvalidOperationException("no classifier");
    public Func<Model, ImageRequest, Task<ImageResult>> GenerateImages = (_, _) => throw new InvalidOperationException("no image model");
    public RunMode Mode = RunMode.Interactive;
    public IFocusable? View;
    readonly List<(Type Type, Delegate Handler)> _handlers = [];
    public readonly IExtensionApi Api;
    public readonly IExtensionCommandContext Context;

    public Host()
    {
        Api = new Forward(this).Create();
        var ui = Fake.Of<IExtensionUI>(
            ("Notify", a => { lock (Notes) Notes.Add((string)a[0]!); return null; }), ("RequestRender", _ => null),
            ("CustomAsync", a => { var done = new TaskCompletionSource<bool>(); View = ((Func<ITheme, Action<bool>, IFocusable>)a[0]!)(new PlainTheme(), v => done.TrySetResult(v)); View.Focused = true; return done.Task; }));
        var models = Fake.Of<IModelView>(("All", _ => Models), ("Available", _ => Models), ("RefreshAsync", _ => Refresh()),
            ("ClassifyAsync", a => Classify((Model)a[0]!, (JsonObject)a[1]!, (JsonObject)a[2]!, (IReadOnlyList<ImageContent>?)a[3])), ("GenerateImagesAsync", a => GenerateImages((Model)a[0]!, (ImageRequest)a[1]!)));
        var session = Fake.Of<ISessionView>(("GetBranch", _ => Entries));
        Context = Fake.Of<IExtensionCommandContext>(("UI", _ => ui), ("Models", _ => models), ("Session", _ => session), ("Mode", _ => Mode), ("Credentials", _ => Credentials));
    }

    sealed class Forward(Host h)
    {
        public IExtensionApi Create() => Fake.Of<IExtensionApi>(
            ("RegisterTool", a => { var t = (ToolDefinition)a[0]!; h.Add(t); return null; }),
            ("GetAllTools", _ => h.Tools.Values.Select(t => new ToolInfo(t, h.Active.Contains(t.Name), "test")).ToList()),
            ("GetActiveTools", _ => h.Active.ToList()), ("SetActiveTools", a => { h.Active = ((IEnumerable<string>)a[0]!).ToHashSet(); return null; }),
            ("CallToolAsync", a => h.Call((string)a[0]!, (JsonObject)a[1]!, (CancellationToken)a[3]!)),
            ("On", a => { h._handlers.Add((((Delegate)a[0]!).GetType().GetGenericArguments()[0], (Delegate)a[0]!)); return null; }),
            ("GetSettings", _ => h.Settings), ("GetPendingNamespaces", _ => h.Pending.Where(p => !p.Ready.IsCompleted).ToList()),
            ("AppendEntry", a => { h.Entries.Add(new() { ["type"] = "custom", ["customType"] = (string)a[0]!, ["data"] = ((JsonNode?)a[1])?.DeepClone() }); return null; }),
            ("RegisterClassifierApi", a => { h.Classifiers.Add((IClassifierApi)a[0]!); return null; }), ("RegisterProvider", a => { h.Providers.Add((ProviderDefinition)a[0]!); return null; }),
            ("RegisterCommand", a => { h.Commands.Add((string)a[0]!, (CommandDefinition)a[1]!); return null; }));
    }

    public void Add(ToolDefinition t) { Tools[t.Name] = t; if (t.ActiveByDefault && t.Exposure == ToolExposure.Direct) Active.Add(t.Name); }

    /// <summary>Like the real host, reports failures of a tool as an error result.</summary>
    async Task<ToolResult> Call(string name, JsonObject args, CancellationToken ct)
    {
        try { return await Tools[name].Execute(new("nested", args, _ => { }), Context, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { return ToolResult.Error(e.Message); }
    }

    public async Task EmitAsync<T>(T e) where T : ExtensionEvent
    {
        foreach (var (type, handler) in _handlers) if (type == typeof(T)) await ((Func<T, IExtensionContext, Task>)handler)(e, Context);
    }

    public static ToolDefinition Tool(string name, Func<JsonObject, ToolResult> run, string description = "A tool.", JsonObject? parameters = null, JsonObject? output = null, ToolExposure exposure = ToolExposure.Direct, ToolNamespace? ns = null, IReadOnlyList<string>? guidelines = null) => new()
    {
        Name = name, Description = description, Parameters = parameters ?? S.Object(), OutputSchema = output, Exposure = exposure, Namespace = ns, PromptGuidelines = guidelines ?? [],
        Execute = (call, _, _) => Task.FromResult(run(call.Arguments)),
    };
}

/// <summary>A local HTTP server with one handler for all requests.</summary>
sealed class Server : IAsyncDisposable
{
    readonly HttpListener _listener = new();
    public string Url { get; }
    public readonly List<string> Failures = [];

    public Server(Func<HttpListenerRequest, JsonNode?, HttpListenerResponse, Task> handle)
    {
        for (var attempt = 0; ; attempt++)
        {
            var port = Random.Shared.Next(20000, 60000);
            Url = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(Url + "/");
            try { _listener.Start(); break; }
            catch (HttpListenerException) when (attempt < 20) { _listener = new(); }
        }
        _ = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                HttpListenerContext c;
                try { c = await _listener.GetContextAsync(); } catch (Exception) { return; }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var body = await new StreamReader(c.Request.InputStream).ReadToEndAsync();
                        await handle(c.Request, body.Length > 0 ? JsonNode.Parse(body) : null, c.Response);
                    }
                    catch (Exception e) { lock (Failures) Failures.Add(e.ToString()); try { c.Response.StatusCode = 500; } catch (Exception) { } }
                    try { c.Response.Close(); } catch (Exception) { }
                });
            }
        });
    }

    public static async Task Json(HttpListenerResponse response, string json, int status = 200)
    {
        response.StatusCode = status;
        response.ContentType = "application/json";
        await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(json));
    }

    public ValueTask DisposeAsync() { _listener.Close(); return default; }
}
