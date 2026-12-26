using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TauSharp.Ai;
using TauSharp.Desktop.Hosting;
using TauSharp.Extensibility;
using TauSharp.Mobile.ViewModels;
using TauSharp.Mobile.Views;
using TauSharp.Projects;
using TauSharp.Remote;
using Page = TauSharp.Mobile.ViewModels.Page;
using MainViewModel = TauSharp.Desktop.ViewModels.MainViewModel;

namespace TauSharp.Mobile.Tests;

public static class TestApp
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    private static readonly Lazy<HeadlessUnitTestSession> Session = new(() => HeadlessUnitTestSession.StartNew(typeof(TestApp)));
    public static Task Run(Func<Task> test) => Session.Value.Dispatch(async () => { await test(); return true; }, CancellationToken.None);
}

/// <summary>The phone app in a window of an iPhone's size, connected over a real connection to the real desktop app without its window.</summary>
public sealed class Pair : IAsyncDisposable
{
    private sealed class Platform : IPhonePlatform
    {
        public string? Secret { get; set; }
        public string Name => "Test phone";
        public string? Load() => Secret;
        public void Save(string? secret) => Secret = secret;
    }

    private readonly Platform _platform = new();
    public string Root { get; } = Directory.CreateTempSubdirectory("tausharp-phone-").FullName;
    public string Cwd { get; }
    public FauxApi Model { get; } = new();
    public Harness Harness { get; }
    public MainViewModel Desk { get; }
    public AppViewModel Phone { get; private set; }
    public Window Window { get; }
    public ConversationViewModel Open => Phone.Conversation;
    public string? Saved => _platform.Secret;

    public Pair(bool dark = false, Action<Pair>? prepare = null)
    {
        Cwd = Directory.CreateDirectory(Path.Combine(Root, "shop")).FullName;
        // Other test programs run at the same time and use the usual port. One of them could take it while a test has turned the phones off.
        var agent = Directory.CreateDirectory(Path.Combine(Root, "agent")).FullName;
        File.WriteAllText(Path.Combine(agent, "phone.json"), JsonSerializer.Serialize(PhoneFile.Empty with { Port = 20_000 + Environment.ProcessId % 10_000 }, RemoteJson.Default.PhoneFile));
        Harness = new(agent, services =>
        {
            services.Models.Register((IChatApi)Model);
            services.Models.Register("faux", new JsonObject
            {
                ["name"] = "Faux", ["baseUrl"] = "http://faux", ["api"] = FauxApi.ApiId, ["apiKey"] = "faux-key",
                ["models"] = new JsonArray(new JsonObject { ["id"] = "faux-1", ["name"] = "Faux Large", ["reasoning"] = true, ["contextWindow"] = 200_000, ["maxTokens"] = 8192, ["input"] = new JsonArray("text", "image") }),
            });
        });
        Harness.SetSetting("defaultProvider", "faux");
        Harness.SetSetting("defaultModel", "faux-1");
        Harness.SetSetting("defaultProjectTrust", "always");
        prepare?.Invoke(this);
        Desk = new(Harness, DesktopState.Load(Harness.AgentDir));
        Application.Current!.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        Phone = new(_platform);
        Window = new Window { Width = 390, Height = 780, Content = new MainView { DataContext = Phone } };
        Window.Show();
        Window.SetRenderScaling(2);
    }

    public async Task ConnectAsync()
    {
        await Desk.StartAsync();
        await Desk.Phones.SetAsync(true);
        Assert.Null(Desk.Phones.Error);
        Phone.OpenLink(Desk.Phones.NewLink(["127.0.0.1"])!.ToString());
        Assert.Equal(Page.Confirm, Phone.Page);
        Tap("Connect");
        await Until(() => Phone is { Page: Page.Home, IsOnline: true, Home.IsLoading: false }, "the phone to connect");
    }

    /// <summary>The app was closed and starts again.</summary>
    public void Restart()
    {
        Phone.Pause();
        Phone = new(_platform);
        Window.Content = new MainView { DataContext = Phone };
        Phone.Start();
    }

    public async Task Until(Func<bool> done, string what)
    {
        for (var i = 0; i < 600; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (done()) return;
            await Task.Delay(20);
        }
        Assert.Fail($"Timed out waiting for {what}. Page {Phone.Page}, problem {Phone.Problem}, texts: {string.Join(" | ", Texts())}");
    }

