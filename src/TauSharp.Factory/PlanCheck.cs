using System.Text.RegularExpressions;

namespace TauSharp.Factory;

/// <summary>Every plan goes through this check, whoever wrote it.</summary>
public static partial class PlanCheck
{
    public const int MostSteps = 50;
    public const int MostRetries = 5;
    public static readonly TimeSpan LongestStep = TimeSpan.FromHours(6);
    public const decimal HighestCost = 1000;

    /// <exception cref="FactoryException">Names everything that is wrong.</exception>
    public static void Check(JobPlan plan, IReadOnlyCollection<string> codeSteps)
    {
        var wrong = new List<string>();
        if (string.IsNullOrWhiteSpace(plan.Title)) wrong.Add("The job has no title.");
        if (plan.Steps.Count is 0 or > MostSteps) wrong.Add($"A job has 1 to {MostSteps} steps, not {plan.Steps.Count}.");
        if (plan.Limits.Cost is <= 0 or > HighestCost) wrong.Add($"The cost limit must be above 0 and at most {HighestCost} dollars.");
        if (plan.Limits.UnpricedTokens <= 0) wrong.Add("The token limit must be above 0.");
        var names = new HashSet<string>();
        foreach (var s in plan.Steps)
        {
            if (!StepName().IsMatch(s.Name)) wrong.Add($"\"{s.Name}\" is not a step name: use up to 40 lower-case letters, digits and hyphens.");
            else if (!names.Add(s.Name)) wrong.Add($"Two steps are called {s.Name}.");
            if (s.IsAgent && string.IsNullOrWhiteSpace(s.Task)) wrong.Add($"{s.Name} has no task.");
            if (!s.IsAgent && !codeSteps.Contains(s.Kind)) wrong.Add($"{s.Name} has the unknown kind \"{s.Kind}\".");
            if (s.TimeLimit <= TimeSpan.Zero || s.TimeLimit > LongestStep) wrong.Add($"{s.Name} needs a time limit of at most {LongestStep.TotalHours:0} hours.");
            if (s.Retries is < 0 or > MostRetries) wrong.Add($"{s.Name} can be repeated at most {MostRetries} times.");
            foreach (var f in s.Files.Where(f => !IsFileName(f))) wrong.Add($"{s.Name}: \"{f}\" is not a plain file name.");
        }
        foreach (var s in plan.Steps)
            foreach (var need in s.Needs.Where(n => !names.Contains(n))) wrong.Add($"{s.Name} waits for {need}, which does not exist.");
        if (wrong.Count == 0 && Circle(plan.Steps) is { } circle) wrong.Add($"These steps wait for each other: {string.Join(", ", circle)}.");
        if (wrong.Count > 0) throw new FactoryException(string.Join("\n", wrong));
    }

    private static IReadOnlyList<string>? Circle(IReadOnlyList<StepPlan> steps)
    {
        var left = steps.ToDictionary(s => s.Name, s => s.Needs.ToHashSet());
        while (left.Where(s => s.Value.Count == 0).Select(s => s.Key).ToList() is { Count: > 0 } free)
        {
            foreach (var name in free) left.Remove(name);
            foreach (var needs in left.Values) needs.ExceptWith(free);
        }
        return left.Count == 0 ? null : [.. left.Keys];
    }

    /// <summary>A name without a folder that every system can store.</summary>
    internal static bool IsFileName(string name) => FileName().IsMatch(name) && !name.EndsWith('.') && !Reserved().IsMatch(name);

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}$")] private static partial Regex StepName();
    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9 _.-]{0,99}$")] private static partial Regex FileName();
    [GeneratedRegex(@"^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", RegexOptions.IgnoreCase)] private static partial Regex Reserved();
}
