using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;

namespace TauSharp.Desktop.Tests;

public sealed class ArchiveTests
{
    /// <summary>Saved conversations, the last title being the latest.</summary>
    private static async Task ConversationsAsync(Desk d, params string[] titles)
    {
        foreach (var title in titles)
        {
            d.Model.Reply("Noted.");
            await d.Main.NewConversationCommand.ExecuteAsync(null);
            await SayAsync(d, title);
            await d.Until(() => d.Main.Conversations.All.Any(r => r.Title == title && r.Saved is not null), "the saved conversation");
        }
    }

    private static async Task SayAsync(Desk d, string text)
    {
        var before = d.Session.Items.OfType<TextItem>().Count();
        d.Send(text);
        await d.Until(() => d.Session.Items.OfType<TextItem>().Count() > before, "the answer");
        await d.Idle();
    }

    private static string[] Listed(Desk d) => [.. d.Main.Conversations.Rows.Select(r => r.Title)];
    private static string[] Archived(Desk d) => [.. d.Main.Archived.Rows.Select(r => r.Title)];
    private static SessionRow Row(Desk d, string title) => d.Main.AllRows.Single(r => r.Title == title);

    private static async Task<Button> ButtonAsync(Desk d, SidebarRow row, string kind)
    {
        Button? Find() => d.Window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.DataContext == row && b.Classes.Contains(kind) && b.IsEffectivelyVisible && b.Bounds.Height > 0);
        await d.Until(() => Find() is not null, $"the button {kind} of {row.Label}");
        return Find()!;
    }

    private static void Click(Desk d, Control c)
    {
        var at = c.TranslatePoint(new(c.Bounds.Width / 2, c.Bounds.Height / 2), d.Window)!.Value;
        d.Window.MouseMove(at);
        d.Window.MouseDown(at, MouseButton.Left);
        d.Window.MouseUp(at, MouseButton.Left);
    }

    private static void CtrlE(Desk d) => d.Window.KeyPressQwerty(PhysicalKey.E, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);

    [Theory, InlineData(AppTheme.Light), InlineData(AppTheme.Dark)]
    public Task One_click_archives_and_one_brings_it_back(AppTheme theme) => TestApp.Run(async () =>
    {
        await using var d = new Desk(theme: theme);
        await ConversationsAsync(d, "One", "Two with a title that is much too long for the sidebar", "Three");
        var (two, shown) = (d.Main.Conversations.Rows[1], d.Main.Session);
        var toggle = await d.FindAsync<Button>("ArchiveToggle");
        Assert.False(toggle.IsEffectivelyVisible);

        d.Window.MouseMove((await ButtonAsync(d, two, "row")).TranslatePoint(new(20, 10), d.Window)!.Value);
        await d.ShotAsync($"archive-hover-{theme}");
        Click(d, await ButtonAsync(d, two, "done"));
        await d.Until(() => d.Main.Completed is not null && !two.IsOpen, "the conversation to be archived");
        Assert.Equal(["Three", "One"], Listed(d));
        Assert.Same(shown, d.Main.Session); // What the user works on stays in front.
        await d.Until(() => toggle.IsEffectivelyVisible, "the section");
        Assert.False(d.Main.IsArchiveOpen);
        Click(d, toggle);
        Assert.True(d.Main.IsArchiveOpen);
        await ButtonAsync(d, two, "row");
        await d.ShotAsync($"archive-open-{theme}");

        // It survives a restart, and another name does not bring it back.
        d.Main.RenameCommand.Execute(two);
        await d.Main.FinishRenameAsync(two, "Second");
        Assert.Equal(["Second"], Archived(d));
        await using (var again = new MainViewModel(d.Harness, DesktopState.Load(d.Harness.AgentDir)))
        {
            await again.LoadAsync();
            Assert.Equal(["Second"], again.Archived.Rows.Select(r => r.Title));
            Assert.Equal(["Three", "One"], again.Conversations.Rows.Select(r => r.Title));
        }
    });

    [Fact]
    public Task Undo_and_the_button_on_the_row_restore() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        await ConversationsAsync(d, "One", "Two");
        var two = d.Main.Conversations.Rows[0];
        Click(d, await d.FindAsync<Button>("CompleteConversation"));
        await d.Until(() => d.Main.Completed is not null, "the way back");
        Assert.Null(d.Main.Session);
        var undo = await d.FindAsync<Button>("UndoComplete");
        await d.Until(() => undo.IsEffectivelyVisible && undo.Bounds.Width > 0, "the button");
        await d.ShotAsync("archive-undo");
        Click(d, undo);
        await d.Until(() => d.Main.Session?.Title == "Two" && !d.Session.IsOpening, "the conversation to be in front again");
        Assert.Equal(["Two", "One"], Listed(d));
        Assert.True(d.Main is { Completed: null, Archived.Count: 0 });

        await d.Main.CompleteCommand.ExecuteAsync(two);
        d.Main.IsArchiveOpen = true;
        Assert.False(d.Main.CanMove(two));
        Click(d, await ButtonAsync(d, two, "done"));
        await d.Until(() => d.Main.Archived.Count == 0, "the conversation to return");
        Assert.Equal(["Two", "One"], Listed(d));
        Assert.Null(d.Main.Completed);
    });

    [Fact]
    public Task The_keyboard_completes_one_after_another() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        await ConversationsAsync(d, "One", "Two", "Three");
        bool Focused(SidebarRow r) => (d.Window.FocusManager?.GetFocusedElement() as Button)?.DataContext == r;
        var (one, two, three) = (Row(d, "One"), Row(d, "Two"), Row(d, "Three"));

        (await ButtonAsync(d, two, "row")).Focus();
        CtrlE(d);
        await d.Until(() => Focused(one), "the next row to have the keyboard");
        Assert.Equal("Three", d.Session.Title);
        CtrlE(d);
        await d.Until(() => Focused(three), "the row that is left to have the keyboard");
        CtrlE(d);
        await d.Until(() => d.Window.FocusManager?.GetFocusedElement() is Button { Name: "ArchiveToggle" }, "the section to have the keyboard");
        Assert.Empty(Listed(d));
        d.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Assert.Equal(["Three", "One", "Two"], Archived(d));

        // Search still finds them. In an open one, the same key moves it back.
        d.Main.OpenPalette();
        d.Main.PaletteQuery = "Two";
        Assert.Equal("Archived", d.Main.PaletteItems[0].Detail);
        var opening = d.Main.RunPalette(null);
        Assert.True(d.Session.IsArchived); // At once, before the sidebar has read the saved sessions again.
        await opening;
        await d.Idle();
        await d.Until(() => d.Window.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "RestoreConversation" && b.IsEffectivelyVisible), "the way back above the conversation");
        d.Window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "Input").Focus();
        CtrlE(d);
        await d.Until(() => Listed(d) is ["Two"], "the conversation to return");
        Assert.False(d.Session.IsArchived);
    });

    [Fact]
    public Task A_new_message_brings_it_back() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        await ConversationsAsync(d, "One", "Two");
        var one = Row(d, "One");
        await d.Main.CompleteCommand.ExecuteAsync(one);
        await d.Main.OpenCommand.ExecuteAsync(one);
        await d.Idle();
        Assert.Equal(["One"], Archived(d)); // Reading it changes nothing.
        d.Model.Reply("Sure.");
        await SayAsync(d, "One more thing");
        await d.Until(() => d.Main.Archived.Count == 0, "the conversation to return");
        Assert.Equal(["One", "Two"], Listed(d));

        // Completed again, it goes back to the archive.
        d.Session.Draft = "/complete";
        await d.Session.SendCommand.ExecuteAsync(null);
        await d.Until(() => Archived(d) is ["One"] && !one.IsOpen, "the conversation to be archived again");

        d.Main.Confirm = (_, _) => Task.FromResult(true);
        await d.Main.DeleteCommand.ExecuteAsync(one);
        Assert.Equal(0, d.Main.Archived.Count);
        Assert.Empty(d.Main.State.Archived);
    });

    [Fact]
    public Task It_asks_before_something_is_lost() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        await ConversationsAsync(d, "One");
        var one = Row(d, "One");
        var (asked, answer) = ("", false);
        d.Main.Confirm = (_, text) => { asked = text; return Task.FromResult(answer); };
        d.Session.Draft = "half a thought";
        await d.Main.CompleteCommand.ExecuteAsync(one);
        Assert.Contains("not sent", asked);
        Assert.Equal("half a thought", d.Session.Draft);
        Assert.Equal(["One"], Listed(d));
        answer = true;
        await d.Main.CompleteCommand.ExecuteAsync(one);
        Assert.Equal(["One"], Archived(d));

        // An empty conversation has nothing to keep.
        await d.Main.NewConversationCommand.ExecuteAsync(null);
        await d.Until(() => d.Main.Conversations.Rows.Count == 1 && !d.Session.IsOpening, "the new conversation");
        _ = d.Main.LoadAsync(); // The list is just being read.
        await d.Main.CompleteCommand.ExecuteAsync(d.Main.Conversations.Rows[0]);
        Assert.Empty(Listed(d));
        Assert.Equal(1, d.Main.Archived.Count);
    });

    [Fact]
    public Task Completing_stops_an_agent_that_still_works() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        await ConversationsAsync(d, "One");
        var one = Row(d, "One");
        d.Model.DeltaDelay = TimeSpan.FromMilliseconds(50);
        d.Model.Reply(string.Join(' ', Enumerable.Repeat("word", 2000)));
        d.Send("Write a lot");
        await d.Until(() => d.Session.Items.OfType<TextItem>().Count() == 2, "the agent to write");
        var asked = "";
        d.Main.Confirm = (_, text) => { asked = text; return Task.FromResult(true); };
        await d.Main.CompleteCommand.ExecuteAsync(one);
        Assert.Contains("still working", asked);
        // What it wrote last does not count as going on.
        await d.Main.LoadAsync();
        Assert.Equal(["One"], Archived(d));
        Assert.True(one is { IsRunning: false, IsOpen: false });
    });

    [Fact]
    public Task A_message_from_elsewhere_brings_it_back() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        await ConversationsAsync(d, "One");
        await d.Main.CompleteCommand.ExecuteAsync(Row(d, "One"));
        d.Model.Reply("Then I can plan the release.");
        d.Harness.Conversations.Send(Assert.Single(d.Harness.Conversations.List()).Id, new("docs", "Docs", "The guide is done.", 1, DateTimeOffset.UtcNow));
        await d.Until(() => d.Main.Conversations.All is [{ IsUnread: true, IsRunning: false }], "the conversation to return with an answer");
        Assert.Equal(0, d.Main.Archived.Count);
    });
}