    public IEnumerable<string> Texts() => Window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? t.Inlines?.Text ?? "").Where(t => t.Length > 0);
    public T Find<T>(string name) where T : Control => Window.GetVisualDescendants().OfType<T>().First(c => c.Name == name && c.IsEffectivelyVisible);

    private Button Button(string text) => Window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.IsEffectivelyVisible && (Avalonia.Automation.AutomationProperties.GetName(b) == text || b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text)))
        ?? throw new Xunit.Sdk.XunitException($"No button {text}. Texts: {string.Join(" | ", Texts())}");

    /// <summary>A finger on the middle of a button, so that anything in front of it or too small fails.</summary>
    public void Tap(string text)
    {
        Dispatcher.UIThread.RunJobs();
        var button = Button(text);
        button.BringIntoView();
        Dispatcher.UIThread.RunJobs();
        if (!button.Classes.Contains("inlineLink")) Assert.True(button.Bounds is { Height: >= 44, Width: >= 44 }, $"{text} is {button.Bounds.Size}");
        var at = button.TranslatePoint(new(button.Bounds.Width / 2, button.Bounds.Height / 2), Window)!.Value;
        var finger = Window.TouchBegin(at);
        Window.TouchEnd(finger, at);
        Dispatcher.UIThread.RunJobs();
    }

    public void Swipe(Point from, Point to)
    {
        var finger = Window.TouchBegin(from);
        for (var i = 1; i <= 8; i++) Window.TouchMove(finger, from + (to - from) * (i / 8.0));
        Window.TouchEnd(finger, to);
        Dispatcher.UIThread.RunJobs();
    }

    public void Write(string text) { Find<TextBox>("Input").Text = text; Tap("Send"); }

    public async Task ShotAsync(string name)
    {
        for (var i = 0; i < 12; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); await Task.Delay(25); }
        var frame = Window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("TAUSHARP_SHOTS") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        frame.Save(Path.Combine(dir, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }

    public async ValueTask DisposeAsync()
    {
        Phone.Pause();
        await Desk.DisposeAsync();
        Window.Hide();
        try { Directory.Delete(Root, true); } catch (IOException) { /* A closing process can still hold a file. */ }
    }
}

public sealed class PhoneTests
{
    private static void Script(Pair p)
    {
        File.WriteAllText(Path.Combine(p.Cwd, "Cart.cs"), "var sum = 0m;\nreturn Math.Round(sum, 2);\n");
        p.Model.Reply((_, _) => FauxApi.Message(new ThinkingContent { Thinking = "The total is rounded once at the end." }, new TextContent("I'll look at how the total is calculated."),
                new ToolCall { Id = "c1", Name = "read", Arguments = new JsonObject { ["path"] = "Cart.cs" } }))
            .Call("edit", new JsonObject { ["path"] = "Cart.cs", ["edits"] = new JsonArray(new JsonObject { ["oldText"] = "return Math.Round(sum, 2);", ["newText"] = "// Each line is rounded already.\nreturn sum;" }) })
            .Call("bash", new JsonObject { ["command"] = "echo 'Passed! 14 tests, 0 failed'" })
            .Reply("The total now matches the receipt. The cart rounded **once at the end**, but each receipt line is rounded on its own.\n\n- `Total()` rounds every line and then adds them up.\n- Halves round away from zero.\n\n```csharp\nsum += Math.Round(line.Price * line.Count, 2, MidpointRounding.AwayFromZero);\n```\n\n| Case | Before | After |\n|---|---:|---:|\n| 3 × 0.335 | 1.01 | 1.02 |");
    }

