using System.Globalization;
using System.Text;
using TauSharp.Projects;

namespace TauSharp.Factory;

/// <summary>Jobs as text, for every kind of conversation.</summary>
public static class JobView
{
    public static string List(IReadOnlyList<Job> jobs) => jobs.Count == 0 ? "No jobs yet. /factory run starts one."
        : string.Join('\n', jobs.OrderByDescending(j => j.Id).Select(j => $"{Mark(j.State)} {j.Id}  {j.Title} [{Name(j.State)}]{(j.Open.FirstOrDefault() is { } q ? $": {Text.OneLine(q.Text, 100)}" : "")}"));

    /// <summary>A few lines that fit above the editor.</summary>
    public static IReadOnlyList<string> Widget(IEnumerable<Job> jobs)
    {
        var lines = new List<string>();
        foreach (var j in jobs)
        {
            lines.Add($"Job {j.Id}: {j.Title} ({j.Steps.Count(s => s.State == StepState.Succeeded)} of {j.Steps.Count} steps)");
            foreach (var s in j.Steps.Where(s => s.State is StepState.Running or StepState.NeedsYou)) lines.Add($"  {Mark(s.State)} {s.Name}: {Detail(j, s)}");
            if (j.Open.FirstOrDefault(q => q.Step is null) is { } own) lines.Add($"  ? {Text.OneLine(own.Text, 100)}");
        }
        return lines;
    }

    public static string Details(Job job, IReadOnlyList<Artifact> files, IReadOnlyList<JobEvent> events)
    {
        var text = new StringBuilder($"Job {job.Id}: {job.Title} [{Name(job.State)}]\n");
        foreach (var s in job.Steps)
        {
            text.AppendLine($"{Mark(s.State)} {s.Name}{(Detail(job, s) is { Length: > 0 } d ? $": {d}" : "")}");
            foreach (var f in files.Where(f => f.Step == s.Name)) text.AppendLine($"    {f.Path}");
            // A worktree that stays holds work of the person's.
            if (events.LastOrDefault(e => e.Step == s.Name && s.Last?.Branch is { } b && e.Text.Contains(b, StringComparison.Ordinal)) is { } kept) text.AppendLine($"    {kept.Text}");
        }
        text.AppendLine($"Folder: {job.Directory}");
        text.AppendLine($"Used: {Money(job.Usage)} of {job.Allowed.Cost.ToString("$0.00", CultureInfo.InvariantCulture)}{(job.Rights.NoCloudModels ? ", without cloud models" : "")}");
        foreach (var q in job.Open) text.AppendLine().AppendLine(Question(job, q));
        return text.ToString().TrimEnd();
    }

    public static string Question(Job job, Question q)
    {
        var text = new StringBuilder($"Job {job.Id}{(q.Step is null ? "" : $", {q.Step}")} asks: {q.Text}");
        foreach (var (i, o) in q.Options.Index()) text.Append($"\n  {i + 1}. {o}");
        return text.Append($"\nAnswer with /factory answer {job.Id}{(job.Open.FirstOrDefault()?.Id == q.Id ? "" : $" #{q.Id}")} <{(q.Options.Count > 0 ? "number" : "text")}>").ToString();
    }

    private static string Detail(Job job, Step s) => Text.OneLine(s.State switch
    {
        StepState.Running => s.Activity ?? "working",
        StepState.NeedsYou => job.Open.FirstOrDefault(q => q.Step == s.Name)?.Text ?? "waiting for you",
        StepState.Succeeded => s.Last?.Result ?? "",
        StepState.Failed => s.Last?.Error ?? "failed",
        StepState.Ready when s.Failures > 0 => $"tries again soon, after: {s.Last?.Error}",
        StepState.Ready => "waits for a free place",
        StepState.Waiting => $"waits for {string.Join(", ", s.Plan.Needs)}",
        _ => Name(s.State),
    }, 200);

    private static string Money(ThreadUsage u) => u.Cost.ToString("$0.00", CultureInfo.InvariantCulture) + (u.UnpricedTokens > 0 ? string.Create(CultureInfo.InvariantCulture, $" and {u.UnpricedTokens:N0} tokens without a known price") : "");
    private static string Name(Enum state) => state.ToString() == "NeedsYou" ? "needs you" : state.ToString().ToLowerInvariant();
    private static string Mark(Enum state) => state.ToString() switch { "Succeeded" => "✓", "Running" => "●", "NeedsYou" => "?", "Failed" => "✗", "Cancelled" or "Skipped" => "–", _ => "…" };
}
