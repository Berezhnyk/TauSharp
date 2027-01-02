using System.Net;
using TauSharp.Projects;

namespace TauSharp.Factory.Tests;

public class ReleaseWriteUpTests
{
    private sealed class Site : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(request.RequestUri!.AbsolutePath == "/gone" ? HttpStatusCode.NotFound : HttpStatusCode.OK));
    }

    private static async Task Git(string folder, params string[] args)
    {
        var (code, _, error) = await Command.RunAsync("git", ["-C", folder, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "gc.auto=0", "-c", "maintenance.auto=false", .. args]);
        Assert.True(code == 0, error);
    }

    [Fact]
    public async Task A_version_becomes_checked_texts()
    {
        await using var f = new Fixture();
        f.Code.AddRange(ReleaseWriteUp.CodeSteps(new HttpClient(new Site())));
        f.Open();
        async Task Commit(string changelog, string doc, params string[] message)
        {
            Directory.CreateDirectory(Path.Combine(f.Work, "docs"));
            File.WriteAllText(Path.Combine(f.Work, "docs", "changelog.md"), changelog);
            File.WriteAllText(Path.Combine(f.Work, "docs", "use.md"), doc);
            await Git(f.Work, "add", ".");
            await Git(f.Work, ["commit", "-q", .. message.SelectMany(m => new[] { "-m", m })]);
        }
        await Git(f.Work, "init", "-q");
        await Commit("# Log\n\n## 1.0.0\n\n- First\n", "Old way\n", "First");
        await Git(f.Work, "tag", "v1.0.0");
        await Commit("# Log\n\n## Unreleased\n\n- Soon\n\n## 1.0.0\n\n- First\n", "Old way\n", "Nothing yet");
        await Git(f.Work, "tag", "v1.1.0-preview.1");
        await Commit("# Log\n\n## 1.1.0\n\n- Faster start\n\n## 1.0.0\n\n- First\n", "New way\n", "Merge pull request #7 from a/b", "Start faster");
        await Git(f.Work, "tag", "v1.1.0");

        foreach (var wrong in new[] { "", "9.9.9", "--all", "1.0.0; rm" })
            await Assert.ThrowsAsync<FactoryException>(() => ReleaseWriteUp.Workflow.Plan(new(f.Work, wrong), default));

        var plan = await ReleaseWriteUp.Workflow.Plan(new(f.Work, "1.1.0"), default);
        var id = f.Client.Submit(f.Job() with { Plan = plan }).Id;
        var writers = new[] { await f.Agent(0), await f.Agent(1) }.OrderBy(a => a.Step).ToArray();
        var facts = File.ReadAllText(f.Client.Artifacts(f.Client.Get(id)).Single().Path);
        Assert.Contains("- Faster start", facts);
        Assert.Contains("- Start faster (#7)", facts);
        Assert.Contains("- Nothing yet", facts); // Since 1.0.0, not since the preview.
        Assert.Contains("+New way", facts);
        Assert.DoesNotContain("- First", facts);
        writers[0].Deliver("blog", ("blog.md", "# Blog\n\nSee [it](https://x.test/gone)."));
        writers[1].Deliver("short", ("devto.md", "# Dev\n\nText"), ("reddit.md", "# Red\n\nText"));
        var check = await f.Agent(2);
        Assert.Contains("blog.md (from blog)", check.Prompts.First());
        check.Deliver("1 error", ("checks.md", "- wrong"));
        var fix = await f.Agent(3);
        fix.Deliver("fixed", ("blog.md", "# Blog\n\nSee [it](https://x.test/gone) and https://x.test/ok."), ("devto.md", $"# {new string('a', 129)}\n\n[here](docs/use.md)"), ("reddit.md", $"# Red\n\n```\n{new string('b', 9)} code\n```\n{string.Join(' ', Enumerable.Repeat("word", 151))}"));
        var job = await f.Reaches(id, JobState.Succeeded);
        var packed = f.Client.Artifacts(job).Where(a => a.Step == "pack").ToDictionary(a => a.Name, a => File.ReadAllText(a.Path));
        Assert.Equal(["blog.md", "checks.md", "devto.md", "reddit.md", "report.md"], packed.Keys.Order());
        Assert.Contains("4 problems", job.Steps[^1].Last!.Result);
        Assert.Contains("blog.md: https://x.test/gone does not exist", packed["report.md"]);
        Assert.Contains("reddit.md: the text has 151 words, and 150 are allowed", packed["report.md"]);
        Assert.Contains("the title has 129 characters", packed["report.md"]);
        Assert.Contains("docs/use.md is not a full address", packed["report.md"]);
    }

    [Fact]
    public void Links_in_code_are_left_alone()
    {
        Assert.Equal(["https://a.test/x_(y)", "https://b.test/?q=1"], ReleaseWriteUp.Links("[a](https://a.test/x_(y)) https://b.test/?q=1, `https://c.test`\n```sh\ncurl http://localhost:1\n```\n"));
        Assert.Equal("- two", ReleaseWriteUp.Section("## 1.2.0-rc.1\n- one\n## [1.2.0] - 2026\n- two\n## 1.2\n- three", "1.2.0"));
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("140.82.121.3", true)]
    public void Only_public_addresses_are_checked(string address, bool expected) => Assert.Equal(expected, ReleaseWriteUp.IsPublic(IPAddress.Parse(address)));
}