    [Theory, InlineData(false), InlineData(true)]
    public Task A_phone_connects_and_works_on_a_session(bool dark) => TestApp.Run(async () =>
    {
        await using var p = new Pair(dark);
        var name = dark ? "dark" : "light";
        await p.ShotAsync($"connect-{name}");
        await p.Desk.StartAsync();
        await p.Desk.NewSessionAsync(p.Cwd);
        p.Phone.OpenLink("https://example.com");
        Assert.Contains("not a link from TauSharp", p.Phone.Problem);
        await p.ConnectAsync();
        Assert.Single(p.Desk.Phones.Phones);
        await p.Until(() => p.Phone.Home.Sections.Any(s => s.Title == "shop"), "the folder");
        await p.ShotAsync($"home-{name}");

        // A new session starts in the folder. The computer's window stays where it is.
        var shown = p.Desk.Session;
        p.Phone.Home.Sections.Single(s => s.Title == "shop").New!.Execute(null);
        await p.Until(() => p.Open is { IsLoading: false, IsEmpty: true }, "the new session");
        Assert.Same(shown, p.Desk.Session);
        await p.ShotAsync($"new-{name}");
        Script(p);
        p.Write("Receipts and the cart differ by a cent. Find out why and fix it.");
        Assert.Equal("", p.Open.Draft);
        await p.Until(() => p.Open is { IsWorking: false } && p.Open.Items.OfType<TextItem>().Any(t => t.Text.EndsWith("1.02 |")), "the answer");
        Assert.Equal(["Receipts and the cart differ by a cent. Find out why and fix it."], p.Open.Items.OfType<YouItem>().Select(y => y.Text));
        await p.ShotAsync($"session-{name}");
        Assert.True(p.Find<ScrollViewer>("Scroll") is var scroll && scroll.Offset.Y >= scroll.Extent.Height - scroll.Viewport.Height - 1);

        // Steps open on demand.
        var edit = p.Open.Items.OfType<StepItem>().Single(s => s.HasChanges);
        p.Tap(edit.Verb);
        await p.Until(() => edit.Patch is not null, "the changes");
        Assert.Contains("return sum;", edit.Patch);
        await p.ShotAsync($"changes-{name}");

        p.Tap("Back");
        Assert.Equal(Page.Home, p.Phone.Page);
        await p.Until(() => p.Phone.Home.Sections.Single(s => s.Title == "shop").Rows.Any(r => r.Title.StartsWith("Receipts")), "the session in the list");
        await p.ShotAsync($"home-session-{name}");
        p.Tap("This computer");
        await p.ShotAsync($"computer-{name}");
        p.Tap("Disconnect this phone");
        p.Tap("Disconnect");
        Assert.Equal(Page.Connect, p.Phone.Page);
        Assert.Null(p.Saved);
    });

    [Theory, InlineData(false), InlineData(true)]
    public Task Questions_are_answered_on_the_phone(bool dark) => TestApp.Run(async () =>
    {
        await using var p = new Pair(dark);
        await p.ConnectAsync();
        var session = (await p.Desk.NewSessionAsync(p.Cwd))!;
        await p.Until(() => !session.IsOpening, "the session");
        var pick = session.UI.SelectAsync("Which database should the tests use?", ["SQLite in memory", "PostgreSQL in a container, which takes a minute to start but behaves like production", "Skip these tests"]);
        await p.Until(() => p.Phone.Home.Sections.SelectMany(s => s.Rows).Any(r => r.NeedsYou), "the mark in the list");
        p.Tap("Asks you");
        await p.Until(() => p.Open.Question is not null, "the question");
        await p.ShotAsync($"question-{(dark ? "dark" : "light")}");
        p.Tap("SQLite in memory");
        await p.Until(() => pick.IsCompleted, "the answer");
        Assert.Equal("SQLite in memory", await pick);
        await p.Until(() => p.Open.Question is null, "the question to go");

        var text = session.UI.InputAsync("What should the branch be called?", "feature/name");
        await p.Until(() => p.Open.Question is { IsText: true }, "the second question");
        p.Open.Question!.Text = "rounding";
        p.Tap("Continue");
        await p.Until(() => text.IsCompleted, "the text");
        Assert.Equal("rounding", await text);

        // Answered on the computer, it goes away here as well.
        var sure = session.UI.ConfirmAsync("Delete the branch?", "It has 3 commits that are nowhere else.");
        await p.Until(() => p.Open.Question is not null, "the third question");
        await p.ShotAsync($"confirm-{(dark ? "dark" : "light")}");
        session.CurrentDialog!.Choices[0].Pick.Execute(null);
        Assert.True(await sure);
        await p.Until(() => p.Open.Question is null, "it to go away");
    });

