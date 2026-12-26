using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using TauSharp.Ai;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;

namespace TauSharp.Desktop.Tests;

public sealed class NoiseFreeTests
{
    private static ToolCall Bash(string id, string command) => new() { Id = id, Name = "bash", Arguments = new JsonObject { ["command"] = command } };
    private static string Kinds(IEnumerable<TranscriptItem> items) => string.Join(' ', items.Where(i => i is not NoticeItem).Select(i => i.GetType().Name.Replace("Item", "")));
    private static List<Button> Rows(Desk d) => [.. d.Window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("work") && b.IsEffectivelyVisible)];

    [Fact]
    public Task Steps_are_counted_in_one_line_and_More_shows_them() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        d.Model.Reply((_, _) => FauxApi.Message(new ThinkingContent { Thinking = "Look first." }, new TextContent("I'll look."), Bash("c1", "echo one"), Bash("c2", "exit 3")))
            .Reply((_, _) => FauxApi.Message(new TextContent("Now I wait."), Bash("c3", "while [ ! -f go ]; do sleep 0.1; done")))
            .Reply("Done.").Reply("Nothing to do.");
        await d.Main.NewSessionAsync(d.Cwd);
        d.Send("Check it");
        var s = d.Session;
        await d.Until(() => s.Work is { Steps.Count: 4 } && s.Doing == "Calling tools" && s.Items.OfType<ToolItem>().Count(t => t.IsRunning) == 1, "the last command");

        // While it works, only the line at the end tells about it.
        Assert.Equal("User Work Text Text", Kinds(s.Shown));
        Assert.Equal("3 tool calls, 1 failed", s.Progress);
        Assert.Empty(Rows(d));
        await d.ShotAsync("quiet-running");
        var live = await d.FindAsync<Button>("LiveSteps");
        live.Command!.Execute(live.CommandParameter);
        Assert.Equal("User Work Thinking Text Tool Tool Text Tool", Kinds(s.Shown));
        await d.ShotAsync("quiet-running-more");

        File.WriteAllText(Path.Combine(d.Cwd, "go"), "");
        await d.Until(() => s.Items.OfType<TextItem>().Any(t => t.Text == "Done."), "the answer");
        await d.Idle();
        Assert.Equal("User Work Thinking Text Tool Tool Text Tool Text", Kinds(s.Shown));
        await d.ShotAsync("quiet-done-more");
        var row = Assert.Single(Rows(d));
        // The keyboard opens and closes it too.
        row.Focus(NavigationMethod.Tab);
        d.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Assert.Equal("User Work Text Text Text", Kinds(s.Shown));
        Assert.Same(row, Assert.Single(Rows(d)));
        await d.ShotAsync("quiet-done");

        // An answer without steps has no such line, and neither does a command of the user, whose output shows.
        d.Send("And now?");
        await d.Until(() => s.Items.OfType<TextItem>().Any(t => t.Text.StartsWith("Nothing")), "the second answer");
        await d.Idle();
        d.Send("!echo mine");
        await d.Until(() => s.Items.Last() is ToolItem { Output: "mine" }, "the user's command");
        await d.Idle();
        Assert.Equal("User Work Text Text Text User Text Tool", Kinds(s.Shown));

        // The setting applies at once, and stays.
        d.Main.Settings.HideSteps = false;
        Assert.Equal(s.Items, s.Shown);
        Assert.False(DesktopState.Load(d.Harness.AgentDir).HideSteps);
        await d.ShotAsync("quiet-off");
        d.Main.Settings.HideSteps = true;
        Assert.Equal("User Work Text Text Text User Text Tool", Kinds(s.Shown));
        Assert.Equal("3 tool calls, 1 failed", s.Shown.OfType<WorkItem>().Single().Label);
    });

    [Fact]
    public Task Long_conversations_load_whole_turns() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        File.WriteAllText(Path.Combine(d.Cwd, "a.txt"), "a");
        const int Turns = 60, Calls = 5;
        for (var t = 0; t < Turns; t++)
        {
            var turn = t;
            d.Model.Reply((_, _) => FauxApi.Message([.. Enumerable.Range(0, Calls).Select(c => new ToolCall { Id = $"c{turn}-{c}", Name = "read", Arguments = new JsonObject { ["path"] = "a.txt" } })])).Reply($"Answer {t}");
        }
        await d.Main.NewSessionAsync(d.Cwd);
        for (var t = 0; t < Turns; t++)
        {
            var answer = $"Answer {t}";
            d.Send($"Question {t}");
            await d.Until(() => d.Session.Items.LastOrDefault() is TextItem x && x.Text == answer, answer);
            await d.Idle();
        }
        await d.Until(() => d.Main.Folders.SelectMany(f => f.All).Any(r => r.Saved is not null), "the saved session");
        await d.Main.CloseSessionCommand.ExecuteAsync(d.Main.Folders.SelectMany(f => f.All).Single());
        await d.Main.OpenCommand.ExecuteAsync(d.Main.Folders.SelectMany(f => f.All).Single());
        await d.Idle();
        var s = d.Session;
        Assert.IsType<UserItem>(s.Items[0]);
        Assert.Equal(40, s.Shown.OfType<UserItem>().Count());
        Assert.Equal(40, s.OlderCount);
        s.ShowOlderCommand.Execute(null);
        Assert.Equal(0, s.OlderCount);
        Assert.Equal(Turns, s.Shown.OfType<WorkItem>().Count());
        Assert.All(s.Shown.OfType<WorkItem>(), w => Assert.Equal($"{Calls} tool calls", w.Label));
    });

    [Fact]
    public Task Opening_a_long_turn_keeps_its_row_in_place() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        File.WriteAllText(Path.Combine(d.Cwd, "a.txt"), "a");
        d.Model.Reply((_, _) => FauxApi.Message([.. Enumerable.Range(0, 200).Select(c => new ToolCall { Id = $"c{c}", Name = "read", Arguments = new JsonObject { ["path"] = "a.txt" } })]))
            .Reply(string.Join("\n\n", Enumerable.Range(0, 30).Select(i => $"Line {i}")));
        await d.Main.NewSessionAsync(d.Cwd);
        d.Send("Read it");
        await d.Until(() => d.Session.Items.LastOrDefault() is TextItem, "the answer");
        await d.Idle();
        var scroll = await d.FindAsync<ScrollViewer>("Scroll");
        scroll.Offset = default;
        await d.ShotAsync("quiet-long");
        var row = Assert.Single(Rows(d));
        double Y() => row.TranslatePoint(default, d.Window)!.Value.Y;
        var before = Y();
        var at = row.TranslatePoint(new(row.Bounds.Width - 20, 10), d.Window)!.Value;
        void Click() { d.Window.MouseDown(at, MouseButton.Left); d.Window.MouseUp(at, MouseButton.Left); }
        Click();
        await d.ShotAsync("quiet-long-more");
        Assert.Equal(202, d.Session.Shown.Count(i => i.IsStep) + d.Session.Shown.Count(i => i is UserItem or TextItem));
        Assert.Equal(before, Y());
        Click();
        await d.ShotAsync("quiet-long-less");
        Assert.DoesNotContain(d.Session.Shown, i => i.IsStep);
        Assert.Equal(before, Y());
    });

    [Fact]
    public Task Working_threads_are_counted_also_when_the_coordinator_is_done() => TestApp.Run(async () =>
    {
        await using var d = new Desk(prepare: d => d.Harness.Projects.Create("Live", null, [d.Cwd]));
        await d.Main.OpenProjectCommand.ExecuteAsync(d.Main.Projects.Single());
        await d.Idle();
        Assert.False(d.Session.HasProgress);
        d.Model.Reply((_, _) => FauxApi.Message(Bash("c1", "while [ ! -f go ]; do sleep 0.1; done"))).Reply("The file is there.");
        d.Send("/thread new Wait for the file");
        await d.Until(() => d.Session is { WorkingThreads: 1, IsRunning: false }, "the thread to work");
        Assert.True(d.Session.HasProgress);
        Assert.Equal("1 thread working", d.Session.Progress);
        await d.ShotAsync("quiet-thread");
        File.WriteAllText(Path.Combine(d.Cwd, "go"), "");
        await d.Until(() => d.Session.WorkingThreads == 0, "the thread to finish");
    });
}
