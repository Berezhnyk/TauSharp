namespace TauSharp.Tests;

public sealed class AgentTests
{
    static async Task Until(Func<bool> condition) { for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10); Assert.True(condition(), "Waited too long"); }

    [Fact]
    public async Task SteeringArrivesBeforeTheNextRequestAndFollowUpsAtTheEnd()
    {
        await using var h = await Harness.StartAsync(tools: ["bash"]);
        h.Model.Call("bash", new() { ["command"] = "sleep 0.5" }).Reply("after steering").Reply("after follow-up");
        var run = h.Session.PromptAsync("start");
        await Until(() => h.Events.OfType<ToolExecutionStartEvent>().Any());
        h.Session.FollowUp("later"); h.Session.Steer("now");
        await run; await h.Session.WaitForIdleAsync();
        Assert.Equal(["start", "", "", "now", "after steering", "later", "after follow-up"], h.Session.Messages.Where(m => m is not SystemMessage).Select(m => m is ToolResultMessage ? "" : m.PreviewText()));
    }

    [Fact]
    public async Task AbortStopsAToolAndKeepsTheConversationValid()
    {
        await using var h = await Harness.StartAsync(tools: ["bash"]);
        h.Model.Call("bash", new() { ["command"] = "sleep 30" });
        var run = h.Session.PromptAsync("start"); await Until(() => h.Events.OfType<ToolExecutionStartEvent>().Any());
        await h.Session.AbortAsync(); await run;
        Assert.False(h.Session.IsStreaming); Assert.True(h.Session.Messages.OfType<ToolResultMessage>().Single().IsError);
        h.Model.Reply("fine"); Assert.Equal("fine", await h.AskAsync("again"));
    }

    [Fact]
    public async Task TransientErrorsAreRetriedAndOthersNot()
    {
        await using var h = await Harness.StartAsync("""{"retry":{"baseDelayMs":1}}""");
        h.Model.Fail("529 overloaded").Fail("503 service unavailable").Reply("ok");
        Assert.Equal("ok", await h.AskAsync("x"));
        Assert.Equal(2, h.Events.OfType<RetryStartEvent>().Count()); Assert.True(h.Events.OfType<RetryEndEvent>().Last().Success);
        // The failed answers are not sent again.
        Assert.DoesNotContain(MessageTransform.Apply(h.Model.Requests.Last(), h.Session.Model!), m => m is AssistantMessage);
        h.Model.Fail("401 invalid api key"); await h.AskAsync("y");
        Assert.Equal(4, h.Model.Requests.Count);
        for (var i = 0; i < 9; i++) h.Model.Fail("overloaded");
        await h.AskAsync("z"); Assert.Equal(8, h.Model.Requests.Count);
    }

    static string Words(int n, string w) => string.Join(' ', Enumerable.Repeat(w, n));

    [Fact]
    public async Task CompactionKeepsRecentMessagesAndTheSummaryReplacesTheRest()
    {
        await using var h = await Harness.StartAsync("""{"compaction":{"keepRecentTokens":300}}""", persist: true);
        for (var i = 1; i <= 5; i++) { h.Model.Reply(Words(200, "answer" + i)); await h.AskAsync("question" + i); }
        h.Model.Reply("## Goal\nThe summary.");
        var r = await h.Session.CompactAsync("focus on tests");
        Assert.Contains("The summary.", r.Summary); Assert.True(r.EstimatedTokensAfter < r.TokensBefore);
        var asked = string.Join('\n', h.Model.Requests.Skip(5).Select(q => q[^1].PreviewText())); Assert.Contains("focus on tests", asked); Assert.Contains("question1", asked);
        h.Model.Reply("next"); await h.AskAsync("question6");
        var sent = string.Join('\n', h.Model.Requests.Last().Select(m => m.PreviewText()));
        Assert.Contains("The summary.", sent); Assert.Contains("answer5", sent); Assert.DoesNotContain("question1", sent);
        // A reopened session sees the same.
        var again = SessionStore.Open(h.Session.SessionFile!);
        Assert.Equal(h.Session.Messages.Select(m => m.PreviewText()), again.Context().Messages.Select(m => m.PreviewText()));
        // The next compaction updates the summary.
        for (var i = 7; i <= 9; i++) { h.Model.Reply(Words(200, "answer" + i)); await h.AskAsync("question" + i); }
        var before = h.Model.Requests.Count; h.Model.Reply("Second summary."); await h.Session.CompactAsync();
        Assert.Contains(h.Model.Requests.Skip(before), q => q[^1].PreviewText().Contains("The summary."));
    }

    [Fact]
    public async Task AFullContextIsCompactedOnItsOwn()
    {
        await using var h = await Harness.StartAsync("""{"compaction":{"keepRecentTokens":200,"reserveTokens":1000}}""", model: FauxApi.Model(contextWindow: 4000));
        var n = 0;
        AssistantMessage Next(IReadOnlyList<Message> m, StreamOptions o) => FauxApi.Message(new TextContent(Current(m) ? "Summary." : Words(300, "w" + ++n)));
        static bool Current(IReadOnlyList<Message> m) => m[^1].PreviewText().Contains("<conversation>");
        for (var i = 0; i < 30; i++) h.Model.Reply(Next);
        for (var i = 0; i < 12; i++) await h.AskAsync("go " + i);
        Assert.Contains(h.Events.OfType<CompactionEndEvent>(), c => c.Reason == CompactionReason.Threshold && c.Result is not null);
        Assert.All(h.Events.OfType<CompactionEndEvent>(), c => Assert.Null(c.Error));
    }

    [Fact]
    public async Task AnOverflowIsCompactedAndTriedAgain()
    {
        await using var h = await Harness.StartAsync("""{"compaction":{"keepRecentTokens":100}}""");
        for (var i = 1; i <= 4; i++) { h.Model.Reply(Words(200, "answer" + i)); await h.AskAsync("question" + i); }
        h.Model.Fail("prompt is too long: 210000 tokens > 200000 maximum");
        for (var i = 0; i < 3; i++) h.Model.Reply((m, _) => FauxApi.Message(new TextContent(m[^1].PreviewText().Contains("<conversation>") ? "Summary." : "worked")));
        Assert.Equal("worked", await h.AskAsync("last"));
        Assert.Equal(CompactionReason.Overflow, h.Events.OfType<CompactionStartEvent>().Single().Reason);
        Assert.Contains("last", string.Join('\n', h.Model.Requests.Last().Select(m => m.PreviewText())));
    }

    [Fact]
    public async Task TreeNavigationForkAndClone()
    {
        await using var h = await Harness.StartAsync(persist: true);
        foreach (var i in new[] { 1, 2, 3 }) { h.Model.Reply("a" + i); await h.AskAsync("q" + i); }
        var second = h.Session.UserMessages[1].Id; var original = h.Session.SessionFile!;
        h.Model.Reply("What happened there.");
        var nav = await h.Session.NavigateTreeAsync(second, summarize: true);
        Assert.True(nav.Done); Assert.Equal("q2", nav.EditorText);
        h.Model.Reply("b2"); await h.AskAsync("other");
        var texts = h.Session.Messages.Where(m => m is not SystemMessage).Select(m => m.PreviewText()).ToList();
        Assert.Equal(["q1", "a1"], texts[..2]); Assert.Contains("What happened there.", texts[2]); Assert.Equal(["other", "b2"], texts[3..]);
        Assert.Contains(h.Session.Store.Entries, e => e.Message?.PreviewText() == "a3");

        Assert.True(await h.Runtime.ForkAsync(h.Session.UserMessages[^1].Id));
        Assert.Equal("other", h.Runtime.ForkedText); Assert.NotEqual(original, h.Session.SessionFile); Assert.DoesNotContain(h.Session.Messages, m => m.PreviewText() == "b2");
        h.Model.Reply("forked"); await h.AskAsync("in the fork"); Assert.Equal(original, h.Session.Store.ParentSession);
        Assert.True(await h.Runtime.CloneAsync()); Assert.Equal("forked", h.Session.LastAssistantText);
        Assert.True(await h.Runtime.SwitchSessionAsync(original)); Assert.Equal("b2", h.Session.LastAssistantText);
        Assert.True(await h.Runtime.NewSessionAsync()); Assert.Empty(h.Session.UserMessages);
        Assert.True(SessionStore.List(h.Runtime.SessionDirFor(h.Cwd), h.Cwd).Count >= 3);
    }

    [Fact]
    public async Task ModelAndThinkingAreRestored()
    {
        await using var h = await Harness.StartAsync(persist: true);
        h.Model.Reply("a"); await h.AskAsync("q");
        h.Session.ThinkingLevel = ThinkingLevel.High; await h.Session.SetModelAsync(h.Runtime.Services.Models.Find("faux", "faux-2")!);
        var file = h.Session.SessionFile!; await h.Runtime.NewSessionAsync(); await h.Runtime.SwitchSessionAsync(file);
        Assert.Equal("faux-2", h.Session.Model!.Id);
        await h.Session.NavigateTreeAsync(h.Session.Store.Entries.First(e => e.Message is AssistantMessage).Id);
        Assert.Equal("a", h.Session.LastAssistantText);
    }

    [Fact]
    public async Task ShellCommandsOfTheUserReachTheModelUnlessExcluded()
    {
        await using var h = await Harness.StartAsync();
        await h.Session.ExecuteBashAsync("echo visible"); await h.Session.ExecuteBashAsync("echo secret", exclude: true);
        h.Model.Reply("ok"); await h.AskAsync("look");
        var sent = string.Join('\n', h.Model.Requests.Last().Select(m => m.PreviewText()));
        Assert.Contains("visible", sent); Assert.DoesNotContain("secret", sent);
    }

    [Fact]
    public async Task ExtensionsHookEverything()
    {
        IExtensionApi api = null!;
        var ext = Inline.Of(tau =>
        {
            api = tau;
            tau.RegisterTool(new() { Name = "add", Description = "Adds", Parameters = S.Object(("a", S.Number(), true)), Execute = (c, _, _) => Task.FromResult(ToolResult.Text("sum " + c.Arguments["a"])) });
            tau.On<ToolCallEvent>((e, _) => { if (e.ToolName == "bash") e.Block("no shell"); return Task.CompletedTask; });
            tau.On<ToolResultEvent>((e, _) => { if (e.ToolName == "add") e.Result = ToolResult.Text(e.Result.Content.PlainText() + "!"); return Task.CompletedTask; });
            tau.On<InputEvent>((e, _) => { if (e.Text == "?swallow") e.Handled = true; e.Text = e.Text.Replace("foo", "bar"); return Task.CompletedTask; });
            tau.On<BeforeAgentStartEvent>((e, _) => { e.SystemPrompt.Sections["rules"] = "Be kind."; return Task.CompletedTask; });
            tau.On<ContextEvent>((e, _) => { e.Messages.Add(new UserMessage("injected")); return Task.CompletedTask; });
            tau.On<AgentStartEvent>((_, _) => throw new InvalidOperationException("broken extension"));
            tau.RegisterCommand("hello", new() { Description = "Says hello", Handler = (a, ctx) => { tau.SendUserMessage("hello " + a); return Task.CompletedTask; } });
        });
        await using var h = await Harness.StartAsync(extensions: [ext]);
        h.Model.Call("add", new() { ["a"] = 2 }).Call("bash", new() { ["command"] = "echo hi" }).Reply("done");
        await h.AskAsync("say foo");
        var results = h.Session.Messages.OfType<ToolResultMessage>().ToList();
        Assert.Equal("sum 2!", results[0].Content.PlainText()); Assert.True(results[1].IsError); Assert.Contains("no shell", results[1].Content.PlainText());
        var first = h.Model.Requests.First(); Assert.Contains("say bar", first.Select(m => m.PreviewText())); Assert.Equal("injected", first[^1].PreviewText());
        Assert.Contains("Be kind.", Transcript.Resolve(first).System); Assert.DoesNotContain(h.Session.Messages, m => m.PreviewText() == "injected");
        Assert.Contains(h.Events.OfType<NoticeEvent>(), n => n.Message.Contains("broken extension"));
        var count = h.Model.Requests.Count; await h.AskAsync("?swallow"); Assert.Equal(count, h.Model.Requests.Count);
        h.Model.Reply("hi"); await h.AskAsync("/hello you"); await Until(() => h.Session.LastAssistantText == "hi"); await h.Session.WaitForIdleAsync(); Assert.Contains(h.Session.UserMessages, m => m.Text == "hello you");
        api.SetActiveTools(["add"]); h.Model.Reply("x"); await h.AskAsync("tools?");
        Assert.Equal(["add"], Transcript.Resolve(h.Model.Requests.Last()).Tools.Select(t => t.Name));
    }

    [Fact]
    public async Task VirtualModelsRoute()
    {
        var ext = Inline.Of(tau => tau.RegisterVirtualModel(new("router", "auto", "Auto", (r, ctx) => Task.FromResult(new VirtualModelRoute(ctx.Models.Find("faux", r.Messages[^1].PreviewText().Contains("hard") ? "faux-1" : "faux-2")!)))));
        await using var h = await Harness.StartAsync(extensions: [ext]);
        await h.Session.SetModelAsync(h.Runtime.Services.Models.Find("router", "auto")!);
        h.Model.Reply("a").Reply("b"); await h.AskAsync("easy"); Assert.Equal("faux-2", h.Session.Messages.OfType<AssistantMessage>().Last().Model);
        await h.AskAsync("hard"); Assert.Equal("faux-1", h.Session.Messages.OfType<AssistantMessage>().Last().Model); Assert.Equal("auto", h.Session.Model!.Id);
    }

    [Fact]
    public async Task ChildSessionsRunOnTheirOwn()
    {
        IExtensionApi api = null!;
        await using var h = await Harness.StartAsync(extensions: [Inline.Of(t => api = t)]);
        await using var child = await api.CreateAgentSessionAsync(new() { InMemory = true, SystemPrompt = "You are a helper." });
        h.Model.Reply("child says hi"); await child.PromptAsync("hi"); await child.WaitForIdleAsync();
        Assert.Equal("child says hi", child.LastAssistantText); Assert.Empty(h.Session.UserMessages); Assert.Contains("You are a helper.", Transcript.Resolve(h.Model.Requests.Last()).System);
    }

    [Fact]
    public async Task SkillsPromptsContextAndTrust()
    {
        static void Files(Harness h)
        {
            h.Dir.Write("project/AGENTS.md", "Use tabs."); h.Dir.Write("agent/skills/deploy/SKILL.md", "---\nname: deploy\ndescription: Deploys the app\n---\nRun make deploy.");
            h.Dir.Write("agent/prompts/review.md", "---\ndescription: Reviews\n---\nReview $1 carefully."); h.Dir.Write("project/.tausharp/prompts/local.md", "Local prompt"); h.Dir.Write("project/.tausharp/settings.json", """{"steeringMode":"all"}""");
        }
        await using (var h = await Harness.StartAsync(prepare: Files, tools: ["read"]))
        {
            h.Model.Reply("a").Reply("b"); await h.AskAsync("/review a.cs");
            Assert.Equal("Review a.cs carefully.", h.Session.UserMessages[^1].Text); var system = Transcript.Resolve(h.Model.Requests.Last()).System;
            Assert.Contains("Use tabs.", system); Assert.Contains("Deploys the app", system); Assert.DoesNotContain("make deploy", system);
            await h.AskAsync("/skill:deploy now"); Assert.Contains("Run make deploy.", h.Session.UserMessages[^1].Text);
            Assert.Contains(h.Session.Commands, c => c.Name == "local"); Assert.Equal("all", h.Session.Settings.Str("steeringMode"));
        }
        await using (var h = await Harness.StartAsync(prepare: Files, trust: null)) { Assert.DoesNotContain(h.Session.Commands, c => c.Name == "local"); Assert.Null(h.Session.Settings.Str("steeringMode")); }
        await using (var h = await Harness.StartAsync(prepare: x => { Files(x); new TrustStore(x.AgentDir).Set(x.Dir.Path, true); }, trust: null)) Assert.Contains(h.Session.Commands, c => c.Name == "local");
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task ProjectFilesThatAppearLaterNeedTrust(bool answer)
    {
        var asked = 0;
        await using var h = await Harness.StartAsync(trust: null, askTrust: _ => { asked++; return Task.FromResult(answer); });
        bool Loaded() => h.Session.Commands.Any(c => c.Name == "local");
        await h.Runtime.ReloadAsync();
        Assert.True(h.Session.Settings.ProjectTrusted); Assert.Equal(0, asked);

        h.Dir.Write("project/.tausharp/prompts/local.md", "Local prompt"); h.Dir.Write("project/.tausharp/settings.json", """{"steeringMode":"all"}""");
        // The desktop app reads the settings again after every change of one.
        h.Session.Settings.Reload();
        Assert.False(h.Session.Settings.ProjectTrusted); Assert.Null(h.Session.Settings.Str("steeringMode"));

        await h.Runtime.ReloadAsync();
        Assert.Equal((1, answer, answer), (asked, Loaded(), h.Session.Settings.Str("steeringMode") == "all"));
        await h.Runtime.ReloadAsync(); await h.Runtime.NewSessionAsync();
        Assert.Equal((1, answer), (asked, Loaded()));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task ANewSessionAsksAboutProjectFilesThatAppearedLater(bool answer)
    {
        var asked = 0;
        await using var h = await Harness.StartAsync(trust: null, askTrust: _ => { asked++; return Task.FromResult(answer); });
        h.Dir.Write("project/.tausharp/prompts/local.md", "Local prompt");
        await h.Runtime.NewSessionAsync();
        Assert.Equal((1, answer, answer), (asked, h.Session.Settings.ProjectTrusted, h.Session.Commands.Any(c => c.Name == "local")));
    }

    [Theory, InlineData("directory"), InlineData("file"), InlineData("dangling"), InlineData("config")]
    public async Task LinkedProjectFilesNeedTrust(string kind)
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("Links need extra rights on Windows");
        await using var h = await Harness.StartAsync(trust: null, prepare: x =>
        {
            x.Dir.Write("outside/prompts/local.md", "Local prompt"); Directory.CreateDirectory(x.Dir["project/.tausharp"]);
            if (kind == "directory") Directory.CreateSymbolicLink(x.Dir["project/.tausharp/prompts"], x.Dir["outside/prompts"]);
            else if (kind == "dangling") Directory.CreateSymbolicLink(x.Dir["project/.tausharp/prompts"], x.Dir["later"]);
            else if (kind == "config") { Directory.Delete(x.Dir["project/.tausharp"]); Directory.CreateSymbolicLink(x.Dir["project/.tausharp"], x.Dir["outside"]); }
            else { Directory.CreateDirectory(x.Dir["project/.tausharp/prompts"]); File.CreateSymbolicLink(x.Dir["project/.tausharp/prompts/local.md"], x.Dir["outside/prompts/local.md"]); }
        });
        if (kind == "dangling") h.Dir.Write("later/local.md", "Local prompt");
        await h.Runtime.ReloadAsync();
        Assert.False(h.Session.Settings.ProjectTrusted); Assert.DoesNotContain(h.Session.Commands, c => c.Name == "local");
    }

    [Fact]
    public async Task ReloadPicksUpAnExtensionInSourceCode()
    {
        await using var h = await Harness.StartAsync();
        h.Dir.Write("agent/extensions/shout.cs", """
            using TauSharp.Extensibility;
            public class Shout : IExtension
            {
                public Task InitializeAsync(IExtensionApi tau) { tau.RegisterCommand("shout", new() { Description = "Shouts", Handler = (a, c) => { tau.SetLabel(c.Session.LeafId!, a.ToUpper()); return Task.CompletedTask; } }); return Task.CompletedTask; }
            }
            """);
        h.Model.Reply("a"); await h.AskAsync("q");
        await h.Runtime.ReloadAsync(); Assert.Empty(h.Session.Extensions.Errors);
        await h.Session.PromptAsync("/shout hey"); Assert.Equal("HEY", h.Session.Store.LabelOf(h.Session.Store.Branch().Last(e => e.Message is AssistantMessage).Id)); Assert.Equal("a", h.Session.LastAssistantText);
        h.Dir.Write("agent/extensions/bad.cs", "class {"); await h.Runtime.ReloadAsync(); Assert.True(h.Session.Extensions.Errors.Concat(h.Session.Resources.Diagnostics).Any(e => e.Path?.EndsWith("bad.cs") == true));
    }

    [Fact]
    public async Task HtmlExportEscapesAndHoldsTheSession()
    {
        await using var h = await Harness.StartAsync();
        h.Model.Reply("</script><script>alert(1)</script>"); await h.AskAsync("q");
        var file = SessionExport.Write(h.Session, h.Dir["out.html"]);
        Assert.DoesNotContain("<script>alert(1)", File.ReadAllText(file));
    }

    [Fact]
    public async Task AnExportHoldsTheWholeConversation()
    {
        await using var h = await Harness.StartAsync();
        Assert.Throws<InvalidOperationException>(() => SessionExport.Render(h.Session, ExportFormat.Markdown));
        h.Dir.Write("project/notes.md", "```\ninside\n```\n");
        h.Model.Reply((_, _) => FauxApi.Message(new ThinkingContent { Thinking = "Look first.</details>" }, new TextContent("Reading."), new ToolCall { Id = "c1", Name = "read", Arguments = new() { ["path"] = "notes.md" } }))
            .Call("bash", new() { ["command"] = "echo broken; exit 3" }).Reply("It is **done**.").Reply("Second answer");
        await h.AskAsync("Read the notes");
        h.Session.Store.AppendCompaction("They read the notes.", null, 1000, null, null, false);
        await h.AskAsync("And now?");

        var md = File.ReadAllText(SessionExport.Write(h.Session, h.Dir["out/talk.md"]));
        Assert.StartsWith("# Read the notes\n", md);
        string[] inOrder = ["## You, ", "Read the notes", "## Assistant, ", "Look first.&lt;/details>", "Reading.", "<summary>read: notes.md</summary>", "````text\n```\ninside\n```\n````", "<summary>bash: echo broken; exit 3 (failed)</summary>", "It is **done**.", "They read the notes.", "And now?", "Second answer"];
        var at = md.IndexOf('\n');
        foreach (var part in inOrder) { var next = md.IndexOf(part, at, StringComparison.Ordinal); Assert.True(next >= 0, $"{part} is missing or out of order in:\n{md}"); at = next; }

        var copy = SessionStore.Open(SessionExport.Write(h.Session, h.Dir["out/talk.jsonl"]));
        Assert.Equal(h.Session.Store.Entries.Select(e => e.Raw.ToJsonString()), copy.Entries.Select(e => e.Raw.ToJsonString()));
        // A closed session gives the same text as an open one.
        Assert.Equal(md, SessionExport.Render(copy, ExportFormat.Markdown));
        Assert.StartsWith("<!DOCTYPE html>", SessionExport.Render(copy, ExportFormat.WebPage));
    }

    [Theory]
    [InlineData("Fix: the \"cart\" / total?", "Fix the cart total")]
    [InlineData("line one\nline two...", "line one line two")]
    [InlineData(" ?. ", "Conversation")]
    public void AnExportHasANameThatWindowsAccepts(string title, string name) => Assert.Equal(name, SessionExport.FileName(title));
}
