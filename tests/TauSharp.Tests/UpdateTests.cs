using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace TauSharp.Tests;

public sealed class UpdateTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly StubServer _server = new();
    public void Dispose() { _server.Dispose(); _dir.Dispose(); }

    static string Entry(string version, bool prerelease = false, bool draft = false) => $$"""{"tag_name":"v{{version}}","prerelease":{{(prerelease ? "true" : "false")}},"draft":{{(draft ? "true" : "false")}},"html_url":"https://x/{{version}}","body":"Notes {{version}}","assets":[]}""";

    [Theory]
    [InlineData("0.1.0", "0.10.0"), InlineData("0.10.0", null), InlineData("0.10.0-beta.1", "0.11.0-beta.2"), InlineData("0.11.0-beta.2", null), InlineData("1.0.0", null)]
    [InlineData("0.1.0", "0.11.0-beta.2", true), InlineData("0.10.0", "0.11.0-beta.2", true), InlineData("0.10.0-beta.1", "0.10.0", false), InlineData("0.11.0-beta.2", null, false)]
    public async Task OffersTheNewestSuitableRelease(string mine, string? expected, bool? chosen = null)
    {
        _server.Reply($"[{Entry("0.9.0")},{Entry("0.11.0-beta.2", true)},{Entry("0.10.0")},{Entry("0.12.0", draft: true)},{Entry("0.2.0")}]");
        var r = await Updates.CheckAsync(mine, Updates.Previews(_ => chosen, mine), _server.Url + "/r");
        Assert.Equal(expected, r?.Version);
        if (r is not null) Assert.Equal(("Notes " + expected, "https://x/" + expected, null), (r.Notes, r.Url, r.Archive));
    }

    /// <summary>GitHub's address for the latest release answers with one release and not with a list.</summary>
    [Theory, InlineData("0.1.0", "0.10.0"), InlineData("0.10.0", null)]
    public async Task ReadsASingleRelease(string mine, string? expected)
    {
        _server.Reply(Entry("0.10.0"));
        Assert.Equal(expected, (await Updates.CheckAsync(mine, false, _server.Url + "/r"))?.Version);
    }

    [Theory, InlineData("0.10.0", "0.10.0"), InlineData("0.9.0", "0.10.0"), InlineData("0.11.0", null)]
    public async Task ReinstallingOffersTheSameVersion(string mine, string? expected)
    {
        _server.Reply(Entry("0.10.0"));
        Assert.Equal(expected, (await Updates.CheckAsync(mine, false, _server.Url + "/r", reinstall: true))?.Version);
    }

    [Theory]
    [InlineData("", "self note"), InlineData("--self", "self"), InlineData("self", "self"), InlineData("tau --force", "self force"), InlineData("tausharp", "self")]
    [InlineData("--extensions", "extensions"), InlineData("--self --extensions", "self extensions"), InlineData("tau --extensions", "self extensions"), InlineData("--all", "self extensions")]
    [InlineData("nuget:A", "extensions nuget:A"), InlineData("--extension nuget:A", "extensions nuget:A"), InlineData("--models", "models")]
    [InlineData("--all --models", null), InlineData("--all self", null), InlineData("--extensions nuget:A", null), InlineData("nuget:A nuget:B", null), InlineData("--extension", null), InlineData("--extension --all", null), InlineData("--nope", null)]
    public void UpdateTakesTheArgumentsOfPi(string args, string? expected)
    {
        var list = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (expected is null) { Assert.Throws<Cli.UsageException>(() => Cli.UpdateRequest.Parse(list)); return; }
        var r = Cli.UpdateRequest.Parse(list);
        Assert.Equal(expected, string.Join(' ', new[] { r.Self ? "self" : null, r.Extensions ? "extensions" : null, r.Models ? "models" : null, r.Source, r.Force ? "force" : null, r.Note ? "note" : null }.OfType<string>()));
    }

    [Fact]
    public async Task AFailedCheckIsNotTheLatestVersion()
    {
        _server.Reply("{}", 404);
        await Assert.ThrowsAsync<HttpRequestException>(() => Updates.CheckAsync("0.1.0", false, _server.Url + "/r"));
    }

    void Installed(string folder, params (string Name, string Text)[] files)
    {
        foreach (var (n, t) in files) _dir.Write($"{folder}/{n}", t);
        _dir.Write($"{folder}/{Installation.ListFile}", string.Join("\n", files.Select(f => f.Name).Append(Installation.ListFile)) + "\n");
    }

    [Fact]
    public async Task SwapReplacesItsOwnFilesOnly()
    {
        Installed("app", ("a.dll", "1"), ("docs/gone.md", "1"));
        _dir.Write("app/mine.txt", "mine");
        Installed("next", ("a.dll", "2"), ("lib/new.dll", "2"));
        await new Installation(_dir["app"]).SwapAsync(_dir["next"]);
        Assert.Equal(("2", "2", "mine"), (_dir.Read("app/a.dll"), _dir.Read("app/lib/new.dll"), _dir.Read("app/mine.txt")));
        Assert.False(File.Exists(_dir["app/docs/gone.md"]));
        Assert.Equal(_dir.Read("next/tausharp.files"), _dir.Read("app/tausharp.files"));
    }

    [Fact]
    public async Task AFailedSwapBringsTheEarlierVersionBack()
    {
        Installed("app", ("a.dll", "1"), ("b.dll", "1"));
        Installed("next", ("a.dll", "2"), ("b.dll", "2"), ("c.dll", "2"));
        File.Delete(_dir["next/b.dll"]);
        await Assert.ThrowsAsync<FileNotFoundException>(() => new Installation(_dir["app"]).SwapAsync(_dir["next"]));
        Assert.Equal(("1", "1"), (_dir.Read("app/a.dll"), _dir.Read("app/b.dll")));
        Assert.False(File.Exists(_dir["app/c.dll"]));
    }

    [Fact]
    public async Task FilesOutsideTheFolderAreRefused()
    {
        Installed("app", ("a.dll", "1"));
        _dir.Write("outside.txt", "keep");
        Installed("next", ("a.dll", "2"), ("../outside.txt", "x"));
        await Assert.ThrowsAsync<UpdateException>(() => new Installation(_dir["app"]).SwapAsync(_dir["next"]));
        Assert.Equal("1", _dir.Read("app/a.dll"));
    }

    /// <summary>An archive with a shell script in place of tausharp.</summary>
    Release Publish(string script, bool damaged = false)
    {
        Installed("pack/tausharp-9.0.0", ("tausharp", script));
        File.SetUnixFileMode(_dir["pack/tausharp-9.0.0/tausharp"], (UnixFileMode)0b111_101_101);
        var data = new MemoryStream();
        using (var gz = new GZipStream(data, CompressionLevel.Fastest, true)) TarFile.CreateFromDirectory(_dir["pack"], gz, false);
        _server.Files["/a.tar.gz"] = data.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(damaged ? [] : data.ToArray()));
        return new("9.0.0", "", "", new("a.tar.gz", _server.Url + "/a.tar.gz", data.Length, hash));
    }

    [Theory]
    [InlineData("exit 0", false, null), InlineData("exit 3", false, "does not start"), InlineData("exit 0", true, "damaged")]
    public async Task PrepareChecksTheDownload(string script, bool damaged, string? error)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs a shell script. eng/smoke-test.sh updates a real archive on Windows.");
        Installed("app", ("a.dll", "1"));
        var app = new Installation(_dir["app"]);
        var release = Publish("#!/bin/sh\n" + script + "\n", damaged);
        if (error is null) Assert.True(File.Exists(Path.Combine(await app.PrepareAsync(release), "tausharp")));
        else Assert.Contains(error, (await Assert.ThrowsAsync<UpdateException>(() => app.PrepareAsync(release))).Message);
        Assert.Equal("1", _dir.Read("app/a.dll"));
    }

    /// <summary>What the last update left behind is removed in the background, and must not take the next download with it.</summary>
    [Fact]
    public async Task AnUpdateRightAfterAnotherKeepsItsDownload()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Needs a shell script.");
        Installed("app", ("a.dll", "1"));
        for (var i = 0; i < 3000; i++) _dir.Write($"app/.update/old/{i}", "x");
        _dir.Write("app/.update/result.txt", "");
        var app = new Installation(_dir["app"]);
        Assert.Null(app.TakeResult());
        var unpacked = await app.PrepareAsync(Publish("#!/bin/sh\nexit 0\n"));
        await Task.Delay(300);
        Assert.True(File.Exists(Path.Combine(unpacked, "tausharp")));
        Assert.False(Directory.Exists(_dir["app/.update/old"]));
    }

    /// <summary>A Mac app with a script in place of tausharp, signed for nobody. <paramref name="text"/> tells the versions apart.</summary>
    string App(string folder, string text)
    {
        var app = _dir[folder + "/TauSharp.app"];
        _dir.Write(folder + "/TauSharp.app/Contents/Info.plist", """<?xml version="1.0"?><plist version="1.0"><dict><key>CFBundleIdentifier</key><string>x.y</string><key>CFBundleExecutable</key><string>app</string></dict></plist>""");
        foreach (var name in new[] { "MacOS/app", "Resources/tausharp/tausharp" })
        {
            _dir.Write($"{folder}/TauSharp.app/Contents/{name}", "#!/bin/sh\nexit 0\n");
            File.SetUnixFileMode($"{app}/Contents/{name}", (UnixFileMode)0b111_101_101);
        }
        _dir.Write(folder + "/TauSharp.app/Contents/Resources/tausharp/version.txt", text);
        Run("/usr/bin/codesign", "--force", "--sign", "-", app);
        return app;
    }

    static void Run(string program, params string[] args)
    {
        using var p = System.Diagnostics.Process.Start(program, args);
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task AMacAppIsReplacedAsAWhole(bool damaged)
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "Needs the tools of macOS.");
        var (installed, next) = (App("apps", "1"), App("next", "2"));
        _dir.Write("apps/TauSharp.app/Contents/Resources/added.txt", "not in the new version");
        if (damaged) _dir.Write("next/TauSharp.app/Contents/Resources/tausharp/version.txt", "changed after signing");
        Run("/usr/bin/hdiutil", "create", "-quiet", "-srcfolder", _dir["next"], "-volname", "TauSharp", _dir["update.dmg"]);
        var data = new byte[new FileInfo(_dir["update.dmg"]).Length];
        // The system can hold a lock on a new image for a moment, which only matters to those who do not share.
        using (var file = new FileStream(_dir["update.dmg"], FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) file.ReadExactly(data);
        _server.Files["/a.dmg"] = data;
        var release = new Release("9.0.0", "", "", new("a.dmg", _server.Url + "/a.dmg", data.Length, Convert.ToHexString(SHA256.HashData(data))));
        var app = new MacApp(installed);
        if (damaged)
        {
            Assert.Contains("not signed", (await Assert.ThrowsAsync<UpdateException>(() => app.PrepareAsync(release))).Message);
            Assert.Equal("1", _dir.Read("apps/TauSharp.app/Contents/Resources/tausharp/version.txt"));
            return;
        }
        await app.SwapAsync(Path.Combine(await app.PrepareAsync(release), "Contents/Resources/tausharp"));
        Assert.Equal("2", _dir.Read("apps/TauSharp.app/Contents/Resources/tausharp/version.txt"));
        Assert.False(File.Exists(_dir["apps/TauSharp.app/Contents/Resources/added.txt"]));
        Run("/usr/bin/codesign", "--verify", "--deep", "--strict", installed);
    }

    [Fact]
    public void AMacAppIsFoundFromItsPrograms()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Has paths of macOS.");
        _dir.Write("TauSharp.app/Contents/Info.plist", "");
        Assert.Equal(_dir["TauSharp.app"], MacApp.Containing(_dir["TauSharp.app"] + "/Contents/Resources/tausharp/"));
        Assert.Null(MacApp.Containing(_dir["tausharp"]));
        Assert.IsType<MacApp>(Installation.At(_dir["TauSharp.app"]));
        Assert.IsType<Installation>(Installation.At(_dir["tausharp"]));
        Assert.True(new MacApp("/Applications/TauSharp.app").IsInstalled);
        Assert.False(new MacApp("/Volumes/TauSharp/TauSharp.app").IsInstalled);
        Assert.False(new MacApp("/private/var/folders/x/T/AppTranslocation/1/d/TauSharp.app").IsInstalled);
    }
}
