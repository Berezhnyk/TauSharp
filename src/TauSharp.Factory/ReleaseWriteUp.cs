using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TauSharp.Projects;

namespace TauSharp.Factory;

/// <summary>
/// The workflow <c>release-write-up</c>: gets a version, and makes a blog post and short posts whose claims a second agent
/// has compared with the code. It publishes nothing.
/// </summary>
public static partial class ReleaseWriteUp
{
    public const string Name = "release-write-up";
    private const string Collect = "release-facts", Pack = "release-pack", Facts = "facts.md", Checks = "checks.md", Report = "report.md";
    /// <summary>Title and body as dev.to and Reddit allow, in characters, and the words below the title that the writers are told to keep to.</summary>
    private static readonly (string File, int? Title, int? Body, int Words)[] Texts = [("blog.md", null, null, 900), ("devto.md", 128, null, 500), ("reddit.md", 300, 40_000, 150)];
    private static readonly string[] TextNames = [.. Texts.Select(t => t.File)];
    private static readonly string[] Changelogs = ["CHANGELOG.md", "docs/CHANGELOG.md", "HISTORY.md"];

    public static Workflow Workflow { get; } = new(Name, $"{Name} <version>", "Blog post and short posts about a release, checked against the code", PlanAsync);

    /// <param name="http">Checks links. Null creates one that connects only to public addresses.</param>
    /// <param name="proxy">For the links. Null uses the proxy of the system.</param>
    public static IReadOnlyList<CodeStep> CodeSteps(HttpClient? http = null, string? proxy = null)
    {
        var client = new Lazy<HttpClient>(() => http ?? CreateClient(proxy is null ? HttpClient.DefaultProxy : new WebProxy(proxy)));
        return [new(Collect, CollectAsync), new(Pack, (c, ct) => PackAsync(c, client.Value, ct))];
    }

    private static async Task<JobPlan> PlanAsync(WorkflowRequest request, CancellationToken ct)
    {
        var version = request.Arguments.Trim();
        if (!VersionPattern().IsMatch(version)) throw new FactoryException($"Give a version that has a tag, such as /factory run {Name} 1.2.0");
        version = version.TrimStart('v');
        if ((await Command.RunAsync("git", ["rev-parse", "--show-toplevel"], request.Directory, ct: ct)).Code != 0) throw new FactoryException($"{request.Directory} is not in a git repository. Start the write-up in the folder of the project.");
        string? tag = null;
        foreach (var t in new[] { $"v{version}", version })
            if ((await Command.RunAsync("git", ["rev-parse", "--verify", "--quiet", $"refs/tags/{t}^{{commit}}"], request.Directory, ct: ct)).Code == 0) { tag = t; break; }
        if (tag is null) throw new FactoryException($"There is no tag v{version} here. If the release is new, run git fetch --tags first.");
        // Previews have a dash in their version. They are not what people updated from.
        var (code, before, _) = await Command.RunAsync("git", ["describe", "--tags", "--abbrev=0", "--exclude", "*-*", $"refs/tags/{tag}^"], request.Directory, ct: ct);
        var previous = code == 0 ? before.Trim() : null;

        const string rules = """
            Write for people who build software. Say what changed for them and why it matters, with the facts from facts.md and what you check in the code. Use plain words and short sentences. No superlatives, no marketing language, no invented numbers, quotes, users or plans. Leave out internal work that nobody notices. Give links as full https addresses, and only to pages that you know exist.
            """;
        StepPlan Agent(string name, string[] needs, string[] files, string task) => new() { Name = name, Needs = needs, Files = files, StartFrom = tag, Task = task };
        return new()
        {
            Title = $"Write up release {version}",
            // Each call counts its whole conversation again. A small release took more than 5 million with a local model.
            Limits = new() { UnpricedTokens = 20_000_000 },
            Steps =
            [
                new() { Name = "collect", Kind = Collect, TimeLimit = TimeSpan.FromMinutes(5), Input = new() { ["version"] = version, ["tag"] = tag, ["previous"] = previous } },
                Agent("blog", ["collect"], ["blog.md"], $"""
                    Draft a blog post about release {version} of this project, as blog.md. Start with one line "# Title", then the text, 400 to 900 words.
                    {rules}
                    Lead with the change that matters most to users. Show how to use it, with commands or code that you have checked against the code.
                    """),
                Agent("short", ["collect"], ["devto.md", "reddit.md"], $"""
                    Draft two short texts about release {version} of this project. Each starts with one line "# Title".
                    - devto.md, for dev.to: 200 to 500 words, title at most 128 characters. Say in one line at the end that AI helped to write it, because dev.to asks for that.
                    - reddit.md, for Reddit: at most 150 words, title at most 300 characters. Plain facts, what it is for and what it can't do yet. Many communities there refuse texts written by AI, so this is material that a person rewrites: no greeting, no call to action.
                    {rules}
                    """),
                Agent("check", ["collect", "blog", "short"], [Checks], $"""
                    Three texts about release {version} are in your files: blog.md, devto.md and reddit.md. You did not write them. Find what is wrong in them; don't improve their style and don't change them.
                    Go through every claim: what the software does, commands, options, names, numbers, versions, platforms, limits, and what is new in this release instead of older. Compare each one with the code, the documentation and facts.md. The code wins over the documentation. Search for the place and read only the lines around it, not whole files. A claim that you can't confirm counts as an error.
                    Write checks.md: first a list of the errors, each with the file, the exact sentence, what is true, and where you saw that (file and line). Then a list of the claims you confirmed, each with its place. If there are no errors, say so. The result of the step is the number of errors and the worst one.
                    """),
                Agent("fix", ["blog", "short", "check"], TextNames, $"""
                    Correct three texts about release {version}: blog.md, devto.md and reddit.md, following checks.md. Deliver all three, also those without errors.
                    Correct every listed error, or delete the sentence. If you are sure from the code that checks.md itself is wrong, leave the sentence, and say so in the result. Change nothing else, except what a correction makes necessary. Keep corrected sentences short and easy to read, and add no new claims. Below the title, blog.md may have at most 900 words, devto.md 500 and reddit.md 150. Count them, and shorten a text that is longer.
                    """),
                new() { Name = "pack", Kind = Pack, Needs = ["check", "fix"], TimeLimit = TimeSpan.FromMinutes(5) },
            ],
        };
    }

