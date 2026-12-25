using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TauSharp.Projects;

public sealed record PullRequestComment(string Id, string Author, string Association, string Body)
{
    /// <summary>Only people who can already push to the repository may wake an agent.</summary>
    public bool Trusted => Association is "OWNER" or "MEMBER" or "COLLABORATOR";
}

public sealed record PullRequestStatus(string State, string Checks, IReadOnlyList<string> FailedChecks, IReadOnlyList<PullRequestComment> Comments);

public interface IPullRequestSource
{
    Task<PullRequestStatus?> GetAsync(string url, CancellationToken ct);
}

/// <summary>Reads pull requests with the GitHub CLI, using the sign-in the person already has.</summary>
public sealed partial class GitHubCli(string executable = "gh") : IPullRequestSource
{
    [GeneratedRegex(@"^https://[\w.-]+/[\w.-]+/[\w.-]+/pull/\d+$")] public static partial Regex Url();

    public async Task<PullRequestStatus?> GetAsync(string url, CancellationToken ct)
    {
        if (!Url().IsMatch(url)) return null;
        try
        {
            var (code, output, _) = await Command.RunAsync(executable,
                ["pr", "view", url, "--json", "state,statusCheckRollup,comments,reviews"], timeout: TimeSpan.FromSeconds(60), ct: ct);
            return code == 0 ? Parse(output) : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or JsonException) { return null; }
    }

    internal static PullRequestStatus Parse(string json)
    {
        var root = JsonNode.Parse(json)!;
        var failed = new List<string>();
        var pending = false;
        var checks = root["statusCheckRollup"] as JsonArray ?? [];
        foreach (var c in checks)
        {
            // Check runs have a status and a conclusion; commit statuses have only a state.
            var result = (string?)c!["conclusion"] is { Length: > 0 } conclusion ? conclusion : (string?)c["state"] ?? "";
            if (result is "FAILURE" or "ERROR" or "TIMED_OUT" or "CANCELLED" or "ACTION_REQUIRED" or "STARTUP_FAILURE")
                failed.Add((string?)c["name"] ?? (string?)c["context"] ?? "check");
            else if (result is not ("SUCCESS" or "NEUTRAL" or "SKIPPED")) pending = true;
        }
        var state = pending ? "pending" : failed.Count > 0 ? "failed" : checks.Count > 0 ? "passed" : "none";
        var comments = new[] { "comments", "reviews" }.SelectMany(k => root[k] as JsonArray ?? [])
            .Select(c => new PullRequestComment((string?)c!["id"] ?? "", (string?)c["author"]?["login"] ?? "", (string?)c["authorAssociation"] ?? "", (string?)c["body"] ?? ""))
            .Where(c => c.Id.Length > 0 && c.Body.Length > 0).ToList();
        return new((string?)root["state"] ?? "", state, failed, comments);
    }
}
