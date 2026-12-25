using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using TauSharp.CodingAgent;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;

namespace TauSharp.Desktop.Tests;

public sealed class LogTests
{
    private sealed class Saved : MemoryStream { public string Text => Encoding.UTF8.GetString(ToArray()); }

    [Theory, InlineData(AppTheme.Light), InlineData(AppTheme.Dark)]
    public Task The_log_shows_what_failed_and_is_exported(AppTheme theme) => TestApp.Run(async () =>
    {
        await using var d = new Desk(theme: theme);
        d.Harness.SetSetting("retry.enabled", JsonValue.Create(false));
        d.Harness.Log.Write(LogKind.App, LogLevel.Info, "TauSharp 0.1.2 started", "Windows 11");
        d.Harness.Log.Write(new(DateTimeOffset.UtcNow, LogLevel.Info, LogKind.Slow, "The model answered after 48.2 s") { Action = "Answer of deepseek/deepseek-chat", Model = "deepseek/deepseek-chat", DurationMs = 48_200, Folder = d.Cwd });
        d.Harness.Log.Handled("Looking for updates", new HttpRequestException("GitHub did not answer in time."));
        d.Model.Call("bash", new JsonObject { ["command"] = "dotnet test tests/Shop.Tests; exit 2" }).Fail("503 The service is overloaded, key sk-abcdefgh12345678");
        await d.Main.NewSessionAsync(d.Cwd);
        d.Send("Run the tests");
        await d.Until(() => d.Session.Items.OfType<NoticeItem>().Any(n => n.Text.Contains("503")), "the failure");
        await d.Idle();

        d.Send("/logs");
        var logs = d.Main.Settings.Logs;
        await d.Until(() => logs.Rows.Count >= 5, "the log");
        Assert.True(d.Main is { IsSettings: true, Settings.IsLogs: true });
        Assert.Equal(["Model error", "Tool error", "Handled", "Slow", "App"], logs.Rows.Select(r => r.Kind));
        Assert.Equal("503 The service is overloaded, key [hidden]", logs.Rows[0].Summary);
        Assert.Contains("bash: dotnet test", logs.Rows[1].Summary);
        await d.ShotAsync($"logs-{theme}");
        logs.ToggleCommand.Execute(logs.Rows[1]);
        await d.ShotAsync($"logs-open-{theme}");

        logs.Filter = logs.Filters.Single(f => f.Kind == LogKind.Slow);
        Assert.Equal("Slow (1)", Assert.Single(logs.Filters, f => f.Kind == LogKind.Slow).Label);
        Assert.Single(logs.Rows);
        await logs.LoadAsync();
        Assert.Equal(LogKind.Slow, logs.Filter?.Kind); // A refresh keeps the choice.
        logs.Filter = logs.Filters[0];
        logs.Query = "nothing like this";
        Assert.Equal("No event matches.", logs.Empty);
        logs.Query = "";

        var saved = new Saved();
        logs.OpenExport = name => { Assert.Matches(@"^tausharp-logs-[\d-]+\.txt$", name); return Task.FromResult<Stream?>(saved); };
        (await d.FindAsync<Button>("Export")).Command!.Execute(null);
        await d.Until(() => logs.Done is not null, "the export");
        Assert.Contains("[Tool error] Command exited with code 2", saved.Text);
        Assert.DoesNotContain("sk-abcdefgh12345678", saved.Text);

        logs.OpenExport = _ => throw new IOException("The disk is full.");
        await logs.ExportCommand.ExecuteAsync(null);
        Assert.Equal("The log could not be saved: The disk is full.", logs.Error);
        logs.OpenExport = _ => Task.FromResult<Stream?>(null);
        await logs.ExportCommand.ExecuteAsync(null);
        Assert.True(logs is { Error: null, Done: null });
    });

    [Fact]
    public Task A_long_log_shows_its_latest_events() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        await d.Main.ShowLogsCommand.ExecuteAsync(null);
        Assert.Equal("Nothing logged yet.", d.Main.Settings.Logs.Empty);
        for (var i = 0; i < 1100; i++) d.Harness.Log.Write(LogKind.App, LogLevel.Info, "event " + i);
        await d.Main.Settings.Logs.LoadAsync();
        Assert.Equal((1000, "event 1099"), (d.Main.Settings.Logs.Rows.Count, d.Main.Settings.Logs.Rows[0].Summary));
        Assert.NotNull(d.Main.Settings.Logs.More);
        await d.ShotAsync("logs-long");
        // Only the rows in view are built.
        Assert.True((await d.FindAsync<ScrollViewer>("Scroll")).Extent.Height > 10_000);
    });
}
