using System.Globalization;
using System.Text;

namespace TauSharp.Projects;

/// <summary>Plain-text views, shared by commands, tools and the overview widget.</summary>
public static class ProjectView
{
    private static readonly (ThreadState[] States, string Title, string Mark)[] Groups =
    [
        ([ThreadState.WaitingOnYou, ThreadState.Failed, ThreadState.Interrupted], "Waiting on you", "!"),
        ([ThreadState.ReadyForReview], "Ready for review", "◆"),
        ([ThreadState.Working], "Working", "●"),
        ([ThreadState.Queued], "Queued", "…"),
        ([ThreadState.Suggested], "Suggested", "?"),
        ([ThreadState.Idle], "Idle", "○"),
        ([ThreadState.Resolved], "Resolved", "✓"),
    ];

    public static string Threads(ProjectStore store, Func<int, string?> activity, bool resolved)
    {
        var threads = store.ListThreads();
        var sb = new StringBuilder();
        foreach (var (states, title, mark) in Groups)
        {
            if (states[0] == ThreadState.Resolved && !resolved) continue;
            var group = threads.Where(t => states.Contains(t.State)).OrderByDescending(t => t.UpdatedAt).ToList();
            if (group.Count == 0) continue;
            sb.AppendLine(title);
            foreach (var t in group) sb.AppendLine($"  {mark} {t.Label}{Detail(t, activity(t.Id))}");
        }
        var hidden = resolved ? 0 : threads.Count(t => t.State == ThreadState.Resolved);
        if (sb.Length == 0) sb.AppendLine("No open threads.");
        if (hidden > 0) sb.AppendLine($"{hidden} resolved.");
        return sb.ToString().TrimEnd();
    }

    private static string Detail(ProjectThread t, string? activity)
    {
        var s = t.State switch
        {
            ThreadState.WaitingOnYou => t.Decisions.FirstOrDefault()?.Question ?? t.Report?.Summary,
            ThreadState.Failed => t.Error,
            ThreadState.Interrupted => "interrupted",
            ThreadState.Working => t.Steps.FirstOrDefault(x => x.Status == "doing")?.Text ?? activity,
            ThreadState.Idle when t.Stopped => "stopped",
            ThreadState.ReadyForReview => t.PullRequest?.Url ?? t.Report?.Summary,
            _ => null,
        };
        return s is null ? "" : $": {Text.OneLine(s, 100)}";
    }

    public static string Thread(ProjectStore store, int id, int messages, Func<int, string?> activity)
    {
        var t = store.GetThread(id);
        var sb = new StringBuilder($"{t.Label} [{Name(t.State)}]\n");
        sb.AppendLine($"Directory: {t.Workspace ?? t.Directory}{(t.Branch is null ? "" : $" (branch {t.Branch})")}");
        if (t.PullRequest is { } pr) sb.AppendLine($"Pull request: {pr.Url}{(pr.LastChecks is null ? "" : $" ({pr.LastState?.ToLowerInvariant()}, checks {pr.LastChecks})")}");
        if (t.Usage is { } u) sb.AppendLine($"Usage: {u.Total:N0} tokens, {Money(u.Cost)}");
        if (t.Error is not null) sb.AppendLine($"Error: {t.Error}");
        if (t.State == ThreadState.Working && activity(id) is { } now) sb.AppendLine($"Now: {now}{Quiet(store.ReadPulse(id))}");
        foreach (var s in t.Steps) sb.AppendLine($"  {s.Status switch { "done" => "✓", "doing" => "●", _ => "○" }} {s.Text}");
        foreach (var d in t.Decisions)
        {
            sb.AppendLine($"Question: {d.Question}");
            for (var i = 0; i < d.Options.Count; i++) sb.AppendLine($"  {i + 1}. {d.Options[i]}{(d.Recommended == i ? " (recommended)" : "")}");
        }
        foreach (var m in store.ReadTranscript(id, messages))
            sb.AppendLine($"\n[{m.At.ToLocalTime():MM-dd HH:mm}] {(m.From is Author.Thread or Author.Outside ? m.FromName ?? "this thread" : m.From.ToString().ToLowerInvariant())}:\n{Text.Cut(m.Text, 4000)}");
        return sb.ToString().TrimEnd();
    }

    private static string Quiet(ThreadPulse? pulse) =>
        pulse is not null && DateTimeOffset.UtcNow - pulse.LastAt is { TotalMinutes: >= 2 } quiet ? $" (nothing new for {(int)quiet.TotalMinutes} min)" : "";

    public static string Schedules(ProjectStore store) => store.Schedules.Count == 0 ? "No scheduled tasks."
        : string.Join('\n', store.Schedules.Select(s => $"{s.Id}. {s.Title} ({s.Cron}){(s.Enabled ? "" : " [off]")}: {Text.OneLine(s.Task, 120)}"));

    /// <summary>An amount in US dollars. Amounts under a cent keep two digits, so that they do not look like nothing.</summary>
    public static string Money(decimal amount) => amount switch
    {
        0 => "$0",
        < 0.0001m => "under $0.0001",
        < 0.001m => "$" + amount.ToString("0.00000", CultureInfo.InvariantCulture),
        < 0.01m => "$" + amount.ToString("0.0000", CultureInfo.InvariantCulture),
        _ => "$" + amount.ToString("0.00", CultureInfo.InvariantCulture),
    };

    public static string Usage(ProjectStore store)
    {
        var threads = store.ListThreads().Where(t => t.Usage is not null).OrderByDescending(t => t.Usage!.Cost).ThenByDescending(t => t.Usage!.Total).ToList();
        if (threads.Count == 0) return "No usage recorded yet.";
        return string.Join('\n', threads.Select(t => $"{t.Usage!.Total,12:N0} tokens  {Money(t.Usage.Cost),9}  {t.Label}")
            .Append($"{threads.Sum(t => t.Usage!.Total),12:N0} tokens  {Money(threads.Sum(t => t.Usage!.Cost)),9}  all threads"));
    }

    /// <summary>A few lines for a widget beside the editor.</summary>
    public static IReadOnlyList<string> Widget(ProjectStore store, Func<int, string?> activity, int max = 6)
    {
        var p = store.Project;
        var open = store.ListThreads().Where(t => t.State is not (ThreadState.Resolved or ThreadState.Idle)).ToList();
        var lines = new List<string> { $"{p.Name}{(p.Paused ? " (paused)" : "")}" };
        var sorted = Groups.SelectMany(g => open.Where(t => g.States.Contains(t.State)).Select(t => $"{g.Mark} {t.Label}{Detail(t, activity(t.Id))}")).ToList();
        lines.AddRange(sorted.Take(max));
        if (sorted.Count > max) lines.Add($"and {sorted.Count - max} more, see /project");
        return lines;
    }

    public static string Name(ThreadState s) => s switch
    {
        ThreadState.WaitingOnYou => "waiting on you",
        ThreadState.ReadyForReview => "ready for review",
        _ => s.ToString().ToLowerInvariant(),
    };
}