    // ---- Facts ----

    private static async Task<string> CollectAsync(CodeStepContext c, CancellationToken ct)
    {
        string version = (string)c.Step.Input!["version"]!, tag = (string)c.Step.Input["tag"]!;
        var previous = (string?)c.Step.Input["previous"];
        var root = (await Git(c.Job.Directory, ct, "rev-parse", "--show-toplevel")).Trim();
        var at = $"refs/tags/{tag}";
        var range = previous is null ? at : $"refs/tags/{previous}..{at}";

        var files = (await Git(root, ct, "ls-tree", "-r", "-z", "--name-only", at)).Split('\0');
        var changelog = files.FirstOrDefault(f => Changelogs.Contains(f, StringComparer.OrdinalIgnoreCase));
        // Some projects name the section only after the release.
        var section = changelog is not null && await Git(root, ct, "show", $"{at}:{changelog}") is var log ? Section(log, version) ?? Section(log, "Unreleased") : null;
        var changes = (await Git(root, ct, "log", "--first-parent", "--no-show-signature", "--format=%s%x1f%b%x1e", range)).Split('\x1e', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(e => e.Split('\x1f')).Select(e => Change(e[0].Trim(), e.ElementAtOrDefault(1)?.Trim() ?? "")).ToArray();
        // Without an earlier release everything is new, and no comparison says anything.
        var docs = previous is null ? "" : await Git(root, ct, "diff", "--no-color", "--no-ext-diff", "--no-textconv", $"refs/tags/{previous}", at, "--", "*.md", $":(exclude){changelog ?? "CHANGELOG.md"}");
        var size = previous is null ? "" : await Git(root, ct, "diff", "--no-color", "--no-ext-diff", "--dirstat=files,3", $"refs/tags/{previous}", at);

        var text = new StringBuilder($"# Facts about release {version}\n\nTag: {tag}\nReleased: {(await Git(root, ct, "log", "-1", "--no-show-signature", "--format=%cs", at)).Trim()}\nRelease before: {previous ?? "none"}\n");
        text.Append($"\n## Changelog\n\n{section ?? "There is no entry for this version."}\n");
        text.Append($"\n## Merged changes\n\n{(changes.Length == 0 ? "None." : string.Join('\n', changes))}\n");
        if (size.Trim().Length > 0) text.Append($"\n## Changed folders\n\n{size.Trim('\n')}\n");
        text.Append($"\n## Changed documentation\n\n{(docs.Length == 0 ? "None." : docs.Length > 100_000 ? $"{Text.Cut(docs, 100_000)}\n\nThe rest is left out. See git diff {previous} {tag}." : docs)}\n");
        await File.WriteAllTextAsync(Path.Combine(c.Output, Facts), text.ToString(), ct);
        return $"{(section is null ? "No changelog entry" : "Changelog entry")}, {changes.Length} merged change{(changes.Length == 1 ? "" : "s")} since {previous ?? "the start"}";
    }

    /// <summary>A merge commit of GitHub has the title of the pull request in its body.</summary>
    private static string Change(string subject, string body) =>
        MergePattern().Match(subject) is { Success: true } m && body.Length > 0 ? $"- {body.Split('\n')[0].Trim()} (#{m.Groups[1].Value})" : $"- {subject}";

    internal static string? Section(string changelog, string version)
    {
        var lines = changelog.ReplaceLineEndings("\n").Split('\n');
        var start = Array.FindIndex(lines, l => l.StartsWith("## ", StringComparison.Ordinal) && Regex.IsMatch(l, $@"(?<![\w.])v?{Regex.Escape(version)}(?![\w.-])", RegexOptions.IgnoreCase));
        if (start < 0) return null;
        var text = string.Join('\n', lines.Skip(start + 1).TakeWhile(l => !l.StartsWith("## ", StringComparison.Ordinal))).Trim();
        return text.Length > 0 ? text : null;
    }

    private static async Task<string> Git(string directory, CancellationToken ct, params string[] args)
    {
        var (code, output, error) = await Command.RunAsync("git", args, directory, ct: ct);
        return code == 0 ? output : throw new FactoryException($"git {args[0]} failed: {error.Trim()}");
    }

    // ---- Checks that need no model ----

    private static async Task<string> PackAsync(CodeStepContext c, HttpClient http, CancellationToken ct)
    {
        var problems = new List<string>();
        var links = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (name, title, body, words) in Texts)
        {
            var text = (await File.ReadAllTextAsync(c.Inputs.First(i => i.Step == "fix" && Path.GetFileName(i.Path) == name).Path, ct)).ReplaceLineEndings("\n").Trim();
            await File.WriteAllTextAsync(Path.Combine(c.Output, name), text + "\n", ct);
            var parts = text.Split('\n', 2);
            if (!parts[0].StartsWith("# ", StringComparison.Ordinal)) problems.Add($"{name}: the first line is not a title");
            else if (parts[0].Length - 2 > title) problems.Add($"{name}: the title has {parts[0].Length - 2} characters, and {title} are allowed");
            var rest = parts.ElementAtOrDefault(1)?.Trim() ?? "";
            if (rest.Length == 0) problems.Add($"{name}: there is no text below the title");
            if (rest.Length > body) problems.Add($"{name}: the text has {rest.Length} characters, and {body} are allowed");
            // Code blocks are no reading text.
            if (WordPattern().Count(BlockPattern().Replace(rest, "")) is var count && count > words) problems.Add($"{name}: the text has {count} words, and {words} are allowed");
            foreach (var link in Links(text))
            {
                if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http" or "mailto")) problems.Add($"{name}: {link} is not a full address");
                else if (uri.Scheme != "mailto") (links.TryGetValue(link, out var used) ? used : links[link] = []).Add(name);
            }
        }
        // A few at once, and never the same one twice.
        var results = new System.Collections.Concurrent.ConcurrentBag<string>();
        await Parallel.ForEachAsync(links, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (l, stop) =>
        {
            if (await ProblemAsync(http, l.Key, stop) is { } p) results.Add($"{string.Join(", ", l.Value)}: {l.Key} {p}");
        });
        problems.AddRange(results.Order(StringComparer.Ordinal));
        File.Copy(c.Inputs.First(i => i.Step == "check").Path, Path.Combine(c.Output, Checks), true);
        await File.WriteAllTextAsync(Path.Combine(c.Output, Report), $"# Links and lengths\n\n{(problems.Count == 0 ? $"No problems. {links.Count} links work." : string.Join('\n', problems.Select(p => $"- {p}")))}\n", ct);
        return $"{Texts.Length} texts in {c.Output}. {(problems.Count == 0 ? "Links and lengths are fine" : $"{problems.Count} problem{(problems.Count == 1 ? "" : "s")} in {Report}, first: {problems[0]}")}. Nothing was published.";
    }

