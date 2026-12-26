namespace TauSharp.Tests;

public sealed class LogTests
{
    [Theory]
    [InlineData("Incorrect API key provided: sk-proj-abc123def456ghi789", "sk-proj-abc123def456ghi789")]
    [InlineData("curl -H \"Authorization: Bearer abc.123-xyz789\" https://x.dev", "abc.123-xyz789")]
    [InlineData("curl -u ivan:hunter2 https://x.dev", "hunter2")]
    [InlineData("git clone https://me:hunter2@git.dev/a.git", "hunter2")]
    [InlineData("DB_PASSWORD=hunter2 npm start", "hunter2")]
    [InlineData("mysql --password hunter2 -h db", "hunter2")]
    [InlineData("""{"access_token": "hunter2", "a": 1}""", "hunter2")]
    [InlineData("""{\"apiKey\":\"hunter2\"}""", "hunter2")]
    [InlineData("GET https://x.dev/cb?code=1&token=hunter2&a=b", "hunter2")]
    [InlineData("password: 'two words'", "two words")]
    [InlineData("token ghp_abcdefghijklmnopqrstuvwxyz0123", "ghp_abcdefghijklmnopqrstuvwxyz0123")]
    [InlineData("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJl", "eyJzdWIiOiIxIn0")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nMIIabc\n-----END RSA PRIVATE KEY-----", "MIIabc")]
    public void CredentialsAreHidden(string text, string secret)
    {
        var clean = LogMask.Clean(text);
        Assert.DoesNotContain(secret, clean); Assert.Contains(LogMask.Hidden, clean);
    }

    [Theory]
    [InlineData("max_tokens: 4096 is above the limit of 2048 tokens")]
    [InlineData("Could not find the exact text in src/Tokens/BearerAuth.cs")]
    [InlineData("npm_lifecycle_event=test, risk-assessment-tool failed at 12:30")]
    [InlineData("basic authentication is not supported")]
    public void OrdinaryTextStays(string text) => Assert.Equal(text, LogMask.Clean(text));

    [Fact]
    public void TheHomeDirectoryLosesItsName()
    {
        Assert.Equal(@"in ~\code and ~/code", LogMask.ShortenHome(@"in C:\Users\Ann\code and C:/Users/Ann/code", @"C:\Users\Ann"));
        Assert.Equal(@"""~\\code""", LogMask.ShortenHome(@"""C:\\Users\\Ann\\code""", @"C:\Users\Ann\"));
        Assert.Equal("/home/annika ~/x", LogMask.ShortenHome("/home/annika /home/ann/x", "/home/ann"));
    }

    [Fact]
    public async Task SavedCredentialsAreHiddenWhateverTheyLookLike()
    {
        using var d = new TempDir();
        d.Write("models.json", """{"providers":{"x":{"apiKey":"plain-words-one","headers":{"X-Team":"plain-words-two"},"name":"plain-words-name"}}}""");
        d.Write("mcp.json", """{"mcpServers":{"y":{"env":{"Y_TOKEN":"plain-words-three","MODE":"production"}}}}""");
        var store = new MemoryCredentialStore();
        await store.ModifyAsync("a", _ => Task.FromResult<Credential?>(Credential.ApiKey("plain-words-four$x")), TestContext.Current.CancellationToken);
        await store.ModifyAsync("b", _ => Task.FromResult<Credential?>(Credential.OAuth("plain-words-five", "plain-words-six", null)), TestContext.Current.CancellationToken);
        var known = LogMask.KnownSecrets(d.Path, store);
        foreach (var n in new[] { "one", "two", "three", "four$x", "five", "six" }) Assert.Contains("plain-words-" + n, known);
        Assert.DoesNotContain("production", known); Assert.DoesNotContain("plain-words-name", known);

        var log = new EventLog(d["logs"], () => known);
        log.Write(LogKind.Notice, LogLevel.Error, "refused plain-words-five", "with plain-words-one");
        Assert.DoesNotContain("plain-words", File.ReadAllText(log.File));
        // A long text is cut after cleaning, so that no half of a key is left.
        log.Write(LogKind.Notice, LogLevel.Error, new string('x', 1990) + " plain-words-five");
        Assert.DoesNotContain("plain", File.ReadAllText(log.File));
    }

    [Fact]
    public void TheLogKeepsTwoFilesAndSurvivesDamage()
    {
        using var d = new TempDir();
        var log = new EventLog(d["logs"]);
        log.Write(LogKind.App, LogLevel.Info, "first");
        File.AppendAllText(log.File, "{\"at\":\"2026-\n" + new string(' ', 3_000_001) + "\n");
        log.Write(LogKind.App, LogLevel.Info, "second");
        Assert.Equal(["first", "second"], log.Read().Select(e => e.Message));
        Assert.Equal(2, Directory.GetFiles(d["logs"], "*.jsonl").Length); Assert.True(new FileInfo(log.File).Length < 1000);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(log.File));

        var error = new InvalidOperationException("once");
        log.Write(LogKind.Exception, error); log.Handled("again", error);
        Assert.Single(log.Read(), e => e.Message == "once");
        // A place that cannot be written to is no reason to fail.
        new EventLog(d.Write("file", "")).Write(LogKind.App, LogLevel.Info, "lost");
    }

    [Fact]
    public async Task ParallelWritersLoseNothing()
    {
        using var d = new TempDir();
        // Like two processes: each has its own lock.
        var logs = new[] { new EventLog(d["logs"]), new EventLog(d["logs"]) };
        await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(() => logs[i % 2].Write(LogKind.App, LogLevel.Info, "event " + i))));
        Assert.Equal(200, logs[0].Read().Select(e => e.Message).Distinct().Count());
    }

