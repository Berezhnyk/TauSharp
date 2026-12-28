using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TauSharp.Mobile.ViewModels;
using TauSharp.Mobile.Views;
using TauSharp.Remote;
using Page = TauSharp.Mobile.ViewModels.Page;

namespace TauSharp.Mobile.Tests;

/// <summary>The computer that exists only in the app. It has to show everything that the app does, because Apple checks the app with it.</summary>
public sealed class DemoTests
{
    private sealed class Platform : IPhonePlatform
    {
        public string? Secret { get; set; }
        public List<string> Shown { get; } = [];
        public string Name => "Test phone";
        public string? Load() => Secret;
        public void Save(string? secret) => Secret = secret;
        public string FileFolder { get; } = Path.Combine(Path.GetTempPath(), "tausharp-demo-" + Guid.NewGuid().ToString("N"));
        public void Show(string path) => Shown.Add(path);
    }

    private static async Task Until(Func<bool> done, string what)
    {
        for (var i = 0; !done(); i++) { Assert.True(i < 600, $"Timed out waiting for {what}"); Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
    }

    private static async Task<(AppViewModel App, Platform Platform)> StartAsync()
    {
        var platform = new Platform();
        var app = new AppViewModel(platform);
        app.StartDemoCommand.Execute(null);
        await Until(() => !app.Home.IsLoading, "the demo");
        return (app, platform);
    }

    private static async Task OpenAsync(AppViewModel app, string title)
    {
        app.Home.Sections.SelectMany(s => s.Rows).Concat(app.Home.Archived).Single(r => r.Title == title).Open.Execute(null);
        await Until(() => app.Conversation.Items.Count > 0, title);
    }

    [Fact]
    public Task Everything_can_be_tried_and_nothing_is_kept() => TestApp.Run(async () =>
    {
        var (app, platform) = await StartAsync();
        Assert.True(app is { Page: Page.Home, IsOnline: true, IsDemo: true, ComputerName: Demo.Name });
        Assert.True(app.Home is { HasArchived: true, HidesArchive: false, NeedsProvider: false, ModelName: "Large", EffortName: "Medium" });
        // iOS sends the app to the background, and it comes back.
        app.Pause();
        app.Resume();
        Assert.True(app is { IsOnline: true, ShowOffline: false });

        await OpenAsync(app, "Add a dark mode");
        await Until(() => app.Conversation.Question is not null, "the question");
        app.Conversation.Question!.Choices[0].Pick.Execute(null);
        await Until(() => app.Conversation is { Question: null, IsWorking: false } && app.Conversation.Items.OfType<TextItem>().Last().Text.StartsWith("Done."), "the agent to go on");
        var edit = app.Conversation.Items.OfType<StepItem>().Single(s => s.HasChanges);
        edit.ToggleCommand.Execute(null);
        await Until(() => edit.Patch is not null, "the changes");
        app.GoBack();

        await OpenAsync(app, "How are orders going?");
        var cards = app.Conversation.Items.OfType<FilesItem>().Single().Cards;
        await Until(() => cards[0].HasThumbnail, "the small picture");
        cards[0].OpenCommand.Execute(null);
        await Until(() => platform.Shown.Count == 1, "the picture");
        cards[1].OpenCommand.Execute(null);
        await Until(() => app.Page == Page.File, "the report");
        app.GoBack();
        app.GoBack();

        await OpenAsync(app, "Names for the garden app");
        app.Conversation.Draft = "Another one";
        app.Conversation.SendCommand.Execute(null);
        await Until(() => app.Home.Archived.Count == 0, "the conversation to leave the archive");
        app.GoBack();

        app.Home.Sections.Single(s => s.Title == "Projects").Rows.Single().Open.Execute(null);
        await Until(() => app.Conversation.WaitingThreads == 1, "the project");
        app.ShowThread(1);
        await Until(() => app.Conversation.Thread!.Choices.Count == 3, "the thread");
        app.Conversation.Thread!.Choices[1].Pick.Execute(null);
        await Until(() => app.Conversation is { WaitingThreads: 0, Thread: { Question: null, State: "Working" } }, "the answer");
        app.GoBack(); app.GoBack(); app.GoBack();
        Assert.Equal(Page.Home, app.Page);

        Assert.Null(platform.Secret);
        app.ForgetCommand.Execute(null);
        Assert.True(app is { Page: Page.Connect, IsDemo: false, IsOnline: false });
        Assert.Null(new AppViewModel(platform).Computer);
    });

    [Fact]
    public Task Messages_wait_stop_and_say_that_nobody_reads_them() => TestApp.Run(async () =>
    {
        var (app, _) = await StartAsync();
        app.Home.Draft = "Build me a shop";
        app.Home.SendCommand.Execute(null);
        await Until(() => app.Conversation is { IsWorking: true, First: null }, "the new conversation");
        app.Conversation.Draft = "And a garden";
        app.Conversation.SendCommand.Execute(null);
        await Until(() => app.Conversation.HasQueue, "the message to wait");
        app.Conversation.StopCommand.Execute(null);
        await Until(() => app.Conversation is { IsWorking: false, HasQueue: false, Draft: "And a garden" }, "the agent to stop");
        app.Conversation.SendCommand.Execute(null);
        await Until(() => app.Conversation is { IsWorking: false } c && c.Items.OfType<TextItem>().LastOrDefault()?.Text.EndsWith("three steps there.") == true, "the answer");
        Assert.StartsWith("This is the demo, so no agent reads your message.", app.Conversation.Items.OfType<TextItem>().Last().Text);
        app.GoBack();
        Assert.Contains(app.Home.Recent, r => r.Title == "Build me a shop");
    });

    [Fact]
    public Task A_real_computer_takes_the_place_of_the_demo() => TestApp.Run(async () =>
    {
        await using var p = new Pair();
        p.Tap("Try the demo without a computer");
        await p.Until(() => p.Phone.Home.HasRecent, "the demo");
        p.Phone.OpenLink("tausharp://nothing");
        Assert.Equal(Page.Home, p.Phone.Page);
        await p.ConnectAsync();
        Assert.True(p.Phone is { IsDemo: false, Computer: not null });
        await p.Until(() => p.Phone.Home.Archived.Count == 0 && !p.Texts().Contains("Relaunch the shop"), "the made-up conversations to go");
        Assert.NotNull(p.Saved);
    });

    /// <summary>With TAUSHARP_SHOTS, this makes the pictures for the App Store and Google Play in the sizes that they want. Without, it checks that each page draws.</summary>
    [Theory, InlineData("iphone", 440, 956, 3, 62, 34), InlineData("ipad", 1032, 1376, 2, 32, 20), InlineData("android", 360, 720, 3, 32, 20)]
    public Task Pictures_for_the_stores(string device, int width, int height, int scale, int top, int bottom) => TestApp.Run(async () =>
    {
        Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
        var (app, _) = await StartAsync();
        // The system keeps these edges for the clock and the home bar.
        var frame = new Border { Padding = new(0, top, 0, bottom), Child = new MainView { DataContext = app } };
        var window = new Window { Width = width, Height = height, Content = frame };
        frame[!Border.BackgroundProperty] = window.GetResourceObservable("Canvas").ToBinding();
        window.Show();
        window.SetRenderScaling(scale);
        var folder = Environment.GetEnvironmentVariable("TAUSHARP_SHOTS");
        async Task Shot(string name)
        {
            for (var i = 0; i < (folder is { Length: > 0 } ? 12 : 1); i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); await Task.Delay(25); }
            var picture = window.CaptureRenderedFrame()!;
            Assert.Equal(new PixelSize(width * scale, height * scale), picture.PixelSize);
            if (folder is not { Length: > 0 }) return;
            Directory.CreateDirectory(folder);
            picture.Save(Path.Combine(folder, $"store-{device}-{name}.png"), PngBitmapEncoderOptions.Default);
        }

        await Shot("1-home");
        await OpenAsync(app, "Fix the total in the cart");
        await Shot("2-session");
        app.GoBack();
        await OpenAsync(app, "Add a dark mode");
        await Until(() => app.Conversation.Question is not null, "the question");
        await Shot("3-question");
        app.GoBack();
        await OpenAsync(app, "How are orders going?");
        await Until(() => app.Conversation.Items.OfType<FilesItem>().Single().Cards[0].HasThumbnail, "the chart");
        await Shot("4-files");
        app.GoBack();
        await OpenAsync(app, "Relaunch the shop");
        app.ShowThreadsCommand.Execute(null);
        await Shot("5-threads");
        app.ShowThread(1);
        await Until(() => app.Conversation.Thread!.Choices.Count == 3, "the thread");
        await Shot("6-thread");
        app.GoBack(); app.GoBack(); app.GoBack();
        app.ShowComputerCommand.Execute(null);
        await Shot("x-demo");
        app.ForgetCommand.Execute(null);
        await Shot("x-connect");
        window.Hide();
    });
}
