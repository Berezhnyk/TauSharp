using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input.Platform;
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
    private sealed class Platform(string folder) : IPhonePlatform
    {
        public string FileFolder => folder;
        public List<string> Shown { get; } = [];
        public void Show(string path) => Shown.Add(path);
        public string? Secret { get; set; }
        public string Name => "Test phone";
        public string? Load() => Secret;
        public void Save(string? secret) => Secret = secret;
    }

    private readonly Platform _platform;
    public string Root { get; } = Directory.CreateTempSubdirectory("tausharp-phone-").FullName;
    public string Cwd { get; }
    public FauxApi Model { get; } = new();
    public Harness Harness { get; }
    public MainViewModel Desk { get; }
    public AppViewModel Phone { get; private set; }
    public Window Window { get; }
    public ConversationViewModel Open => Phone.Conversation;
    /// <summary>Files that the phone gave to the system to show.</summary>
    public IReadOnlyList<string> Shown => _platform.Shown;
    public string Copies => _platform.FileFolder;
    public string? Saved => _platform.Secret;

    /// <summary>What the model was asked with.</summary>
    public (string Model, ThinkingLevel Effort)? Used => Desk.AllRows.Select(r => r.Open?.Conversation?.Session).FirstOrDefault(s => s?.Model is not null) is { } s ? (s.Model!.Id, s.ThinkingLevel) : null;

    public Pair(bool dark = false, Action<Pair>? prepare = null)
    {
        _platform = new(Path.Combine(Root, "phone"));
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
                ["models"] = new JsonArray(new JsonObject { ["id"] = "faux-1", ["name"] = "Faux Large", ["reasoning"] = true, ["contextWindow"] = 200_000, ["maxTokens"] = 8192, ["input"] = new JsonArray("text", "image") },
                    new JsonObject { ["id"] = "faux-2", ["name"] = "Faux Small", ["reasoning"] = false, ["contextWindow"] = 64_000, ["maxTokens"] = 8192, ["input"] = new JsonArray("text") }),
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
        await Until(() => Phone is { Page: Page.Home, IsOnline: true, Home.IsLoading: false, Home.ModelName: not null }, "the phone to connect");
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

    private Button Button(string text) => Window.GetVisualDescendants().OfType<Button>().LastOrDefault(b => b.IsEffectivelyVisible && (Avalonia.Automation.AutomationProperties.GetName(b) == text || b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text)))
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
        var dir = Environment.GetEnvironmentVariable("TAUSHARP_SHOTS");
        // Only a picture that someone looks at has to wait for the animations.
        for (var i = 0; i < (dir is { Length: > 0 } ? 12 : 1); i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); await Task.Delay(25); }
        var frame = Window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (dir is not { Length: > 0 }) return;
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

        // The app opens where the user writes. A new session starts in the chosen folder. The computer's window stays where it is.
        var shown = p.Desk.Session;
        p.Tap("Choose a folder");
        await p.ShotAsync($"places-{name}");
        p.Tap("shop");
        Assert.Equal("What should happen in shop?", p.Phone.Home.Heading);
        Script(p);
        p.Find<TextBox>("Input").Text = "Receipts and the cart differ by a cent. Find out why and fix it.";
        await p.ShotAsync($"write-{name}");
        // Yellow is only ever a fill under black.
        Assert.Equal(Avalonia.Media.Color.Parse("#161615"), (p.Find<Button>("SendButton").GetVisualDescendants().OfType<Ui.Icon>().Single().Foreground as Avalonia.Media.ISolidColorBrush)?.Color);
        p.Tap("Send");
        Assert.Equal(Page.Conversation, p.Phone.Page);
        Assert.Equal(("", ""), (p.Open.Draft, p.Phone.Home.Draft));
        await p.ShotAsync($"new-{name}");
        Assert.Same(shown, p.Desk.Session);
        await p.Until(() => p.Open is { IsWorking: false } && p.Open.Items.OfType<TextItem>().Any(t => t.Text.EndsWith("1.02 |")), "the answer");
        Assert.Equal(["Receipts and the cart differ by a cent. Find out why and fix it."], p.Open.Items.OfType<YouItem>().Select(y => y.Text));
        await p.ShotAsync($"session-{name}");
        Assert.True(p.Find<ScrollViewer>("Scroll") is var scroll && scroll.Offset.Y >= scroll.Extent.Height - scroll.Viewport.Height - 1);

        // One row stands for all steps, and lists them on demand.
        var steps = p.Open.Items.OfType<StepItem>().Single();
        Assert.Contains("tool call", steps.Verb);
        p.Tap(steps.Verb);
        await p.Until(() => steps.Output is not null, "the list of steps");
        Assert.Contains("Edit", steps.Output);
        await p.ShotAsync($"steps-{name}");
        p.Desk.Settings.HideSteps = false;
        await p.Until(() => p.Open.Items.OfType<StepItem>().Any(s => s.HasChanges), "every step");
        var edit = p.Open.Items.OfType<StepItem>().Single(s => s.HasChanges);
        p.Tap(edit.Verb);
        await p.Until(() => edit.Patch is not null, "the changes");
        Assert.Contains("return sum;", edit.Patch);
        await p.ShotAsync($"changes-{name}");

        p.Tap("Back");
        Assert.Equal(Page.Home, p.Phone.Page);
        await p.Until(() => p.Phone.Home.Recent.Any(r => r.Title.StartsWith("Receipts")), "the session in the list");
        await p.ShotAsync($"home-session-{name}");
        p.Tap("See all");
        await p.ShotAsync($"all-{name}");
        p.Tap("Receipts and the cart differ by a cent. Find out why and fix it.");
        await p.Until(() => p.Open.Items.Count > 3, "the session again");
        p.Tap("Back");
        Assert.Equal(Page.All, p.Phone.Page);
        p.Tap("New in shop");
        Assert.Equal((Page.Home, "shop"), (p.Phone.Page, p.Phone.Home.PlaceName));
        await p.Until(() => p.Find<TextBox>("Input").IsFocused, "the message box to take the keyboard");
        p.Tap("This computer");
        await p.ShotAsync($"computer-{name}");
        p.Tap("Disconnect this phone");
        p.Tap("Disconnect");
        Assert.Equal(Page.Connect, p.Phone.Page);
        Assert.Null(p.Saved);
    });

    [Theory, InlineData(false), InlineData(true)]
    public Task Connecting_can_be_stopped_and_tried_again(bool dark) => TestApp.Run(async () =>
    {
        await using var p = new Pair(dark);
        // Takes the connection and never answers, like a computer that is out of reach.
        using var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        silent.Start();
        var link = new PairingLink("Desk", ["127.0.0.1"], ((System.Net.IPEndPoint)silent.LocalEndpoint).Port, Secrets.NewKey(), "code");
        p.Phone.OpenLink(link.ToString());
        await p.Until(() => p.Texts().Any(t => t.Contains("same Wi-Fi") && t.Contains("Tailscale")), "what connecting needs");
        p.Tap("Connect");
        await p.Until(() => p.Phone.IsPairing, "the phone to connect");
        await p.Until(() => p.Texts().Any(t => t.Contains("same Wi-Fi") && t.Contains("Tailscale")), "what connecting needs");
        await p.ShotAsync($"connecting-{(dark ? "dark" : "light")}");
        p.Tap("Cancel");
        await p.Until(() => !p.Phone.IsPairing, "it to stop");
        Assert.True(p.Phone is { Page: Page.Confirm, Problem: null, Computer: null });

        // The way back stops it too, and then leaves the page.
        p.Tap("Connect");
        Assert.True(p.Phone.GoBack());
        await p.Until(() => !p.Phone.IsPairing, "it to stop again");
        p.Tap("Cancel");
        Assert.Equal(Page.Connect, p.Phone.Page);

        // Another code takes the place of the one that it is still trying.
        p.Phone.OpenLink(link.ToString());
        p.Tap("Connect");
        p.Phone.OpenLink(link.ToString());
        await p.Until(() => !p.Phone.IsPairing, "the old code to end");
        await p.ConnectAsync();
    });

    [Theory, InlineData(false), InlineData(true)]
    public Task Questions_are_answered_on_the_phone(bool dark) => TestApp.Run(async () =>
    {
        await using var p = new Pair(dark);
        await p.ConnectAsync();
        var session = (await p.Desk.NewSessionAsync(p.Cwd))!;
        await p.Until(() => !session.IsOpening, "the session");
        var pick = session.UI.SelectAsync("Which database should the tests use?", ["SQLite in memory", "PostgreSQL in a container, which takes a minute to start but behaves like production", "Skip these tests"]);
        await p.Until(() => p.Phone.Home.Recent is [{ NeedsYou: true }, ..], "the mark in the list");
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
    public Task A_finger_on_a_message_scrolls_and_selects_nothing() => TestApp.Run(async () =>
    {
        await using var p = new Pair();
        await p.ConnectAsync();
        var words = string.Join(' ', Enumerable.Repeat("The totals are rounded once at the end.", 12));
        p.Model.Reply(string.Join("\n\n", Enumerable.Range(1, 12).Select(i => $"Part {i}. {words}\n\n```csharp\nvar part = {i};\n```")));
        p.Write("Explain the totals");
        await p.Until(() => p.Texts().Any(t => t.StartsWith("Part 12.")), "the answer");
        await p.ShotAsync("scroll-end");
        var scroll = p.Find<ScrollViewer>("Scroll");
        var texts = p.Window.GetVisualDescendants().OfType<SelectableTextBlock>().ToList();
        Assert.NotEmpty(texts);
        void NothingSelected()
        {
            Assert.All(texts, t => Assert.Equal(t.SelectionStart, t.SelectionEnd));
            Assert.DoesNotContain(texts, t => t.IsFocused);
        }

        foreach (var (what, start) in new[] { ("a paragraph", "Part 12."), ("code", "var part = 12") })
        {
            scroll.ScrollToEnd();
            Dispatcher.UIThread.RunJobs();
            var text = texts.First(t => (t.Text ?? t.Inlines?.Text ?? "").StartsWith(start) || t.Inlines?.Text?.StartsWith(start) == true);
            var from = text.TranslatePoint(new(40, 10), p.Window)!.Value;
            var before = scroll.Offset.Y;
            // The keyboard stays open while the finger only rests on a text.
            p.Find<TextBox>("Input").Focus();
            var finger = p.Window.TouchBegin(from);
            p.Window.TouchMove(finger, from + new Point(3, 4));
            NothingSelected();
            Assert.True(p.Find<TextBox>("Input").IsFocused, what);
            for (var i = 1; i <= 10; i++) p.Window.TouchMove(finger, from + new Point(3, i * 20));
            NothingSelected();
            Assert.InRange(before - scroll.Offset.Y, 150, 200);
            p.Window.TouchEnd(finger, from + new Point(3, 200));
            // It glides on after the finger is gone.
            var (last, rests) = (-1.0, 0);
            await p.Until(() => { AvaloniaHeadlessPlatform.ForceRenderTimerTick(); rests = scroll.Offset.Y == last ? rests + 1 : 0; last = scroll.Offset.Y; return rests == 15; }, "it to come to rest");
        }

        // Two and three quick taps would select a word and a paragraph.
        var at = texts.Select(t => t.TranslatePoint(new(40, 10), p.Window)!.Value).First(a => a.Y is > 120 and < 500);
        for (var i = 0; i < 3; i++) { var finger = p.Window.TouchBegin(at); p.Window.TouchEnd(finger, at); NothingSelected(); }

        // A long press still copies the message.
        await p.Window.Clipboard!.SetTextAsync("nothing");
        await Task.Delay(700);
        var held = p.Window.TouchBegin(at);
        string? copied = null;
        for (var i = 0; i < 100 && copied is null or "nothing"; i++) { await Task.Delay(20); Dispatcher.UIThread.RunJobs(); copied = await p.Window.Clipboard.TryGetTextAsync(); }
        p.Window.TouchEnd(held, at);
        Dispatcher.UIThread.RunJobs();
        Assert.StartsWith("Part 1. The totals", copied);
        Assert.DoesNotContain(texts, t => t.ContextFlyout?.IsOpen == true);
        NothingSelected();
    });

    [Fact]
    public Task The_phone_comes_back_and_keeps_what_was_written() => TestApp.Run(async () =>
    {
        await using var p = new Pair();
        await p.ConnectAsync();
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
        p.Tap("See all");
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
        Assert.Equal(Page.All, p.Phone.Page);
        p.Tap("Back");
        Assert.Equal(Page.Home, p.Phone.Page);
    });

    [Theory, InlineData(false), InlineData(true)]
    public Task The_model_and_its_effort_are_chosen_as_on_the_computer(bool dark) => TestApp.Run(async () =>
    {
        var name = dark ? "dark" : "light";
        await using var p = new Pair(dark);
        await p.ConnectAsync();
        Assert.Equal(("Faux Large", "Medium"), (p.Phone.Home.ModelName, p.Phone.Home.EffortName));
        p.Tap("Choose a model");
        await p.ShotAsync($"models-{name}");
        p.Tap("Faux Small");
        // It can't think, so there is no effort to choose.
        Assert.Equal(("Faux Small", null), (p.Phone.Home.ModelName, p.Phone.Home.EffortName));
        p.Tap("Choose a model");
        p.Tap("Close");
        Assert.Null(p.Phone.Sheet);
        p.Tap("Choose a model");
        p.Tap("Faux Large");
        p.Tap("Choose the effort");
        await p.ShotAsync($"efforts-{name}");
        p.Tap("High");
        Assert.Equal("High", p.Phone.Home.EffortName);
        p.Model.Reply("Hello.");
        p.Write("Hi");
        Assert.Equal("High", p.Open.EffortName);
        await p.Until(() => p.Open is { IsWorking: false } && p.Open.Items.Count == 2, "the answer");
        Assert.Equal(("faux-1", ThinkingLevel.High), p.Used);
        // The next conversation starts with the computer's defaults, which did not change.
        Assert.Equal("Medium", p.Phone.Home.EffortName);
        Assert.Null(p.Harness.GetSetting("defaultThinkingLevel"));

        p.Tap("Choose the effort");
        p.Tap("Low");
        await p.Until(() => p.Open.EffortName == "Low", "the computer to say so");
        p.Tap("Choose a model");
        p.Tap("Faux Small");
        await p.Until(() => p.Open is { ModelName: "Faux Small", EffortName: null }, "the other model");
        Assert.Equal(("faux-2", ThinkingLevel.Off), p.Used);

        // The command opens the same list.
        p.Write("/model faux large");
        Assert.Equal(("faux large", ""), (p.Phone.Sheet!.Query, p.Open.Draft));
        Assert.Single(p.Phone.Sheet.Rows.OfType<SheetRow>());
        p.Tap("Close");

        // Changed on the computer, it shows here as well.
        var session = p.Desk.AllRows.Single(r => r.Open is not null).Open!;
        await session.SetModelAsync(p.Harness.Models.Available.Single(m => m.Id == "faux-1"));
        await p.Until(() => p.Open.ModelName == "Faux Large", "the computer's choice");
        p.Desk.Settings.MakeDefault(p.Harness.Models.Available.Single(m => m.Id == "faux-2"));
        await p.Until(() => p.Phone.Home.ModelName == "Faux Small", "the new default");
    });

    [Fact]
    public Task Many_models_can_be_searched() => TestApp.Run(async () =>
    {
        await using var p = new Pair(prepare: p => p.Harness.Models.Register("many", new JsonObject
        {
            ["name"] = "Many", ["baseUrl"] = "http://faux", ["api"] = FauxApi.ApiId, ["apiKey"] = "faux-key",
            ["models"] = new JsonArray([.. Enumerable.Range(1, 300).Select(i => new JsonObject { ["id"] = $"m{i}", ["name"] = $"Model number {i}", ["contextWindow"] = 1000, ["maxTokens"] = 100, ["input"] = new JsonArray("text") })]),
        }));
        await p.ConnectAsync();
        p.Tap("Choose a model");
        await p.ShotAsync("search");
        Assert.InRange(p.Window.GetVisualDescendants().OfType<Button>().Count(b => b.DataContext is SheetRow), 3, 60);
        p.Find<TextBox>("Search").Text = "many 299";
        p.Tap("Model number 299");
        Assert.Equal("Model number 299", p.Phone.Home.ModelName);
    });

    [Fact]
    public Task A_message_reaches_the_computer_when_the_phone_leaves_at_once() => TestApp.Run(async () =>
    {
        await using var p = new Pair();
        await p.ConnectAsync();
        p.Model.Reply("One.");
        p.Model.Reply("Two.");
        p.Write("First");
        p.Tap("Back");
        p.Write("Second");
        p.Tap("Back");
        // Two conversations, although the first one was still opening when the second one began.
        await p.Until(() => p.Phone.Home.Recent.Select(r => r.Title).Order().SequenceEqual(["First", "Second"]), "both conversations");
        // Offline, the text stays in the box.
        await p.Desk.Phones.SetAsync(false);
        await p.Until(() => p.Phone.ShowOffline, "the phone to notice");
        p.Write("Third");
        Assert.Equal((Page.Home, "Third"), (p.Phone.Page, p.Phone.Home.Draft));
    });

    [Theory, InlineData(false), InlineData(true)]
    public Task Archived_conversations_are_found_and_go_on(bool dark) => TestApp.Run(async () =>
    {
        var name = dark ? "dark" : "light";
        await using var p = new Pair(dark);
        await p.ConnectAsync();
        Assert.Contains("Nothing here yet.", p.Texts());
        Assert.DoesNotContain("Archived", p.Texts());
        foreach (var title in (string[])["Compare three standing desks", "Plan the week"])
        {
            p.Model.Reply("Noted.");
            p.Write(title);
            await p.Until(() => p.Open is { IsWorking: false } && p.Open.Items.Count == 2, "the answer");
            p.Tap("Back");
            await p.Until(() => p.Desk.Conversations.All.Any(r => r.Title == title && r.Saved is not null), "the saved conversation");
        }
        p.Model.Reply("Fixed.");
        await p.Desk.NewSessionAsync(p.Cwd);
        await p.Until(() => p.Desk.Session is { IsOpening: false }, "the session in a folder");
        p.Desk.Session!.SendFromPhone("Fix the footer links", MessageDelivery.Steer);
        await p.Until(() => p.Desk.Folders.Any(f => f.All.Any(r => r.Title == "Fix the footer links" && r.Saved is not null && !r.IsRunning)), "the saved session");
        foreach (var row in p.Desk.AllRows.ToList()) await p.Desk.CompleteCommand.ExecuteAsync(row);

        await p.Until(() => p.Phone.Home is { HasRecent: false, ArchivedCount: 3 }, "everything to be archived");
        Assert.Contains("Nothing recent. What you completed is in Archived.", p.Texts());
        await p.ShotAsync($"all-archived-{name}");
        p.Tap("See all");
        await p.ShotAsync($"all-archived-everything-{name}");
        p.Tap("Archived");
        Assert.Equal(Page.Archived, p.Phone.Page);
        Assert.Equal(["shop", "Conversation", "Conversation"], p.Phone.Home.Archived.Select(r => r.Place).OrderByDescending(x => x));
        await p.ShotAsync($"archive-{name}");

        // Reading leaves it in the archive.
        p.Tap("Plan the week");
        await p.Until(() => p.Open.Items.Count == 2, "the archived conversation");
        p.Tap("Back");
        Assert.Equal((Page.Archived, 3), (p.Phone.Page, p.Phone.Home.ArchivedCount));
        p.Tap("Back");
        Assert.Equal(Page.All, p.Phone.Page);
        p.Tap("Back");

        // A new message brings it back.
        p.Tap("Archived");
        p.Tap("Plan the week");
        await p.Until(() => p.Open.Items.Count == 2, "the archived conversation again");
        p.Model.Reply("Moved.");
        p.Write("Move it to Monday");
        await p.Until(() => p.Phone.Home.ArchivedCount == 2 && p.Phone.Home.Recent.Select(r => r.Title).SequenceEqual(["Plan the week"]), "it to come back");
        p.Tap("Back");
        p.Tap("Back");
        Assert.Equal(Page.Home, p.Phone.Page);
    });

    [Fact]
    public Task A_long_archive_scrolls_to_its_end() => TestApp.Run(async () =>
    {
        await using var p = new Pair();
        await p.ConnectAsync();
        static Row Old(int i, bool asks = false) => new($"a{i}", RowKind.Session, $"Old session {i}", "3 d", false, asks, false, 0, 1000 - i, "shop");
        var none = new RowGroup(null, "Conversations", []);
        p.Phone.Home.Show(new([], none, [new("a", "shop", [])], true, Archived: new(null, "Archived", [.. Enumerable.Range(1, 200).Select(i => Old(i))], 40)));
        Assert.Equal(240, p.Phone.Home.ArchivedCount);
        p.Tap("Archived");
        var rows = p.Find<ScrollViewer>("Rows");
        Assert.InRange(p.Window.GetVisualDescendants().OfType<RowView>().Count(r => r.IsEffectivelyVisible), 3, 60);
        p.Swipe(new(200, 600), new(200, 200));
        await p.Until(() => { AvaloniaHeadlessPlatform.ForceRenderTimerTick(); return rows.Offset.Y > 200; }, "the finger to scroll");
        await p.Until(() => { AvaloniaHeadlessPlatform.ForceRenderTimerTick(); rows.ScrollToEnd(); return p.Texts().Contains("Old session 200") && rows.Offset.Y >= rows.Extent.Height - rows.Viewport.Height - 1; }, "the end");
        Assert.Contains("40 older ones are on the computer.", p.Texts());
        await p.ShotAsync("archive-end");

        // One that asks shows on the first page too, although it is still archived.
        p.Phone.Home.Show(new([], none, [], true, Archived: new(null, "Archived", [Old(1), Old(2, true)])));
        Assert.Equal(["Old session 2"], p.Phone.Home.Recent.Select(r => r.Title));
    });

    [Theory, InlineData(false), InlineData(true)]
    public Task What_needs_the_user_comes_first(bool dark) => TestApp.Run(async () =>
    {
        await using var p = new Pair(dark);
        await p.ConnectAsync();
        static Row Talk(string title, string when, long at, RowKind kind = RowKind.Session, bool works = false, bool asks = false, bool isNew = false) => new(title, kind, title, when, works, asks, isNew, 0, at);
        // The computer sends its next overview only when something changes there.
        p.Phone.Home.Show(new([new("p", RowKind.Project, "Checkout rewrite", "", false, false, false, 2), new("q", RowKind.Project, "Website", "", false, false, false, 0)],
            new(null, "Conversations", [Talk("Compare three standing desks", "2 h", 700, RowKind.Conversation), Talk("New conversation", "", 0, RowKind.Conversation)]),
            [new("a", "shop", [Talk("Round receipts per line", "now", 900, works: true), Talk("Speed up the product search", "5 h", 500, isNew: true), Talk("Move the logs", "1 d", 300)]),
             new("b", "website", [Talk("Update the price page", "3 h", 600), Talk("Fix the footer links", "2 d", 200)])], true));
        Assert.Equal(["Checkout rewrite", "Round receipts per line", "Speed up the product search", "Compare three standing desks", "Update the price page"], p.Phone.Home.Recent.Select(r => r.Title));
        await p.ShotAsync($"recent-{(dark ? "dark" : "light")}");
        p.Tap("See all");
        await p.ShotAsync($"everything-{(dark ? "dark" : "light")}");
    });
}