    [Fact]
    public async Task ASessionLogsFailuresAndSlowStepsButNotTheConversation()
    {
        await using var h = await Harness.StartAsync("""{"retry":{"enabled":false}}""", tools: ["bash", "read"], log: true,
            extensions: [Inline.Of(tau => tau.On<InputEvent>((e, _) => e.Text == "break" ? throw new InvalidOperationException("broken extension") : Task.CompletedTask))]);
        h.Model.Call("bash", new() { ["command"] = "echo private-output; exit 3" }).Call("read", new() { ["path"] = "missing.txt" }).Call("bash", new() { ["command"] = "sleep 0.4" }).Reply("private-answer");
        await h.AskAsync("private-question");
        h.Model.Fail("401 wrong key sk-abcdefghijkl123"); await h.AskAsync("break");

        var log = h.Runtime.Services.Log!; var all = log.Read();
        var tools = all.Where(e => e.Kind == LogKind.Tool).ToList();
        Assert.Equal(["bash: echo private-output; exit 3", "read: missing.txt"], tools.Select(e => e.Action)); Assert.Equal("Command exited with code 3", tools[0].Message);
        Assert.Equal("bash: sleep 0.4", Assert.Single(all, e => e.Kind == LogKind.Slow && e.Action!.StartsWith("bash")).Action);
        var failed = Assert.Single(all, e => e.Kind == LogKind.Request); Assert.Equal(("401 wrong key [hidden]", "faux/faux-1"), (failed.Message, failed.Model));
        var notice = Assert.Single(all, e => e.Kind == LogKind.Notice); Assert.Contains("broken extension", notice.Message); Assert.Contains(nameof(InvalidOperationException), notice.Stack);
        Assert.Equal(h.Session.SessionId, failed.Session);
        Assert.DoesNotContain("private-answer", File.ReadAllText(log.File)); Assert.DoesNotContain("private-question", File.ReadAllText(log.File));

        h.Dir.Write("agent/mcp.log", "2026-12-25T10:00:00.000Z [docs] error password=hunter2 refused\n");
        var text = LogExport.Text(h.Runtime.Services, log, DateTimeOffset.UtcNow);
        Assert.Contains("TauSharp " + AppPaths.Version, text); Assert.Contains("== Slowest ==", text); Assert.Contains("[Tool error] Command exited with code 3", text);
        Assert.Contains("[docs] error password=[hidden] refused", text); Assert.Contains("2 Tool error", text);
    }

    [Fact]
    public async Task WhatTheUserStopsIsNoFailure()
    {
        await using var h = await Harness.StartAsync(tools: ["bash"], log: true);
        h.Model.Call("bash", new() { ["command"] = "sleep 30" });
        var run = h.Session.PromptAsync("start");
        for (var i = 0; i < 500 && !h.Events.OfType<ToolExecutionStartEvent>().Any(); i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        await h.Session.AbortAsync(); await run;
        // The model's answer came before the stop. On a busy machine it can count as slow, which is no failure either.
        Assert.DoesNotContain(h.Runtime.Services.Log!.Read(), e => e is not { Kind: LogKind.Slow, Action: "Answer of faux/faux-1" });
    }
}
