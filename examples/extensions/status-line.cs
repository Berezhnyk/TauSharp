using System.Diagnostics;

/// <summary>Shows in the footer how long the agent has been working, and rings the terminal's bell when it is done.</summary>
public class StatusLine : IExtension
{
    public Task InitializeAsync(IExtensionApi tau)
    {
        var watch = new Stopwatch(); var turns = 0;
        tau.On<AgentStartEvent>((_, ctx) => { if (!watch.IsRunning) { watch.Restart(); turns = 0; } return Task.CompletedTask; });
        tau.On<TurnStartEvent>((_, ctx) => { ctx.UI.SetStatus("time", ctx.UI.Theme.Fg("accent", $"turn {++turns}, {watch.Elapsed.TotalSeconds:0} s")); return Task.CompletedTask; });
        tau.On<AgentSettledEvent>((e, ctx) =>
        {
            watch.Stop();
            ctx.UI.SetStatus("time", $"{turns} turns in {watch.Elapsed.TotalSeconds:0} s");
            if (!e.Aborted && watch.Elapsed > TimeSpan.FromSeconds(20)) ctx.UI.Terminal?.Tui.Terminal.Write("\a");
            return Task.CompletedTask;
        });
        return Task.CompletedTask;
    }
}
