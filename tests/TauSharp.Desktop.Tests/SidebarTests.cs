using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;
using TauSharp.Projects;
using ThreadState = TauSharp.Projects.ThreadState;

namespace TauSharp.Desktop.Tests;

public sealed class SidebarTests
{
    private static async Task<Button> RowAsync(Desk d, SidebarRow row)
    {
        Button? Find() => d.Window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.DataContext == row && b.Classes.Contains("row") && b.IsEffectivelyVisible && b.Bounds.Height > 0);
        await d.Until(() => Find() is not null, $"the row {row.Label}");
        return Find()!;
    }

    private static Point Center(Desk d, Control c) => c.TranslatePoint(new(40, c.Bounds.Height / 2), d.Window)!.Value;

    /// <summary>Saved conversations, the last title being the latest.</summary>
    private static async Task ConversationsAsync(Desk d, params string[] titles)
    {
        foreach (var title in titles)
        {
            d.Model.Reply("Noted.");
            await d.Main.NewConversationCommand.ExecuteAsync(null);
            d.Send(title);
            await d.Until(() => d.Session.Items.OfType<TextItem>().Any(), "the answer");
            await d.Idle();
            await d.Until(() => d.Main.Conversations.All.Any(r => r.Title == title && r.Saved is not null), "the saved conversation");
        }
    }

    private static string[] Titles(Desk d) => [.. d.Main.Conversations.Rows.Select(r => r.Title)];
    private static string[] Names(Desk d) => [.. d.Main.Projects.Select(r => r.Name)];

    private static async Task DragAsync(Desk d, SidebarRow row, SidebarRow target, double offset, string? shot = null, bool cancel = false)
    {
        var (from, to) = (Center(d, await RowAsync(d, row)), Center(d, await RowAsync(d, target)) + new Point(0, offset));
        d.Window.MouseDown(from, MouseButton.Left);
        d.Window.MouseMove(from + new Point(0, 3));
        d.Window.MouseMove(from + new Point(0, Math.Sign(to.Y - from.Y) * 10));
        d.Window.MouseMove(to);
        if (shot is not null) await d.ShotAsync(shot);
        if (cancel) d.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        d.Window.MouseUp(to, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    [Theory, InlineData(AppTheme.Light), InlineData(AppTheme.Dark)]
    public Task Rows_are_dragged_into_an_order_that_stays(AppTheme theme) => TestApp.Run(async () =>
    {
        await using var d = new Desk(theme: theme, prepare: d => { foreach (var n in new[] { "Alpha", "Beta", "Gamma" }) d.Harness.Projects.Create(n, null, [d.Cwd]); });
        await ConversationsAsync(d, "One", "Two", "Three");
        Assert.Equal(["Three", "Two", "One"], Titles(d));
        var shown = d.Main.Session;

        await DragAsync(d, d.Main.Projects[2], d.Main.Projects[0], -8, $"sidebar-drag-{theme}");
        Assert.Equal(["Gamma", "Alpha", "Beta"], Names(d));
        await DragAsync(d, d.Main.Conversations.Rows[0], d.Main.Conversations.Rows[2], 8);
        Assert.Equal(["Two", "One", "Three"], Titles(d));
        // Dragging opens nothing, and rows stay in their own list.
        Assert.Same(shown, d.Main.Session);
        await DragAsync(d, d.Main.Conversations.Rows[0], d.Main.Projects[0], 0);
        Assert.Equal(["Two", "One", "Three"], Titles(d));
        await DragAsync(d, d.Main.Projects[2], d.Main.Projects[0], -8, cancel: true);
        Assert.Equal(["Gamma", "Alpha", "Beta"], Names(d));

        // New ones come first, and the order survives a restart.
        await ConversationsAsync(d, "Four");
        Assert.Equal(["Four", "Two", "One", "Three"], Titles(d));
        await using var again = new MainViewModel(d.Harness, DesktopState.Load(d.Harness.AgentDir));
        await again.LoadAsync();
        Assert.Equal(["Four", "Two", "One", "Three"], again.Conversations.Rows.Select(r => r.Title));
        Assert.Equal(["Gamma", "Alpha", "Beta"], again.Projects.Select(r => r.Name));

        Assert.True(d.Main.HasOwnOrder(d.Main.Conversations.Rows[0]));
        d.Main.SortByLatest(d.Main.Conversations.Rows[0]);
        Assert.Equal(["Four", "Three", "Two", "One"], Titles(d));

        // A click still opens.
        var click = Center(d, await RowAsync(d, d.Main.Conversations.Rows[3]));
        d.Window.MouseDown(click, MouseButton.Left);
        d.Window.MouseUp(click, MouseButton.Left);
        await d.Until(() => d.Main.Session?.Title == "One", "the clicked conversation");
    });

    [Fact]
    public Task The_keyboard_moves_renames_and_deletes() => TestApp.Run(async () =>
    {
        await using var d = new Desk(prepare: d => { foreach (var n in new[] { "Alpha", "Beta" }) d.Harness.Projects.Create(n, null, [d.Cwd]); });
        await ConversationsAsync(d, "One", "Two");
        bool Focused(SidebarRow r) => (d.Window.FocusManager?.GetFocusedElement() as Button)?.DataContext == r;

        var alpha = d.Main.Projects[0];
        (await RowAsync(d, alpha)).Focus();
        d.Window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.Alt);
        Assert.Equal(["Beta", "Alpha"], Names(d));
        await d.Until(() => Focused(alpha), "the moved row to keep the keyboard");
        d.Window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.Alt); // It is last already.
        d.Window.KeyPressQwerty(PhysicalKey.ArrowUp, RawInputModifiers.Alt);
        Assert.Equal(["Alpha", "Beta"], Names(d));

        async Task Type(string text)
        {
            await d.Until(() => d.Window.FocusManager?.GetFocusedElement() is TextBox { DataContext: SidebarRow }, "the name to be edited");
            d.Window.KeyTextInput(text);
        }
        await d.Until(() => Focused(alpha), "the row");
        d.Window.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
        await Type("Payments");
        await d.ShotAsync("sidebar-rename");
        d.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Assert.Equal("Payments", d.Harness.Projects.Find("alpha")!.Project.Name);
        await d.Until(() => Focused(alpha), "the renamed row to keep the keyboard");
        // A name that is taken is refused with a reason.
        d.Window.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
        await Type("beta");
        d.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Assert.Contains("already exists", d.Main.Problem);
        Assert.Equal(["Payments", "Beta"], Names(d));

        var two = d.Main.Conversations.Rows[0];
        (await RowAsync(d, two)).Focus();
        d.Window.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
        await Type("Nothing");
        d.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await d.Until(() => Focused(two), "the row");
        Assert.Equal("Two", two.Title);
        d.Window.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
        await Type("Release plan");
        d.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await d.Until(() => d.Harness.Conversations.List().Any(c => c.Title == "Release plan"), "others to see the new title");
        await d.Until(() => d.Main.Conversations.Rows.Any(r => r.Title == "Release plan") && d.Session.Title == "Release plan", "the new title");

        // Enter right after Delete must not delete.
        await d.Until(() => Focused(two), "the row");
        d.Window.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
        d.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Assert.Equal(2, d.Main.Conversations.Rows.Count);
    });

    [Fact]
    public Task The_menu_renames_closed_and_new_conversations() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        await ConversationsAsync(d, "One");
        await d.Main.NewConversationCommand.ExecuteAsync(null);
        await d.Until(() => d.Main.Conversations.Rows.Count == 2 && !d.Session.IsOpening, "the new conversation");
        var (fresh, one) = (d.Main.Conversations.Rows[0], d.Main.Conversations.Rows[1]);
        Assert.False(d.Main.CanMove(fresh));
        d.Main.RenameCommand.Execute(fresh);
        await d.Main.FinishRenameAsync(fresh, "Ideas");
        Assert.Equal("Ideas", d.Session.Title);

        var row = await RowAsync(d, one);
        d.Window.MouseMove(Center(d, row));
        var more = row.GetVisualParent()!.GetVisualChildren().OfType<Button>().Single(b => b.Classes.Contains("more"));
        var at = more.TranslatePoint(new(14, 14), d.Window)!.Value;
        d.Window.MouseDown(at, MouseButton.Left);
        d.Window.MouseUp(at, MouseButton.Left);
        IEnumerable<MenuItem> Items() => d.Window.GetVisualDescendants().OfType<MenuItem>();
        await d.Until(() => Items().Any(), "the menu");
        await d.ShotAsync("sidebar-menu");
        Assert.Equal(["Complete", "Rename", "Move up", "Move down", "Close", "Export…", "Delete"], Items().Select(i => (string)i.Header!));
        var rename = Items().Single(i => (string)i.Header! == "Rename");
        rename.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        await d.Until(() => d.Window.FocusManager?.GetFocusedElement() is TextBox { DataContext: SessionRow r } && r == one, "the name to be edited");
    });

    [Fact]
    public Task Deleting_a_project_says_what_goes_and_keeps_the_folder() => TestApp.Run(async () =>
    {
        await using var d = new Desk(prepare: d =>
        {
            var p = d.Harness.Projects.Create("Payments", null, [d.Cwd]);
            p.CreateThread(id => new() { Id = id, Title = "Migrate refunds", Task = "Migrate refunds", Directory = d.Cwd, State = ThreadState.Idle });
            d.Harness.Projects.Create("Docs", null, [d.Cwd]);
        });
        File.WriteAllText(Path.Combine(d.Cwd, "keep.txt"), "mine");
        var row = d.Main.Projects.Single(p => p.Name == "Payments");
        await d.Main.OpenProjectCommand.ExecuteAsync(row);
        d.Model.Reply("What should happen first?");
        d.Send("Plan the migration");
        await d.Until(() => d.Session.Items.OfType<TextItem>().Any(), "the answer");
        await d.Idle();
        await d.Main.FinishRenameAsync(row, "ignored while no name is edited");
        d.Main.RenameCommand.Execute(row);
        await d.Main.FinishRenameAsync(row, "Checkout");
        Assert.Equal("Checkout", d.Session.Title);
        var file = d.Main.State.Coordinators[row.Id];
        Assert.True(File.Exists(file));

        _ = d.Main.DeleteCommand.ExecuteAsync(row);
        var no = await d.FindAsync<Button>("ConfirmNo");
        await d.Until(() => no.IsEffectivelyVisible, "the confirmation");
        await d.ShotAsync("sidebar-delete");
        var text = (await d.FindAsync<TextBlock>("ConfirmText")).Text!;
        Assert.StartsWith("Its conversation, 1 thread, rules and memory are deleted", text);
        Assert.Contains(d.Cwd, text);
        no.Command!.Execute(null);
        await d.Until(() => !d.Main.DeleteCommand.IsRunning, "nothing to happen");
        Assert.Equal(2, d.Main.Projects.Count);

        d.Main.Confirm = (_, _) => Task.FromResult(true);
        await d.Main.DeleteCommand.ExecuteAsync(row);
        Assert.Null(d.Main.Problem);
        Assert.Null(d.Main.Session);
        Assert.Equal(["Docs"], Names(d));
        Assert.Equal(["Docs"], d.Harness.Projects.List().Select(p => p.Project.Name));
        Assert.False(File.Exists(file));
        Assert.Empty(d.Main.AllRows); // The coordinator's conversation does not turn up as a session.
        Assert.True(File.Exists(Path.Combine(d.Cwd, "keep.txt")));
    });
}