    [Fact]
    public Task Texts_stream_wait_and_stop() => TestApp.Run(async () =>
    {
        await using var p = new Pair();
        await p.ConnectAsync();
        p.Phone.Home.Sections[0].New!.Execute(null);
        await p.Until(() => p.Open.IsEmpty, "the conversation");
        p.Model.DeltaDelay = TimeSpan.FromMilliseconds(60);
        p.Model.Reply(string.Join(' ', Enumerable.Range(1, 400).Select(i => $"word{i}")));
        p.Write("Count.");
        await p.Until(() => p.Open.Items.OfType<TextItem>().Any(t => t.Text.Contains("word3")), "text that streams");
        var first = p.Open.Items.OfType<TextItem>().Single();
        p.Write("And then?");
        await p.Until(() => p.Open.HasQueue, "the waiting message");
        await p.ShotAsync("streaming");
        Assert.Same(first, p.Open.Items.OfType<TextItem>().Single());
        p.Tap("Stop the agent");
        await p.Until(() => !p.Open.IsWorking, "the agent to stop");
        await p.Until(() => p.Open.Draft == "And then?", "the waiting text to come back");
        await p.Until(() => p.Desk.AllRows.Single(r => r.Open is not null).Open!.Items.OfType<Desktop.ViewModels.TextItem>().Single().Text == first.Text, "both sides to say the same");
        p.Write("/settings");
        await p.Until(() => p.Open.Items.OfType<NoticeItem>().Any(n => n.Text.Contains("only works on the computer")), "the refusal");
    });

    [Fact]
    public Task A_long_conversation_scrolls_with_a_finger_and_shows_earlier_messages() => TestApp.Run(async () =>
    {
        await using var p = new Pair();
        await p.ConnectAsync();
        var session = (await p.Desk.NewSessionAsync(p.Cwd))!;
        await p.Until(() => !session.IsOpening, "the session");
        for (var i = 1; i <= 100; i++) session.UI.Notify($"Note {i}, which is long enough to need a second line on a phone.", NotifyLevel.Info);
        await p.Until(() => p.Phone.Home.Sections.Any(s => s.Title == "shop" && s.Rows.Count == 1), "the session in the list");
        p.Phone.Home.Sections.Single(s => s.Title == "shop").Rows[0].Open.Execute(null);
        await p.Until(() => p.Open.Items.Count == 60, "the last page");
        await p.ShotAsync("long");
        var scroll = p.Find<ScrollViewer>("Scroll");
        var end = scroll.Extent.Height - scroll.Viewport.Height;
        Assert.Equal(end, scroll.Offset.Y, 1.0);

        p.Swipe(new(200, 300), new(200, 560));
        await p.Until(() => scroll.Offset.Y < end - 200, "the finger to scroll");
        // It glides on with each frame, so one look without a move is not the end.
        var (last, rests) = (-1.0, 0);
        await p.Until(() => { AvaloniaHeadlessPlatform.ForceRenderTimerTick(); rests = scroll.Offset.Y == last ? rests + 1 : 0; last = scroll.Offset.Y; return rests == 15; }, "it to come to rest");
        await p.ShotAsync("scrolled");
        Assert.True(p.Find<Button>("ToEnd").IsVisible);
        // Reading on, new messages do not pull the reader away.
        var at = scroll.Offset.Y;
        session.UI.Notify("One more.", NotifyLevel.Info);
        await p.Until(() => p.Open.Items.Count == 61, "the new note");
        Assert.Equal(at, scroll.Offset.Y, 1.0);
        p.Tap("Jump to latest");
        await p.Until(() => scroll.Offset.Y >= scroll.Extent.Height - scroll.Viewport.Height - 1, "the end");

        p.Tap("Show earlier messages");
        await p.Until(() => p.Open is { HasEarlier: false } && p.Open.Items.Count >= 101, "the earlier messages");
        // A swipe from the edge goes back.
        p.Swipe(new(6, 400), new(220, 410));
        Assert.Equal(Page.Home, p.Phone.Page);
    });

