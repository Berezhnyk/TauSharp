using System.Diagnostics;

namespace TauSharp.Projects;

internal static class Command
{
    public static async Task<(int Code, string Out, string Error)> RunAsync(string file, IEnumerable<string> args, string? directory = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var start = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory ?? "",
        };
        foreach (var a in args) start.ArgumentList.Add(a);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        using var p = Process.Start(start)!;
        p.StandardInput.Close();
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? TimeSpan.FromMinutes(5));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            p.Kill(entireProcessTree: true);
            // Kill only asks; until the process is gone it can still hold files.
            await p.WaitForExitAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            return (-1, "", $"{file} did not finish in time.");
        }
        return (p.ExitCode, (await output).Trim(), (await error).Trim());
    }
}

public sealed record Workspace(string Directory, string? Branch, string? Repository);

/// <summary>Gives each thread its own copy of a git repository, so parallel threads don't collide.</summary>
public sealed class Worktrees(ProjectStore store)
{
    private readonly SemaphoreSlim _gate = new(1, 1); // git locks the repository while it adds a worktree.

    public async Task<Workspace> PrepareAsync(ProjectThread t)
    {
        if (t.Workspace is { } existing && Directory.Exists(existing)) return new(existing, t.Branch, t.Repository);
        if (!Directory.Exists(t.Directory)) throw new ProjectException($"The directory {t.Directory} does not exist.");
        if (t.Isolation == Isolation.Shared) return new(t.Directory, null, null);

        string top;
        try
        {
            var (code, output, _) = await Command.RunAsync("git", ["-C", t.Directory, "rev-parse", "--show-toplevel"]);
            var head = code == 0 ? (await Command.RunAsync("git", ["-C", t.Directory, "rev-parse", "--verify", "HEAD"])).Code : -1;
            if (code != 0 || head != 0)
            {
                if (t.Isolation == Isolation.Worktree) throw new ProjectException($"{t.Directory} is not in a git repository with a commit, so it can't have a worktree.");
                return new(t.Directory, null, null);
            }
            top = Path.GetFullPath(output);
        }
        catch (System.ComponentModel.Win32Exception) when (t.Isolation == Isolation.Auto) { return new(t.Directory, null, null); }

        await _gate.WaitAsync();
        try
        {
            var path = Path.Combine(store.WorktreesDirectory, t.Id.ToString());
            var branch = t.Branch ?? $"tausharp/{store.Id}-{t.Id}-{Text.Slug(t.Title, "thread")}";
            Directory.CreateDirectory(store.WorktreesDirectory);
            await Command.RunAsync("git", ["-C", top, "worktree", "prune"]);
            var known = (await Command.RunAsync("git", ["-C", top, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}"])).Code == 0;
            string[] args = known ? ["-C", top, "worktree", "add", path, branch] : ["-C", top, "worktree", "add", "-b", branch, path];
            var (code, _, error) = await Command.RunAsync("git", args);
            if (code != 0) throw new ProjectException($"git could not create a worktree: {error}");
            // show-toplevel resolves links, so ask git for the subdirectory instead of comparing paths.
            var prefix = (await Command.RunAsync("git", ["-C", t.Directory, "rev-parse", "--show-prefix"])).Out.TrimEnd('/');
            var directory = Path.GetFullPath(Path.Combine(path, prefix));
            return new(Directory.Exists(directory) ? directory : path, branch, top);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Removes a thread's worktree when that loses nothing. git refuses while there are uncommitted
    /// changes, and the branch goes only if it holds no commits of its own.
    /// </summary>
    public async Task<string?> ReleaseAsync(ProjectThread t)
    {
        if (t.Repository is not { } repository || t.Branch is not { } branch) return null;
        var path = Path.Combine(store.WorktreesDirectory, t.Id.ToString());
        if (!Directory.Exists(path)) return null;
        await _gate.WaitAsync();
        try
        {
            var (code, _, _) = await Command.RunAsync("git", ["-C", repository, "worktree", "remove", path]);
            if (code != 0) return $"The worktree {path} still has uncommitted changes, so it was kept.";
            var removed = (await Command.RunAsync("git", ["-C", repository, "branch", "-d", branch])).Code == 0;
            return removed ? null : $"The work is on branch {branch}.";
        }
        finally { _gate.Release(); }
    }

    /// <summary>Threads whose worktree has changes that no commit holds, so they are lost with it. One that can't be checked counts too.</summary>
    public static async Task<IReadOnlyList<ProjectThread>> UncommittedAsync(ProjectStore store)
    {
        var found = new List<ProjectThread>();
        foreach (var t in store.ListThreads())
        {
            var path = Path.Combine(store.WorktreesDirectory, t.Id.ToString());
            if (t.Repository is null || !Directory.Exists(path)) continue;
            try { if (await Command.RunAsync("git", ["-C", path, "status", "--porcelain"]) is not (0, "", _)) found.Add(t); }
            catch (System.ComponentModel.Win32Exception) { found.Add(t); }
        }
        return found;
    }

    /// <summary>Lets repositories forget worktrees that are gone, so that their branches can be checked out again.</summary>
    internal static async Task PruneAsync(IEnumerable<string> repositories)
    {
        foreach (var r in repositories.Where(Directory.Exists))
            try { await Command.RunAsync("git", ["-C", r, "worktree", "prune"]); }
            catch (System.ComponentModel.Win32Exception) { return; /* No git here. It prunes by itself later. */ }
    }
}
