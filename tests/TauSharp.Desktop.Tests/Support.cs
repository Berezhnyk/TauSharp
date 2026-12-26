using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TauSharp.Ai;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;
using TauSharp.Desktop.Views;

namespace TauSharp.Desktop.Tests;

public static class TestApp
{
    // A window that exists only in memory cannot hold the browser engine of the system.
    static TestApp() => WebPane.IsAvailable = false;
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    private static readonly Lazy<HeadlessUnitTestSession> Session = new(() => HeadlessUnitTestSession.StartNew(typeof(TestApp)));
    public static Task Run(Func<Task> test) => Session.Value.Dispatch(async () => { await test(); return true; }, CancellationToken.None);
}

/// <summary>The real window on the real harness, with a scripted model and its own settings folder.</summary>
public sealed class Desk : IAsyncDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("tausharp-desk-").FullName;
    public string Cwd { get; }
    public FauxApi Model { get; } = new();
    public Harness Harness { get; }
    public MainWindow Window { get; }
    public MainViewModel Main => (MainViewModel)Window.DataContext!;
    public SessionViewModel Session => Main.Session!;

    public Desk(bool withModel = true, AppTheme theme = AppTheme.Light, Action<Desk>? prepare = null)
    {
        Cwd = Directory.CreateDirectory(Path.Combine(Root, "shop")).FullName;
        var agentDir = Path.Combine(Root, "agent");
        Harness = new(agentDir, services =>
        {
            services.Models.Register((IChatApi)Model);
            // Registered through the configuration, because sessions reset what extensions register.
            if (withModel) services.Models.Register("faux", new JsonObject
            {
                ["name"] = "Faux", ["baseUrl"] = "http://faux", ["api"] = FauxApi.ApiId, ["apiKey"] = "faux-key",
                ["models"] = new JsonArray(Entry("faux-1", "Faux Large"), Entry("faux-2", "Faux Small")),
            });
        });
        Harness.SetSetting("defaultProvider", "faux");
        Harness.SetSetting("defaultModel", "faux-1");
        Harness.SetSetting("defaultProjectTrust", "always");
        prepare?.Invoke(this);
        var state = DesktopState.Load(agentDir);
        state.Theme = theme;
        Window = App.Create(Harness, state);
        Window.Show();
    }

    private static JsonObject Entry(string id, string name) => new() { ["id"] = id, ["name"] = name, ["reasoning"] = true, ["contextWindow"] = 200_000, ["maxTokens"] = 8192, ["input"] = new JsonArray("text", "image") };

    /// <summary>Sends without waiting for the answer.</summary>
    public void Send(string text)
    {
        Session.Draft = text;
        Assert.True(Session.SendCommand.CanExecute(null));
        Session.SendCommand.Execute(null);
    }

    public async Task Until(Func<bool> done, string what)
    {
        for (var i = 0; i < 600; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (done()) return;
            await Task.Delay(20);
        }
        Assert.Fail($"Timed out waiting for {what}. Items: {string.Join(" | ", Main.Session?.Items.Select(i => i switch { NoticeItem n => n.Text, TextItem t => t.Text, ToolItem t => t.Verb + " " + t.Target, _ => i.GetType().Name }) ?? [])}");
    }
    public Task Idle() => Until(() => !Session.IsRunning && !Session.IsOpening, "the agent to finish");

    /// <summary>Finds a control by name. A view enters the visual tree with the next layout pass, so this waits for it.</summary>
    public async Task<T> FindAsync<T>(string name) where T : Control
    {
        T? Find() => Window.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.Name == name);
        await Until(() => Find() is not null, $"the control {name}");
        return Find()!;
    }

    /// <summary>Saves the window as a picture when <c>TAUSHARP_SHOTS</c> names a folder.</summary>
    public Task ShotAsync(string name) => ShotAsync(name, Window);

    /// <summary>Saves another top level, such as the list that a drop-down opens.</summary>
    public static async Task ShotAsync(string name, TopLevel top)
    {
        var dir = Environment.GetEnvironmentVariable("TAUSHARP_SHOTS");
        // Only a picture that someone looks at has to wait for the animations.
        for (var i = 0; i < (dir is { Length: > 0 } ? 12 : 1); i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); await Task.Delay(25); }
        var frame = top.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (dir is not { Length: > 0 }) return;
        Directory.CreateDirectory(dir);
        frame.Save(Path.Combine(dir, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }

    public async ValueTask DisposeAsync()
    {
        await Main.DisposeAsync();
        Window.Hide();
        try { Directory.Delete(Root, true); } catch (IOException) { /* A closing process can still hold a file. */ }
    }
}

/// <summary>Answers like LM Studio.</summary>
public sealed class LocalServer : IDisposable
{
    private readonly HttpListener _listener;
    public string Url { get; }

    public LocalServer()
    {
        for (; ; )
        {
            Url = $"http://127.0.0.1:{Random.Shared.Next(20000, 60000)}";
            // A listener that could not start is disposed.
            _listener = new();
            _listener.Prefixes.Add(Url + "/");
            try { _listener.Start(); break; } catch (HttpListenerException) { /* The port is taken. */ }
        }
        _ = Task.Run(async () =>
        {
            while (_listener.IsListening)
                try { await AnswerAsync(await _listener.GetContextAsync()); }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { /* Closed by one side. */ }
        });
    }

    private static async Task AnswerAsync(HttpListenerContext c)
    {
        var (type, text) = c.Request.Url!.AbsolutePath switch
        {
            "/api/v1/models" => ("application/json", """
                {"models":[
                  {"type":"llm","key":"openai/gpt-oss-20b","display_name":"GPT-OSS 20B","loaded_instances":[{"id":"openai/gpt-oss-20b","config":{"context_length":65536}}],"max_context_length":131072,"capabilities":{"vision":false,"trained_for_tool_use":true}},
                  {"type":"llm","key":"google/gemma-4-26b","display_name":"Gemma 4 26B","loaded_instances":[],"max_context_length":262144,"capabilities":{"vision":true,"trained_for_tool_use":true}}]}
                """),
            "/v1/chat/completions" => ("text/event-stream", """
                data: {"id":"1","choices":[{"index":0,"delta":{"role":"assistant","content":"Hello from this computer."}}]}

                data: {"id":"1","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5}}

                data: [DONE]


                """),
            _ => ("application/json", """{"data":[]}"""),
        };
        c.Response.ContentType = type;
        await c.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(text));
        c.Response.Close();
    }

    public void Dispose() => _listener.Close();
}
