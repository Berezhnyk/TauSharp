/// <summary><c>/plan</c> lets the agent only read until you turn it off, with <c>--plan</c> from the start.</summary>
public class PlanMode : IExtension
{
    static readonly string[] ReadOnly = ["read", "grep", "find", "ls"];

    public Task InitializeAsync(IExtensionApi tau)
    {
        IReadOnlyList<string>? before = null;
        void Set(IExtensionContext ctx, bool on)
        {
            if (on == before is not null) return;
            if (on) { before = tau.GetActiveTools(); tau.SetActiveTools(ReadOnly.Intersect(tau.GetAllTools().Select(t => t.Definition.Name))); }
            else { tau.SetActiveTools(before!); before = null; }
            ctx.UI.SetStatus("plan", on ? ctx.UI.Theme.Fg("warning", "plan mode") : null);
        }

        tau.RegisterFlag("plan", FlagType.Boolean, "Start in plan mode: the agent can only read");
        tau.RegisterCommand("plan", new() { Description = "Turn plan mode on or off", Handler = (_, ctx) => { Set(ctx, before is null); ctx.UI.Notify(before is null ? "The agent can change files again" : "The agent can only read"); return Task.CompletedTask; } });
        tau.On<SessionStartEvent>((_, ctx) => { if (tau.GetFlag("plan") is true) Set(ctx, true); return Task.CompletedTask; });
        tau.On<BeforeAgentStartEvent>((e, _) =>
        {
            if (before is not null) e.SystemPrompt.Sections["plan-mode"] = "You can only read now. Study the code and answer with a numbered plan. Do not try to change anything.";
            return Task.CompletedTask;
        });
        return Task.CompletedTask;
    }
}
