namespace TauSharp.Projects.Tests;

public class AgentRunnerTests
{
    [Fact]
    public void Owners_take_turns()
    {
        var runner = new AgentRunner(() => 1);
        object a = "a", b = "b";
        var woken = new List<object>();
        RunningAgent[] of = [runner.Create(a), runner.Create(a), runner.Create(b)];
        bool Try(int i, object owner) => of[i].TryBegin(() => woken.Add(owner));

        Assert.True(Try(0, a));
        Assert.False(Try(2, b));
        Assert.False(Try(1, a));
        of[0].End();
        Assert.Equal([b], woken);
        Assert.False(Try(1, a)); // b was first, also when a is faster.
        Assert.True(Try(2, b));
        of[2].End();
        Assert.Equal([b, a], woken);
        Assert.True(Try(1, a));
        Assert.Equal(1, runner.Busy);
    }

    [Fact]
    public void One_that_waits_for_nothing_lets_the_next_go()
    {
        var runner = new AgentRunner(() => 1);
        var woken = new List<string>();
        RunningAgent a = runner.Create("a"), b = runner.Create("b"), c = runner.Create("c");
        Assert.True(a.TryBegin(() => { }));
        Assert.False(b.TryBegin(() => woken.Add("b")));
        Assert.False(c.TryBegin(() => woken.Add("c")));
        a.End();
        runner.StopWaiting("b");
        Assert.Equal(["b", "c"], woken);
        Assert.True(c.TryBegin(() => { }));
    }

    [Fact]
    public async Task An_agent_that_starts_by_itself_counts_and_a_stopped_runner_starts_none()
    {
        var runner = new AgentRunner(() => 1);
        RunningAgent a = runner.Create("a"), b = runner.Create("b");
        var sessions = new FakeSessions();
        var request = new AgentSessionRequest { ProjectRoot = "", ThreadId = 1, Title = "", WorkingDirectory = "", SessionDirectory = "", SystemPrompt = "" };
        Assert.True(await a.OpenAsync(sessions, request, _ => { }, _ => Task.CompletedTask, default));
        a.Begin();
        Assert.False(b.TryBegin(() => { }));
        await runner.DisposeAsync();
        Assert.True(sessions.Open[1].Disposed);
        a.End();
        Assert.False(b.TryBegin(() => { }));
        Assert.False(await b.OpenAsync(sessions, request with { ThreadId = 2 }, _ => { }, _ => Task.CompletedTask, default));
        Assert.True(sessions.Open[2].Disposed);
    }

    [Fact]
    public async Task One_limit_holds_for_all_projects()
    {
        var runner = new AgentRunner(() => 2);
        await using var a = await new Fixture { Runner = runner }.OpenAsync();
        await using var b = await new Fixture { Runner = runner }.OpenAsync();
        await a.Start(); await a.Start(); await a.Start();
        await a.Running(1); await a.Running(2);
        await a.Reaches(3, ThreadState.Queued);
        await b.Start();
        await b.Reaches(1, ThreadState.Queued);
        Assert.Equal(2, runner.Busy);
        a.Sessions.Open[1].Finish("done"); // a has waited longer.
        await a.Running(3);
        Assert.Equal(ThreadState.Queued, b.Store.GetThread(1).State);
        await a.Host.DisposeAsync(); // Its places are free again.
        await b.Running(1);
        Assert.Equal(1, runner.Busy);
    }
}
