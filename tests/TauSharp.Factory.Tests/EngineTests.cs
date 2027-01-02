using Microsoft.Data.Sqlite;
using TauSharp.Projects;
using static TauSharp.Factory.Tests.Fixture;

namespace TauSharp.Factory.Tests;

public class EngineTests
{
    [Fact]
    public async Task Files_and_results_reach_the_steps_that_need_them()
    {
        await using var f = new Fixture();
        f.Code.Add(new("collect", async (c, ct) => { await File.WriteAllTextAsync(Path.Combine(c.Output, "facts.md"), "A fact", ct); return "1 fact"; }));
        f.Code.Add(new("pack", (c, _) => { foreach (var i in c.Inputs) File.Copy(i.Path, Path.Combine(c.Output, $"{i.Step}-{Path.GetFileName(i.Path)}")); return Task.FromResult("packed"); }));
        f.Open();
        var job = f.Submit(CodeStep("collect", "collect"), AgentStep("a", "collect") with { Files = ["a.md"] }, AgentStep("b", "collect"), CodeStep("pack", "pack", "a", "b"));
        var agents = new[] { await f.Agent(0), await f.Agent(1) }.OrderBy(a => a.Step).ToArray(); // Both at once.
        Assert.Contains("1 fact", agents[0].Prompts.First());
        var facts = Path.Combine(f.Root, "work", job.Key, "a", "in", "collect", "facts.md");
        Assert.Contains(facts, agents[0].Prompts.First());
        File.WriteAllText(facts, "Changed"); // Only its own copy.
        await Assert.ThrowsAsync<ProjectException>(() => agents[0].Call(StepTools.Finish, new { result = "x" })); // a.md is required.
        await Assert.ThrowsAsync<ProjectException>(() => agents[0].Call(StepTools.Finish, new { result = "x", files = new[] { "../../secret", "a.md" } }));
        agents[0].Deliver("Wrote a", ("a.md", "A"));
        agents[1].Deliver("Wrote b", ("b.md", "B"));
        job = await f.Reaches(job.Id, JobState.Succeeded);
        var files = f.Client.Artifacts(job);
        Assert.Equal(["a.md", "b.md", "facts.md", "a-a.md", "b-b.md"], files.Select(a => a.Name));
        Assert.Equal("A fact", File.ReadAllText(files[2].Path));
        Assert.Equal("B", File.ReadAllText(files[4].Path));
        Assert.True(agents[0].Disposed);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(f.Root, "work"), "*", SearchOption.AllDirectories));
        f.Client.Delete(job.Id);
        await Eventually(() => f.Client.Find(job.Id) is null && !Directory.Exists(Path.Combine(f.Root, "artifacts", job.Key)) ? f : null, () => "deleted");
        Assert.Empty(f.Errors);
    }

    [Fact]
    public async Task A_question_waits_and_the_answer_continues_the_session()
    {
        await using var f = new Fixture().Open();
        var id = f.Submit(AgentStep("work")).Id;
        var a = await f.Agent(0);
        await a.Call(StepTools.Ask, new { question = "Which color?", options = new[] { "Red", "Blue" } });
        a.Settle();
        await f.Reaches(id, JobState.NeedsYou);
        await Eventually(() => a.Disposed ? a : null, () => "closed while it waits");
        await f.Engine.DisposeAsync(); // The question outlives the program.
        f.Open();
        await f.Reaches(id, JobState.NeedsYou);
        f.Client.Answer(id, "2");
        var b = await f.Agent(1);
        Assert.Equal(a.File, b.Request.SessionFile);
        Assert.Contains("Blue", b.Prompts.First());
        await b.Call(StepTools.Finish, new { result = "Blue it is" });
        b.Settle();
        var job = await f.Reaches(id, JobState.Succeeded);
        Assert.Single(job.Steps[0].Attempts); // Waiting is no failure.
        Assert.Throws<FactoryException>(() => f.Client.Answer(id, "Red"));
    }

    [Fact]
    public async Task A_dialog_of_a_tool_is_answered_while_the_agent_runs()
    {
        await using var f = new Fixture().Open();
        var id = f.Submit(AgentStep("work")).Id;
        var a = await f.Agent(0);
        a.Raise(new AgentEvent.Asked("r1", "confirm", "Run rm?", ["yes", "no"], null));
        await f.Reaches(id, JobState.NeedsYou);
        Assert.Throws<FactoryException>(() => f.Client.Answer(id, "maybe"));
        f.Client.Answer(id, "yes");
        await Eventually(() => a.Answers.Contains(("r1", "yes")) ? a : null, () => "answered");
        await f.Reaches(id, JobState.Running);
        a.Raise(new AgentEvent.Asked("r2", "confirm", "Again?", ["yes", "no"], TimeSpan.FromMilliseconds(50)));
        await f.Reaches(id, JobState.Running);
        a.Deliver("done");
        await f.Reaches(id, JobState.Succeeded);
    }

    [Fact]
    public async Task A_step_without_a_result_is_reminded_once_and_then_fails()
    {
        await using var f = new Fixture().Open();
        var id = f.Submit(AgentStep("work"), AgentStep("after", "work")).Id;
        var a = await f.Agent(0);
        a.Settle();
        await Eventually(() => a.Prompts.Count == 2 ? a : null, () => "reminded");
        a.Settle();
        var job = await f.Reaches(id, JobState.Failed);
        Assert.Equal([StepState.Failed, StepState.Skipped], job.Steps.Select(s => s.State));
        f.Client.Retry(id);
        var b = await f.Agent(1);
        Assert.Equal(a.File, b.Request.SessionFile);
        Assert.Contains("without delivering", b.Prompts.First());
        await b.Call(StepTools.Finish, new { result = "ok" });
        b.Settle();
        (await f.Agent(2)).Deliver("after");
        job = await f.Reaches(id, JobState.Succeeded);
        Assert.Equal([AttemptState.Failed, AttemptState.Succeeded], job.Steps[0].Attempts.Select(x => x.State));
    }

    [Fact]
    public async Task Failures_are_repeated_as_often_as_the_plan_says()
    {
        await using var f = new Fixture();
        var runs = 0;
        f.Code.Add(new("flaky", (_, _) => ++runs < 3 ? throw new IOException($"no {runs}") : Task.FromResult("ok")));
        f.Open();
        var ok = f.Submit(CodeStep("work", "flaky") with { Retries = 2 });
        Assert.Equal(3, (await f.Reaches(ok.Id, JobState.Succeeded)).Steps[0].Attempts.Count);
        runs = -5;
        var failed = f.Submit(CodeStep("work", "flaky") with { Retries = 1 });
        Assert.Equal("no -3", (await f.Reaches(failed.Id, JobState.Failed)).Steps[0].Last!.Error);
    }

    [Fact]
    public async Task Cancel_and_time_limit_stop_the_agent()
    {
        await using var f = new Fixture().Open();
        var id = f.Submit(AgentStep("work"), AgentStep("after", "work")).Id;
        var a = await f.Agent(0);
        f.Client.Cancel(id);
        Assert.Equal([StepState.Cancelled, StepState.Cancelled], (await f.Reaches(id, JobState.Cancelled)).Steps.Select(s => s.State));
        await Eventually(() => a is { Running: false, Disposed: true } ? a : null, () => "stopped");
        f.Client.Retry(id); // Also what never ran.
        (await f.Agent(1)).Settle("boom");
        Assert.Equal([StepState.Failed, StepState.Skipped], (await f.Reaches(id, JobState.Failed)).Steps.Select(s => s.State));

        var slow = f.Submit(AgentStep("slow") with { TimeLimit = TimeSpan.FromSeconds(1) }).Id;
        var job = await f.Reaches(slow, JobState.Failed);
        Assert.Equal(AttemptState.TimedOut, job.Steps[0].Last!.State);
        Assert.False((await f.Agent(2)).Running);
    }

    [Fact]
    public async Task A_job_asks_before_it_costs_more_than_allowed()
    {
        await using var f = new Fixture().Open();
        var job = f.Job(AgentStep("work"));
        var id = f.Client.Submit(job with { Plan = job.Plan with { Limits = new() { Cost = 1 } } }).Id;
        var a = await f.Agent(0);
        a.Usage = new(10, 10, 0, 0, 1.2m);
        var asking = await f.Reaches(id, JobState.NeedsYou);
        Assert.Contains("$1.20", asking.Open.Single().Text);
        Assert.False(a.Running);
        f.Client.Answer(id, "1");
        var b = await f.Agent(1);
        Assert.Equal(a.File, b.Request.SessionFile);
        b.Usage = new(20, 20, 0, 0, 1.5m); // The whole session.
        await b.Call(StepTools.Finish, new { result = "ok" });
        b.Settle();
        Assert.Equal(1.5m, (await f.Reaches(id, JobState.Succeeded)).Usage.Cost);
    }

    [Fact]
    public async Task Tokens_without_a_price_have_a_limit_of_their_own()
    {
        var before = System.Globalization.CultureInfo.DefaultThreadCurrentCulture;
        // Linux has no others here.
        var other = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
        other.NumberFormat.NumberGroupSeparator = ".";
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = other;
        try
        {
            await using var f = new Fixture().Open();
            var id = f.Submit(AgentStep("work")).Id;
            (await f.Agent(0)).Usage = new(6_000_000, 0, 0, 0, 0, UnpricedTokens: 6_000_000);
            Assert.Contains("6,000,000 tokens", (await f.Reaches(id, JobState.NeedsYou)).Open.Single().Text);
        }
        finally { System.Globalization.CultureInfo.DefaultThreadCurrentCulture = before; }
    }

    [Fact]
    public async Task Interrupted_agents_continue_and_the_third_crash_asks()
    {
        await using var f = new Fixture().Open();
        var id = f.Submit(AgentStep("work")).Id;
        var a = await f.Agent(0);
        a.Usage = new(1, 1, 0, 0, 0);
        File.WriteAllText(Path.Combine(a.Output, "half.md"), "half");
        await f.Engine.DisposeAsync(); // An orderly end does not count as a crash.
        Assert.True(a.Disposed);
        for (var i = 1; i <= 2; i++)
        {
            f.Open();
            var next = await f.Agent(i);
            Assert.Equal(a.File, next.Request.SessionFile);
            Assert.Contains("interrupted", next.Prompts.First());
            Assert.True(File.Exists(Path.Combine(a.Output, "half.md")));
            next.Usage = a.Usage;
            await f.CrashAsync(id, "work");
        }
        f.Open();
        await f.Agent(3);
        await f.CrashAsync(id, "work");
        f.Open();
        Assert.Contains("3 times", (await f.Reaches(id, JobState.NeedsYou)).Open.Single().Text);
        f.Client.Answer(id, "start over");
        var fresh = await f.Agent(4);
        Assert.Null(fresh.Request.SessionFile);
        Assert.Contains("Do work", fresh.Prompts.First());
        fresh.Deliver("ok", ("new.md", "new"));
        await f.Reaches(id, JobState.Succeeded);
    }

    [Fact]
    public async Task A_lost_conversation_or_an_unclear_action_asks()
    {
        await using var f = new Fixture();
        var hold = new TaskCompletionSource<string>();
        f.Code.Add(new("publish", (_, ct) => hold.Task.WaitAsync(ct), Repeatable: false));
        f.Open();
        var id = f.Submit(AgentStep("work")).Id;
        var a = await f.Agent(0);
        a.Usage = new(1, 1, 0, 0, 0);
        await f.Engine.DisposeAsync();
        File.Delete(a.File);
        f.Open();
        Assert.Contains("conversation is gone", (await f.Reaches(id, JobState.NeedsYou)).Open.Single().Text);
        f.Client.Answer(id, "stop");
        await f.Reaches(id, JobState.Failed);

        var sent = f.Submit(CodeStep("send", "publish")).Id;
        await Eventually(() => f.Client.Get(sent).Steps[0].State == StepState.Running ? f : null, () => "sending");
        await f.CrashAsync(sent, "send");
        f.Open();
        Assert.Contains("not known whether", (await f.Reaches(sent, JobState.NeedsYou)).Open.Single().Text);
    }

    [Fact]
    public async Task Another_process_submits_and_takes_over()
    {
        await using var f = new Fixture().Open();
        await using var other = new FactoryEngine(f.Options);
        var id = other.Client.Submit(f.Job(AgentStep("work"))).Id; // It runs nothing itself.
        var a = await f.Agent(0);
        Assert.True(f.Engine.IsOwner);
        other.Client.Cancel(id);
        await f.Reaches(id, JobState.Cancelled);
        var next = other.Client.Submit(f.Job(AgentStep("work"))).Id;
        await f.Agent(1);
        other.Start();
        await Task.Delay(200);
        Assert.False(other.IsOwner);
        await f.Engine.DisposeAsync();
        (await f.Agent(2)).Deliver0("ok");
        await Eventually(() => other.Client.Get(next).State == JobState.Succeeded ? f : null, () => "taken over");
        Assert.True(other.IsOwner);
    }

    [Fact]
    public async Task The_job_survives_many_orderly_takeovers()
    {
        await using var f = new Fixture();
        var owner = new FactoryEngine(f.Options);
        var id = owner.Client.Submit(f.Job(AgentStep("work"))).Id;
        owner.Start();
        for (var i = 0; i < 15; i++)
        {
            await f.Agent(i);
            var next = new FactoryEngine(f.Options);
            next.Start();
            await Task.Delay(20 * (i % 4));
            await owner.DisposeAsync();
            owner = next;
        }
        (await f.Agent(15)).Deliver0("ok");
        await Eventually(() => owner.Client.Get(id).State == JobState.Succeeded ? f : null, () => "done");
        Assert.Equal(0, owner.Client.Get(id).Steps[0].Crashes);
        await owner.DisposeAsync();
    }

    [Fact]
    public async Task At_most_the_allowed_number_of_agents_runs()
    {
        await using var f = new Fixture { MaxRunning = () => 2 }.Open();
        var id = f.Submit(AgentStep("a"), AgentStep("b"), AgentStep("c")).Id;
        await f.Agent(1);
        await Task.Delay(150);
        Assert.Equal(2, f.Agents.Started.Count);
        (await f.Agent(0)).Deliver("ok");
        (await f.Agent(2)).Deliver("ok");
        (await f.Agent(1)).Deliver("ok");
        await f.Reaches(id, JobState.Succeeded);
    }

    [Fact]
    public async Task Agents_work_in_their_own_worktrees()
    {
        await using var f = new Fixture().Open();
        async Task Git(params string[] args) { var (code, _, error) = await Command.RunAsync("git", ["-C", f.Work, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "gc.auto=0", "-c", "maintenance.auto=false", .. args]); Assert.True(code == 0, error); }
        await Git("init", "-q");
        File.WriteAllText(Path.Combine(f.Work, "code.txt"), "old");
        await Git("add", "."); await Git("commit", "-qm", "one"); await Git("tag", "v1");
        File.WriteAllText(Path.Combine(f.Work, "code.txt"), "new");
        await Git("commit", "-qam", "two");
        var id = f.Submit(AgentStep("reads") with { StartFrom = "v1" }, AgentStep("writes")).Id;
        var agents = new[] { await f.Agent(0), await f.Agent(1) }.ToDictionary(a => a.Step);
        Assert.Equal("old", File.ReadAllText(Path.Combine(agents["reads"].Request.WorkingDirectory, "code.txt")));
        var changed = agents["writes"].Request.WorkingDirectory;
        Assert.Equal("new", File.ReadAllText(Path.Combine(changed, "code.txt")));
        File.WriteAllText(Path.Combine(changed, "code.txt"), "mine");
        agents["reads"].Deliver("ok");
        agents["writes"].Deliver("ok");
        var job = await f.Reaches(id, JobState.Succeeded);
        await Eventually(() => !Directory.Exists(agents["reads"].Request.WorkingDirectory) ? f : null, () => "tidied");
        await Eventually(() => f.Client.Events(id).Any(e => e.Text.Contains("uncommitted")) ? f : null, () => "told");
        Assert.Equal("mine", File.ReadAllText(Path.Combine(changed, "code.txt")));
    }

    [Theory]
    [InlineData("circle", "wait for each other: a, b")]
    [InlineData("twice", "Two steps are called a")]
    [InlineData("unknown", "unknown kind \"x\"")]
    [InlineData("missing", "waits for z")]
    [InlineData("long", "time limit")]
    [InlineData("cost", "cost limit")]
    [InlineData("name", "is not a step name")]
    [InlineData("file", "plain file name")]
    public async Task Wrong_plans_are_refused(string what, string error)
    {
        await using var f = new Fixture().Open();
        var job = what switch
        {
            "circle" => f.Job(AgentStep("a", "b"), AgentStep("b", "a")),
            "twice" => f.Job(AgentStep("a"), AgentStep("a")),
            "unknown" => f.Job(CodeStep("a", "x")),
            "missing" => f.Job(AgentStep("a", "z")),
            "long" => f.Job(AgentStep("a") with { TimeLimit = TimeSpan.FromDays(1) }),
            "name" => f.Job(AgentStep("../a")),
            "file" => f.Job(AgentStep("a") with { Files = ["../x"] }),
            _ => f.Job(AgentStep("a")),
        };
        if (what == "cost") job = job with { Plan = job.Plan with { Limits = new() { Cost = 0 } } };
        Assert.Contains(error, Assert.Throws<FactoryException>(() => f.Client.Submit(job)).Message);
        Assert.False(Directory.Exists(f.Root)); // Nothing was created.
    }

    [Fact]
    public async Task A_step_goes_on_after_the_disk_was_full()
    {
        await using var f = new Fixture().Open();
        var id = f.Submit(AgentStep("work")).Id;
        var a = await f.Agent(0);
        a.Usage = new(1, 1, 0, 0, 0);
        f.Sql("CREATE TRIGGER full BEFORE UPDATE ON steps BEGIN SELECT RAISE(ABORT, 'disk is full'); END");
        a.Deliver("lost", ("a.md", "A"));
        await Eventually(() => { lock (f.Errors) return f.Errors.FirstOrDefault(e => e.Message.Contains("disk is full")); }, () => "reported");
        f.Sql("DROP TRIGGER full");
        var b = await f.Agent(1);
        Assert.Equal(a.File, b.Request.SessionFile);
        b.Deliver0("again");
        var job = await f.Reaches(id, JobState.Succeeded);
        Assert.Equal("again", job.Steps[0].Last!.Result);
        Assert.Empty(f.Client.Artifacts(job)); // Nothing of what was not recorded.
    }

    [Fact]
    public async Task A_former_owner_can_change_nothing()
    {
        await using var f = new Fixture();
        using var old = new FactoryStore(f.Root);
        using var now = new FactoryStore(f.Root);
        old.TakeOver();
        var id = old.Add(f.Job(AgentStep("a")));
        now.TakeOver();
        Assert.Throws<NoLongerOwnerException>(() => old.Begin(id, old.Find(id)!.Steps[0]));
        Assert.Equal(StepState.Ready, now.Find(id)!.Steps[0].State);
        var attempt = now.Begin(id, now.Find(id)!.Steps[0])!;
        Assert.True(now.End(id, "a", attempt.Number, AttemptState.Succeeded, StepState.Succeeded, "first"));
        Assert.False(now.End(id, "a", attempt.Number, AttemptState.Failed, StepState.Failed, error: "second")); // It counts once.
        Assert.Equal("first", now.Find(id)!.Steps[0].Last!.Result);
    }

    [Fact]
    public async Task The_database_is_saved_before_a_change_and_a_newer_one_is_refused()
    {
        await using var f = new Fixture();
        string[] first = ["CREATE TABLE a (x);"], second = [.. first, "ALTER TABLE a ADD COLUMN y;"], broken = [.. second, "CREATE TABLE b (x);", "NONSENSE"];
        new FactoryStore(f.Root, versions: first).Dispose();
        using (ProjectHostLock.TryAcquire(f.Root)) Assert.Contains("Close the other", Assert.Throws<FactoryException>(() => new FactoryStore(f.Root, versions: second)).Message);
        new FactoryStore(f.Root, versions: second).Dispose();
        Assert.True(File.Exists(Path.Combine(f.Root, "factory-version-1.db")));
        Assert.Contains("newer TauSharp", Assert.Throws<FactoryException>(() => new FactoryStore(f.Root, versions: first)).Message);
        Assert.Throws<FactoryException>(() => new FactoryStore(f.Root, versions: broken));
        new FactoryStore(f.Root, versions: second).Dispose(); // The failed change left nothing behind.
    }

    [Fact]
    public async Task A_broken_database_turns_only_factory_off()
    {
        await using var f = new Fixture();
        Directory.CreateDirectory(f.Root);
        File.WriteAllText(Path.Combine(f.Root, FactoryStore.FileName), new string('x', 5000));
        f.Open();
        await Eventually(() => { lock (f.Errors) return f.Errors.FirstOrDefault(); }, () => "reported");
        Assert.Contains("Factory is off", Assert.Throws<FactoryException>(() => f.Client.Jobs()).Message);
        await Task.Delay(200);
        Assert.Single(f.Errors); // Said once.
    }
}

internal static class FakeAgentExtensions
{
    /// <summary>Delivers no files, for a session that continues.</summary>
    public static void Deliver0(this FakeAgent a, string result) { a.Call(StepTools.Finish, new { result }).GetAwaiter().GetResult(); a.Settle(); }
}
