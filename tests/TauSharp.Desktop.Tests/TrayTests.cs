using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using TauSharp.Ai;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;

namespace TauSharp.Desktop.Tests;

public sealed class TrayTests
{
    [Fact]
    public Task Closing_hides_the_window_only_with_the_setting() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        d.Model.Reply((_, _) => FauxApi.Message(new ToolCall { Id = "c1", Name = "bash", Arguments = new JsonObject { ["command"] = "while [ ! -f go ]; do sleep 0.1; done" } })).Reply("Done.");
        Assert.False(d.Main.Settings.KeepInTray);
        d.Main.Settings.Section = SettingsSection.Appearance;
        d.Main.IsSettings = true;
        var toggle = await d.FindAsync<ToggleSwitch>("KeepInTray");
        toggle.Focus(NavigationMethod.Tab);
        d.Window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        d.Window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
        Assert.True(d.Main.Settings.KeepInTray);
        Assert.True(DesktopState.Load(d.Harness.AgentDir).KeepInTray);
        await d.ShotAsync("tray-setting");
        d.Main.IsSettings = false;

        await d.Main.NewSessionAsync(d.Cwd);
        d.Send("Wait");
        await d.Until(() => d.Session.Items.OfType<ToolItem>().Any(t => t.IsRunning), "the command");
        var closed = false;
        d.Window.Closed += (_, _) => closed = true;
        d.Window.Close();
        Assert.True(d.Window.InTray);
        Assert.False(d.Window.IsVisible);

        // The agent goes on without the window.
        File.WriteAllText(Path.Combine(d.Cwd, "go"), "");
        await d.Until(() => d.Session.Items.OfType<TextItem>().Any(t => t.Text == "Done."), "the answer");
        await d.Idle();
        var session = d.Session;
        d.Window.Reveal();
        Assert.True(d.Window.IsVisible);
        Assert.False(d.Window.InTray);
        Assert.Same(session, d.Session);

        d.Window.Close();
        d.Window.Reveal(d.Cwd);
        await d.Until(() => d.Session != session, "the session in the folder of the second start");
        d.Window.Close();
        Assert.True(d.Window.InTray);
        d.Window.Quit();
        await d.Until(() => closed, "the app to quit");
    });

    [Fact]
    public Task Quitting_from_the_tray_asks_while_an_agent_works() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        d.Model.Reply((_, _) => FauxApi.Message(new ToolCall { Id = "c1", Name = "bash", Arguments = new JsonObject { ["command"] = "sleep 30" } }));
        d.Main.Settings.KeepInTray = true;
        await d.Main.NewSessionAsync(d.Cwd);
        d.Send("Wait");
        await d.Until(() => d.Session.Items.OfType<ToolItem>().Any(t => t.IsRunning) && d.Main.AllRows.Any(r => r.IsRunning), "the command");
        d.Window.Close();
        d.Window.Quit();
        Assert.True(d.Window.IsVisible);
        Assert.True(d.Window.HasLayer);
        d.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await d.Until(() => !d.Window.HasLayer, "the question to close");
        // Not quitting then does not count for the next time the window closes.
        d.Window.Close();
        Assert.True(d.Window.InTray);
    });

    [Fact]
    public async Task A_second_start_reaches_the_app_in_the_tray()
    {
        await using var d = new Hosted();
        Assert.False(RunningApp.TryShow(d.State, null));
        var opened = new System.Collections.Concurrent.BlockingCollection<string>();
        using (RunningApp.Listen(d.State, f => opened.Add(f ?? "none"), d.Log))
        {
            await Hosted.UntilAsync(() => RunningApp.TryShow(d.State, null));
            Assert.Equal("none", opened.Take());
            await Hosted.UntilAsync(() => RunningApp.TryShow(d.State, "/Büro/a b"));
            Assert.Equal("/Büro/a b", opened.Take());
            Assert.False(RunningApp.TryShow(d.State + ".other", null));
        }
        await Hosted.UntilAsync(() => !RunningApp.TryShow(d.State, null));
    }

    private sealed class Hosted : IAsyncDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("tausharp-tray-").FullName;
        private readonly Harness _harness;
        public Hosted() => _harness = new(_root);
        public string State => DesktopState.PathIn(_root);
        public CodingAgent.EventLog Log => _harness.Log;
        public static async Task UntilAsync(Func<bool> done)
        {
            for (var i = 0; i < 200; i++) { if (await Task.Run(done)) return; await Task.Delay(20); }
            Assert.Fail("Timed out");
        }
        public async ValueTask DisposeAsync()
        {
            await _harness.DisposeAsync();
            try { Directory.Delete(_root, true); } catch (IOException) { /* The log can still be open. */ }
        }
    }
}