    [Fact]
    public Task The_phone_comes_back_and_keeps_what_was_written() => TestApp.Run(async () =>
    {
        await using var p = new Pair();
        await p.ConnectAsync();
        p.Phone.Home.Sections[0].New!.Execute(null);
        await p.Until(() => p.Open.IsEmpty, "the conversation");
        p.Model.Reply("Hello.");
        p.Write("Hi");
        await p.Until(() => p.Open is { IsWorking: false } && p.Open.Items.Count == 2, "the answer");

        await p.Desk.Phones.SetAsync(false);
        await p.Until(() => p.Phone.ShowOffline, "the phone to notice");
        p.Write("Are you there?");
        Assert.Equal("Are you there?", p.Open.Draft);
        Assert.Equal(2, p.Open.Items.Count);
        await p.ShotAsync("offline");
        await p.Desk.Phones.SetAsync(true);
        Assert.Null(p.Desk.Phones.Error);
        await p.Until(() => p.Phone.IsOnline, "the phone to come back");
        p.Model.Reply("Yes.");
        p.Tap("Send");
        await p.Until(() => p.Open.Items.OfType<TextItem>().Any(t => t.Text == "Yes."), "the second answer");
        Assert.Equal(4, p.Open.Items.Count);

        // iOS stops apps in the background.
        p.Phone.Pause();
        p.Phone.Resume();
        await p.Until(() => p.Phone.IsOnline && p.Open.Items.Count == 4, "the conversation after the pause");
        p.Restart();
        await p.Until(() => p.Phone.Home.Sections.Any(s => s.Rows.Any(r => r.Title == "Hi")), "the list after a restart");

        p.Desk.Phones.Remove(p.Desk.Phones.Phones.Single());
        await p.Until(() => p.Phone.Page == Page.Connect, "the phone to learn that it was removed");
        Assert.Contains("no longer knows this phone", p.Phone.Problem);
        Assert.Null(p.Saved);
    });

    [Theory, InlineData(false), InlineData(true)]
    public Task Threads_of_a_project_ask_and_get_answers(bool dark) => TestApp.Run(async () =>
    {
        var name = dark ? "dark" : "light";
        await using var p = new Pair(dark, p =>
        {
            var s = p.Harness.Projects.Create("Checkout rewrite", "Move checkout to the new payment service.", [p.Cwd]);
            var ask = s.CreateThread(id => new()
            {
                Id = id, Title = "Choose the retry policy", Task = "Find out how failed payments should be retried.", State = Projects.ThreadState.WaitingOnYou, Directory = p.Cwd, LastText = "The payment service allows retries for 24 hours.",
                Steps = [new Step("Read the payment API", "done"), new Step("Compare policies", "doing"), new Step("Write the client", "todo")],
                Decisions = [new Decision { Id = "d1", Question = "How often should a failed payment be retried?", Options = ["Three times over an hour", "Once, then ask the customer"], Recommended = 0 }],
            });
            s.AppendTranscript(ask.Id, Author.Coordinator, null, "Find out how failed payments should be retried.");
            s.AppendTranscript(ask.Id, Author.Thread, null, "The service allows retries for **24 hours**. Most shops stop after an hour.");
            s.CreateThread(id => new() { Id = id, Title = "Map error codes", Task = "Map them", State = Projects.ThreadState.Resolved, Directory = p.Cwd, LastText = "All 31 codes have a message." });
        });
        for (var i = 0; i < 6; i++) p.Model.Reply("Noted.");
        await p.ConnectAsync();
        await p.ShotAsync($"projects-{name}");
        p.Tap("Checkout rewrite");
        await p.Until(() => p.Open is { IsLoading: false, IsProject: true, WaitingThreads: 1 }, "the project");
        await p.ShotAsync($"project-{name}");
        p.Tap("Threads");
        await p.ShotAsync($"threads-{name}");
        p.Tap("Choose the retry policy");
        await p.Until(() => p.Open.Thread is { Choices.Count: 2 }, "the thread");
        await p.ShotAsync($"thread-{name}");
        p.Tap("Three times over an hour");
        await p.Until(() => p.Harness.Projects.List().Single().TryGetThread(1)!.Decisions.Count == 0, "the answer to arrive");
        await p.Until(() => p.Open.Thread is { Question: null }, "the question to go");
        p.Tap("Back"); p.Tap("Back"); p.Tap("Back");
        Assert.Equal(Page.Home, p.Phone.Page);
    });
}
