using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using TauSharp.CodingAgent;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;

namespace TauSharp.Desktop.Tests;

public sealed class UpdateTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("tausharp-update-").FullName;
    private readonly HttpListener _server;
    private readonly string _url;
    private readonly TaskCompletionSource _download = new();
    private byte[] _archive = [];
    private string _more = "";

    public UpdateTests()
    {
        for (; ; )
        {
            _url = $"http://127.0.0.1:{Random.Shared.Next(20000, 60000)}";
            // A listener that could not start is disposed.
            _server = new();
            _server.Prefixes.Add(_url + "/");
            try { _server.Start(); break; } catch (HttpListenerException) { /* The port is taken. */ }
        }
        _ = Task.Run(async () =>
        {
            while (_server.IsListening)
                try
                {
                    var c = await _server.GetContextAsync();
                    if (c.Request.Url!.AbsolutePath == "/releases") await c.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(Feed()));
                    else
                    {
                        // Half of the file, and the rest when the test has looked.
                        c.Response.ContentLength64 = _archive.Length;
                        await c.Response.OutputStream.WriteAsync(_archive.AsMemory(0, _archive.Length / 2));
                        await c.Response.OutputStream.FlushAsync();
                        await _download.Task;
                        await c.Response.OutputStream.WriteAsync(_archive.AsMemory(_archive.Length / 2));
                    }
                    c.Response.Close();
                }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { /* Closed by one side. */ }
        });
    }

    public void Dispose() { _download.TrySetResult(); _server.Close(); Directory.Delete(_dir, true); }

    private string Feed() => $$"""
        [{{_more}}{"tag_name":"v0.2.0","html_url":"https://github.com/Berezhnyk/TauSharp/releases/tag/v0.2.0","body":"- Local models show up by themselves\n- **Projects** say what each thread does\n- Full screen has a way back",
          "assets":[{"name":"tausharp-0.2.0-{{Updates.Platform}}{{(OperatingSystem.IsWindows() ? ".zip" : ".tar.gz")}}","browser_download_url":"{{_url}}/archive","size":{{_archive.Length}},"digest":"sha256:{{Convert.ToHexString(SHA256.HashData(_archive))}}"}]}]
        """;

    private UpdateViewModel Install(Desk d, bool installed = true)
    {
        var app = Directory.CreateDirectory(Path.Combine(_dir, "app")).FullName;
        File.WriteAllText(Path.Combine(app, Installation.ListFile), "");
        var u = d.Main.Settings.Updates;
        (u.Version, u.Feed, u.Installation) = ("0.1.0", _url + "/releases", installed ? new Installation(app) : null);
        return u;
    }

    private void Pack()
    {
        var name = Directory.CreateDirectory(Path.Combine(_dir, "pack", "tausharp-0.2.0")).FullName;
        File.WriteAllText(Path.Combine(name, "tausharp"), "#!/bin/sh\nexit 0\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(name, "tausharp"), (UnixFileMode)0b111_101_101);
        File.WriteAllText(Path.Combine(name, Installation.ListFile), "tausharp\n");
        File.WriteAllBytes(Path.Combine(name, "data"), RandomNumberGenerator.GetBytes(1 << 20));
        var data = new MemoryStream();
        using (var gz = new GZipStream(data, CompressionLevel.Fastest, true)) TarFile.CreateFromDirectory(Path.Combine(_dir, "pack"), gz, false);
        _archive = data.ToArray();
    }

    [Theory, InlineData(AppTheme.Light), InlineData(AppTheme.Dark)]
    public Task An_update_shows_a_card_and_what_is_new(AppTheme theme) => TestApp.Run(async () =>
    {
        await using var d = new Desk(theme: theme);
        var u = Install(d);
        await u.StartAsync();
        Assert.True(u is { IsCardOpen: true, CanInstall: true });
        await d.ShotAsync($"update-card-{theme}");
        d.Main.ShowUpdatesCommand.Execute(null);
        await d.ShotAsync($"update-settings-{theme}");
        // Putting it off hides the card until another version comes.
        u.LaterCommand.Execute(null);
        await u.CheckCommand.ExecuteAsync(null);
        Assert.False(u.IsCardOpen);
        Assert.True(u.CanInstall);
    });

    [Fact]
    public Task The_buttons_of_the_card_keep_a_gap_and_line_up_when_they_wrap() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        var u = Install(d);
        await u.StartAsync();
        var install = await d.FindAsync<Button>("Install");
        var row = install.GetVisualParent<WrapPanel>()!;
        var news = row.GetVisualDescendants().OfType<Button>().Single(b => b.Content is "What is new");
        Rect In(Button b) => new(b.TranslatePoint(default, row)!.Value, b.Bounds.Size);

        d.Main.ResizeSidebar(480);
        await d.ShotAsync("update-card-wide");
        Assert.Equal(In(install).Center.Y, In(news).Center.Y, 1.0);
        Assert.Equal(4, In(news).Left - In(install).Right, 1.0);

        d.Main.ResizeSidebar(null);
        await d.ShotAsync("update-card-narrow");
        Assert.Equal(4, In(news).Top - In(install).Bottom, 1.0);
        Assert.Equal(In(install).Left, In(news).Left + news.Padding.Left, 1.0);
    });

    [Fact]
    public Task Without_an_installation_nothing_is_checked_by_itself() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        var u = Install(d, installed: false);
        await u.StartAsync();
        Assert.False(u.HasUpdate);
        await u.CheckCommand.ExecuteAsync(null);
        Assert.True(u is { MustDownload: true, CanInstall: false });
    });

    [Fact]
    public Task Previews_are_offered_once_they_are_turned_on() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        var u = Install(d);
        u.Version = "0.2.0";
        _more = """{"tag_name":"v0.3.0-preview.1","prerelease":true,"body":"- Something new","assets":[]},""";
        await u.StartAsync();
        Assert.False(u.HasUpdate);
        d.Main.ShowUpdatesCommand.Execute(null);
        u.Previews.IsOn = true;
        await d.Until(() => u is { Release.Version: "0.3.0-preview.1", IsCardOpen: true }, "the preview");
        await d.ShotAsync("update-previews");
        u.Previews.IsOn = false;
        await d.Until(() => u is { HasUpdate: false, IsCardOpen: false }, "the preview to go");
    });

    [Fact]
    public Task The_automatic_check_can_be_turned_off() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        var u = Install(d);
        u.Automatic.IsOn = false;
        await u.StartAsync();
        Assert.False(u.HasUpdate);
    });

    [Fact]
    public Task An_update_waits_for_a_message_that_is_not_sent() => TestApp.Run(async () =>
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs a shell script in place of the program.");
        Pack();
        await using var d = new Desk();
        var u = Install(d);
        var restarts = 0;
        d.Window.Closing += (_, e) => { restarts++; };
        await u.StartAsync();
        await d.Main.NewSessionAsync(d.Cwd);
        d.Session.Draft = "Not sent yet";
        var install = u.InstallCommand.ExecuteAsync(null);
        await d.Until(() => u.Percent > 0, "the download to start");
        await d.ShotAsync("update-download");
        _download.SetResult();
        await d.Until(() => install.IsCompleted, "the download to end");
        Assert.Null(u.Error);
        Assert.Equal(UpdateStep.Waiting, u.Step);
        await d.ShotAsync("update-waiting");
        Assert.Equal(0, restarts);
        u.CancelCommand.Execute(null);
        Assert.True(u.CanInstall);
    });
}
