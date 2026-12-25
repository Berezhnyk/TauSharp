/// <summary>Remembers the state of the working tree before each prompt, and offers to restore it when you go back in the session tree.</summary>
public class GitCheckpoint : IExtension
{
    public Task InitializeAsync(IExtensionApi tau)
    {
        async Task<string?> Git(string cwd, params string[] args) { var r = await tau.ExecAsync("git", args, cwd); return r.ExitCode == 0 ? r.Stdout.Trim() : null; }

        tau.On<BeforeAgentStartEvent>(async (_, ctx) =>
        {
            // "stash create" makes a commit without touching the working tree. It prints nothing when there are no changes.
            var commit = await Git(ctx.Cwd, "stash", "create");
            if (commit is "") commit = await Git(ctx.Cwd, "rev-parse", "HEAD");
            if (commit is { Length: > 0 }) tau.AppendEntry("git-checkpoint", commit);
        });
        tau.On<SessionTreeEvent>(async (_, ctx) =>
        {
            var last = ctx.Session.GetBranch().LastOrDefault(e => (string?)e["customType"] == "git-checkpoint");
            if ((string?)last?["data"] is not { } commit || !ctx.HasUI) return;
            if (!await ctx.UI.ConfirmAsync("Restore files?", "Set tracked files to how they were at this point. Changes made since then are lost.")) return;
            ctx.UI.Notify(await Git(ctx.Cwd, "restore", "--source", commit, "--", ".") is null ? "git could not restore the files" : "Files restored");
        });
        return Task.CompletedTask;
    }
}
