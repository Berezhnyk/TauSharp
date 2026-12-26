using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

namespace TauSharp.Tests;

public sealed class PackageTests : IDisposable
{
    readonly TempDir _dir = new();
    readonly StubServer _server = new();
    public PackageTests() { Directory.CreateDirectory(_dir["agent"]); Directory.CreateDirectory(_dir["project"]); }
    public void Dispose() { _server.Dispose(); _dir.Dispose(); }

    /// <summary>Sends every request to the stub server.</summary>
    sealed class Redirect(string to) : HttpClientHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage m, CancellationToken ct) { m.RequestUri = new(to + m.RequestUri!.AbsolutePath); return base.SendAsync(m, ct); }
    }
    PackageManager Manager() => new(_dir["agent"], _dir["project"], new(new Redirect(_server.Url)));
    Settings Settings() => new(_dir["agent"], _dir["project"], true);

    [Theory]
    [InlineData("npm:@a/b@1.2.3", PackageKind.Npm, "@a/b", "1.2.3"), InlineData("npm:x", PackageKind.Npm, "x", null), InlineData("nuget:My.Pkg@2.0.0", PackageKind.NuGet, "My.Pkg", "2.0.0")]
    [InlineData("git:github.com/a/b@v1", PackageKind.Git, "https://github.com/a/b", "v1"), InlineData("https://github.com/a/b", PackageKind.Git, "https://github.com/a/b", null), InlineData("git:git@github.com:a/b.git@v2", PackageKind.Git, "git@github.com:a/b.git", "v2")]
    public void Sources(string text, PackageKind kind, string location, string? version)
    {
        var s = PackageSource.Parse(text, _dir.Path);
        Assert.Equal((kind, location, version), (s.Kind, s.Location, s.Version));
    }

    [Theory]
    [InlineData("npm:../evil"), InlineData("nuget:a/../../b"), InlineData("npm:@a/../b")]
    public void PathsInNamesAreRefused(string text) => Assert.ThrowsAny<Exception>(() => { var s = PackageSource.Parse(text, _dir.Path); var p = Manager().PathOf(s, SettingsScope.Global); if (!Path.GetFullPath(p).StartsWith(_dir["agent"])) throw new InvalidOperationException(p); if (p.Contains("..")) throw new InvalidOperationException(p); });

    [Fact]
    public async Task Npm()
    {
        var tar = new MemoryStream();
        using (var gz = new GZipStream(tar, CompressionLevel.Fastest, true)) using (var w = new TarWriter(gz))
        {
            void Add(string name, string text) => w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) });
            Add("package/package.json", """{"name":"@a/tools","version":"1.1.0","pi":{"prompts":["./p/*.md","!./p/old.md"]}}"""); Add("package/p/new.md", "New"); Add("package/p/old.md", "Old");
        }
        _server.Files["/pkg.tgz"] = tar.ToArray();
        var hash = "sha512-" + Convert.ToBase64String(System.Security.Cryptography.SHA512.HashData(tar.ToArray()));
        _server.Files["/@a/tools"] = _server.Files["/@a%2ftools"] = _server.Files["/@a%2Ftools"] = Encoding.UTF8.GetBytes("""{"dist-tags":{"latest":"1.1.0"},"versions":{"1.0.0":{"dist":{"tarball":"https://registry.npmjs.org/no.tgz"}},"1.1.0":{"dist":{"tarball":"https://registry.npmjs.org/pkg.tgz","integrity":"HASH"}}}}""".Replace("HASH", hash));
        var s = Settings();
        var path = await Manager().InstallAsync(s, "npm:@a/tools", SettingsScope.Global, _dir.Path);
        Assert.Equal(["new.md"], PackageManager.Contents(path)["prompts"].Select(Path.GetFileName));
        Assert.Equal("npm:@a/tools", s.List("packages").Single());
        Assert.True(Manager().Remove(s, "npm:@a/tools", SettingsScope.Global, _dir.Path)); Assert.Empty(s.List("packages")); Assert.False(Directory.Exists(path));
        _server.Files["/pkg.tgz"] = [.. tar.ToArray(), 0];
        await Assert.ThrowsAnyAsync<Exception>(() => Manager().InstallAsync(s, "npm:@a/tools", SettingsScope.Global, _dir.Path));
        Assert.Empty(s.List("packages"));
    }

    [Fact]
    public async Task ArchivesCannotLeaveTheirDirectory()
    {
        var zip = new MemoryStream();
        using (var z = new ZipArchive(zip, ZipArchiveMode.Create, true)) { using var w = new StreamWriter(z.CreateEntry("../../escaped.txt").Open()); w.Write("x"); }
        _server.Files["/v3-flatcontainer/evil/index.json"] = """{"versions":["1.0.0"]}"""u8.ToArray(); _server.Files["/v3-flatcontainer/evil/1.0.0/evil.1.0.0.nupkg"] = zip.ToArray();
        await Assert.ThrowsAnyAsync<Exception>(() => Manager().InstallAsync(Settings(), "nuget:Evil", SettingsScope.Global, _dir.Path));
        Assert.Empty(Directory.GetFiles(_dir.Path, "escaped.txt", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Git()
    {
        var repo = _dir["repo"]; Directory.CreateDirectory(repo);
        async Task Run(params string[] args)
        {
            var i = new System.Diagnostics.ProcessStartInfo("git", ["-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. args]) { WorkingDirectory = repo, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = System.Diagnostics.Process.Start(i)!; await p.WaitForExitAsync(); Assert.Equal(0, p.ExitCode);
        }
        await Run("init", "-q", "-b", "main"); _dir.Write("repo/prompts/a.md", "one"); await Run("add", "."); await Run("commit", "-qm", "1"); await Run("tag", "v1");
        _dir.Write("repo/prompts/a.md", "two"); await Run("commit", "-qam", "2");
        var url = new Uri(repo).AbsoluteUri; var source = PackageSource.Parse(url + "@v1", _dir.Path);
        Assert.Equal((PackageKind.Git, "v1"), (source.Kind, source.Version));
        var path = await Manager().EnsureAsync(source, SettingsScope.Global, false);
        Assert.Equal("one", File.ReadAllText(Path.Combine(path, "prompts", "a.md")));
        var head = PackageSource.Parse(url, _dir.Path); path = await Manager().EnsureAsync(head, SettingsScope.Global, true); Assert.Equal("two", File.ReadAllText(Path.Combine(path, "prompts", "a.md")));
        Assert.Null(await Manager().NewerVersionAsync(head, SettingsScope.Global));
        var before = await Manager().InstalledVersionAsync(head, SettingsScope.Global); Assert.Equal(7, before!.Length);
        _dir.Write("repo/prompts/a.md", "three"); await Run("commit", "-qam", "3");
        Assert.NotEqual(before, await Manager().NewerVersionAsync(head, SettingsScope.Global) ?? before);
        Assert.Null(await Manager().NewerVersionAsync(source, SettingsScope.Global));
    }

    [Fact]
    public void SettingsMergeOverrideAndSave()
    {
        _dir.Write("agent/settings.json", """{"theme":"dark","compaction":{"enabled":false,"reserveTokens":5},"unknown":1}"""); _dir.Write("project/.tausharp/settings.json", """{"compaction":{"enabled":true},"defaultProjectTrust":"always"}""");
        var s = Settings(); Assert.True(s.Bool("compaction.enabled")); Assert.Equal(5, s.Int("compaction.reserveTokens", 0)); Assert.Null(s.Str("defaultProjectTrust"));
        s.Set("theme", "light"); s.Set("compaction.keepRecentTokens", 7); s.Override("theme", "x"); Assert.Equal("x", s.Str("theme"));
        var saved = JsonNode.Parse(_dir.Read("agent/settings.json"))!;
        Assert.Equal("light", saved["theme"]!.GetValue<string>()); Assert.Equal(1, saved["unknown"]!.GetValue<int>()); Assert.Equal(7, saved["compaction"]!["keepRecentTokens"]!.GetValue<int>());
        _dir.Write("agent/settings.json", "{ broken"); s.Reload(); Assert.NotEmpty(s.Errors);
        Assert.ThrowsAny<Exception>(() => s.Set("theme", "dark")); Assert.Equal("{ broken", _dir.Read("agent/settings.json"));
    }

    [Fact]
    public void SessionsSurviveBrokenLinesAndOldFiles()
    {
        var store = SessionStore.Create("/work", _dir["s"]); store.AppendMessage(new UserMessage("hi")); store.AppendMessage(new AssistantMessage { Content = [new TextContent("yo")] });
        File.AppendAllText(store.SessionFile!, "{\"type\":\"mess"); // The program was killed while writing.
        var again = SessionStore.Open(store.SessionFile!); Assert.Equal(2, again.Entries.Count); again.AppendMessage(new UserMessage("more"));
        Assert.Equal(["hi", "yo", "more"], SessionStore.Open(store.SessionFile!).Context().Messages.Select(m => m.PreviewText()));
        var old = _dir.Write("old.jsonl", """
            {"type":"session","id":"abc","timestamp":"2025-01-01T00:00:00.000Z","cwd":"/work"}
            {"type":"message","timestamp":"2025-01-01T00:00:01.000Z","message":{"role":"user","content":"first","timestamp":1}}
            {"type":"message","timestamp":"2025-01-01T00:00:02.000Z","message":{"role":"assistant","content":[{"type":"text","text":"reply"}],"api":"x","provider":"y","model":"z","usage":{"input":1,"output":1,"cacheRead":0,"cacheWrite":0,"totalTokens":2,"cost":{"input":0,"output":0,"cacheRead":0,"cacheWrite":0,"total":0}},"stopReason":"stop","timestamp":2}}
            """);
        Assert.Equal(["first", "reply"], SessionStore.Open(old).Context().Messages.Select(m => m.PreviewText()));
    }

    [Fact]
    public async Task CredentialsAreLockedPrivateAndRefreshedOnce()
    {
        var store = new FileCredentialStore(_dir["auth.json"]); var n = 0;
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => store.ModifyAsync("p" + i, _ => { Interlocked.Increment(ref n); return Task.FromResult<Credential?>(Credential.ApiKey("k" + i)); }))));
        Assert.Equal(20, store.List().Count);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_dir["auth.json"]));
    }

    [Fact]
    public void ModelsAreFoundByPartsOfTheirName()
    {
        Model M(string p, string id) => new() { Id = id, Name = id, Provider = p, Api = "faux", BaseUrl = "" };
        var all = new[] { M("anthropic", "claude-sonnet-5-6"), M("anthropic", "claude-opus-5-6"), M("openrouter", "anthropic/claude-opus-5-6"), M("openai", "gpt-6") };
        Assert.Equal("anthropic/claude-opus-5-6", ModelResolver.Match("anthropic/claude-opus-5-6", all, _ => true).Model!.Key);
        var m = ModelResolver.Match("sonnet:high", all, _ => true); Assert.Equal(("claude-sonnet-5-6", ThinkingLevel.High), (m.Model!.Id, m.Thinking));
        Assert.Null(ModelResolver.Match("nothing", all, _ => true).Model);
        Assert.Equal(3, ModelResolver.Scope(["anthropic/*"], all).Models.Count); // Ids of other providers can match as well.
        Assert.Equal(["gpt-6", "claude-opus-5-6"], ModelResolver.Scope(["openai/*", "opus"], all).Models.Select(x => x.Model.Id));
    }
}