    internal static IEnumerable<string> Links(string markdown)
    {
        var prose = CodePattern().Replace(markdown, "");
        return MarkdownLink().Matches(prose).Select(m => m.Groups[1].Value)
            .Concat(BareLink().Matches(MarkdownLink().Replace(prose, "")).Select(m => m.Value.TrimEnd('.', ',', ';', ':', '!', '?', '*', '_'))).Distinct(StringComparer.Ordinal);
    }

    private static async Task<string?> ProblemAsync(HttpClient http, string link, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, link);
            request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (compatible; link check)");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            return (int)response.StatusCode switch
            {
                < 400 => null,
                404 or 410 => "does not exist",
                // These often mean only that the site refuses programs.
                401 or 403 or 429 => $"could not be checked ({(int)response.StatusCode})",
                var code => $"answers with the error {code}",
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return "does not answer"; }
        catch (HttpRequestException e) { return $"can't be reached: {e.GetBaseException().Message}"; }
    }

    /// <summary>A model wrote the links, so they must not reach into the person's network.</summary>
    private static HttpClient CreateClient(IWebProxy proxy)
    {
        // The person has chosen the proxy, so its own address may be private.
        var proxies = new[] { "http://example.com", "https://example.com" }.Select(u => proxy.GetProxy(new(u))).OfType<Uri>().Where(p => p.Host != "example.com").Select(p => (p.Host, p.Port)).ToHashSet();
        return new(new PublicLinks(new SocketsHttpHandler
        {
            Proxy = proxy,
            ConnectCallback = async (c, ct) =>
            {
                var addresses = (await Dns.GetHostAddressesAsync(c.DnsEndPoint.Host, ct)).Where(a => proxies.Contains((c.DnsEndPoint.Host, c.DnsEndPoint.Port)) || IsPublic(a)).ToArray();
                if (addresses.Length == 0) throw new HttpRequestException("it is not a public address");
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try { await socket.ConnectAsync(addresses, c.DnsEndPoint.Port, ct); return new NetworkStream(socket, ownsSocket: true); }
                catch { socket.Dispose(); throw; }
            },
        }));
    }

    /// <summary>A proxy would open these itself.</summary>
    private sealed class PublicLinks(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            request.RequestUri is { IsLoopback: false } u && (!IPAddress.TryParse(u.Host.Trim('[', ']'), out var a) || IsPublic(a)) ? base.SendAsync(request, ct) : throw new HttpRequestException("it is not a public address");
    }

    internal static bool IsPublic(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (IPAddress.IsLoopback(a) || a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any)) return false;
        if (a.AddressFamily == AddressFamily.InterNetworkV6) return !(a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || a.IsIPv6UniqueLocal || a.IsIPv6Multicast);
        var b = a.GetAddressBytes();
        return !(b[0] is 0 or 10 or >= 224 || (b[0] == 172 && b[1] is >= 16 and < 32) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and < 128));
    }

    [GeneratedRegex(@"^v?\d[\w.+-]*$")] private static partial Regex VersionPattern();
    [GeneratedRegex(@"^Merge pull request #(\d+) ")] private static partial Regex MergePattern();
    [GeneratedRegex(@"^(```|~~~).*?^\1[^\n]*$|`[^`\n]*`", RegexOptions.Multiline | RegexOptions.Singleline)] private static partial Regex CodePattern();
    [GeneratedRegex(@"^(```|~~~).*?^\1[^\n]*$", RegexOptions.Multiline | RegexOptions.Singleline)] private static partial Regex BlockPattern();
    [GeneratedRegex(@"\S*\w\S*")] private static partial Regex WordPattern();
    [GeneratedRegex(@"\]\(\s*<?((?:[^\s()<>]|\([^\s()]*\))+)>?[^)]*\)")] private static partial Regex MarkdownLink();
    [GeneratedRegex(@"https?://(?:[^\s<>""'()\]]|\([^\s()]*\))+")] private static partial Regex BareLink();
}
