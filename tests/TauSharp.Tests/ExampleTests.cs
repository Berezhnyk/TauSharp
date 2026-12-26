using System.Runtime.CompilerServices;

namespace TauSharp.Tests;

/// <summary>The examples are documentation, so they must compile, load and do what they say.</summary>
public sealed class ExampleTests : IDisposable
{
    static readonly string Root = Path.GetFullPath("../../examples/extensions", Here());
    static string Here([CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;
    static readonly string Cache = Directory.CreateTempSubdirectory("tausharp-examples-").FullName;
    static readonly ExtensionLoader Loader = new(Cache);
    public void Dispose() { }

    static IReadOnlyList<ExtensionFactory> Load(string name) => Loader.Load(Path.Combine(Root, name + ".cs"), new("test"));
    public static TheoryData<string> Names => [.. Directory.GetFiles(Root, "*.cs").Select(f => Path.GetFileNameWithoutExtension(f)!).Order()];

    [Theory, MemberData(nameof(Names))]
    public async Task Loads_and_starts(string name)
    {
        await using var h = await Harness.StartAsync(extensions: Load(name));
        h.Model.Reply("fine");
        Assert.Equal("fine", await h.AskAsync("hi"));
        Assert.Empty(h.Events.OfType<NoticeEvent>().Where(e => e.Level == NotifyLevel.Error).Select(e => e.Message));
    }

    [Fact]
    public async Task Hello_answers()
    {
        await using var h = await Harness.StartAsync(extensions: Load("hello"));
        h.Model.Call("hello", new() { ["name"] = "Ada" }).Reply("done");
        await h.AskAsync("greet");
        Assert.Equal("Hello, Ada!", h.Session.Messages.OfType<ToolResultMessage>().Single().Content.PlainText());
    }

    [Theory]
    [InlineData("permission-gate", "bash", "command", "rm -rf build", true), InlineData("permission-gate", "bash", "command", "echo rm", false)]
    [InlineData("protected-paths", "write", "path", "sub/.env", true), InlineData("protected-paths", "write", "path", ".git/config", true), InlineData("protected-paths", "write", "path", "env.txt", false)]
    public async Task Gates_block(string example, string tool, string argument, string value, bool blocked)
    {
        await using var h = await Harness.StartAsync(extensions: Load(example));
        var args = new JsonObject { [argument] = value }; if (tool == "write") args["content"] = "x";
        h.Model.Call(tool, args).Reply("done");
        await h.AskAsync("go");
        Assert.Equal(blocked, h.Session.Messages.OfType<ToolResultMessage>().Single().IsError);
        Assert.Equal(tool == "write" && !blocked, File.Exists(Path.Combine(h.Cwd, value)));
    }

    [Fact]
    public async Task Settings_page_shows_what_is_stored()
    {
        await using var h = await Harness.StartAsync(extensions: Load("settings-page"));
        var page = h.Session.Extensions.SettingsPages.Single();
        Assert.Equal("Greeting", page.Page.Title);
        T Field<T>(string id) where T : SettingsField => (T)page.Read().Single(f => f.Id == id);
        await Field<TextField>("name").Save("Ada", default);
        await Field<ChoiceField>("language").Save("de", default);
        Assert.Equal("Hallo Ada!", await Field<ButtonField>("test").Run(default));
        await Assert.ThrowsAnyAsync<Exception>(() => Field<TextField>("name").Save(new('a', 41), default));
        await Field<ToggleField>("on").Save(false, default);
        Assert.Equal(["on"], page.Read().Select(f => f.Id));
    }

    [Fact]
    public async Task Todo_list_survives_a_reload()
    {
        await using var h = await Harness.StartAsync(extensions: Load("todo"));
        h.Model.Call("todo", new() { ["action"] = "add", ["text"] = "write tests" }).Call("todo", new() { ["action"] = "toggle", ["number"] = 1 }).Reply("done");
        await h.AskAsync("plan");
        await h.Runtime.ReloadAsync();
        h.Model.Call("todo", new() { ["action"] = "list" }).Reply("done");
        await h.AskAsync("show");
        Assert.Equal("1. [x] write tests", h.Session.Messages.OfType<ToolResultMessage>().Last().Content.PlainText());
    }

    [Fact]
    public async Task Plan_mode_takes_tools_away()
    {
        await using var h = await Harness.StartAsync(extensions: Load("plan-mode"));
        await h.Session.PromptAsync("/plan");
        h.Model.Call("write", new() { ["path"] = "a.txt", ["content"] = "x" }).Reply("done");
        await h.AskAsync("change it");
        Assert.False(File.Exists(Path.Combine(h.Cwd, "a.txt")));
        await h.Session.PromptAsync("/plan");
        h.Model.Call("write", new() { ["path"] = "a.txt", ["content"] = "x" }).Reply("done");
        await h.AskAsync("change it");
        Assert.True(File.Exists(Path.Combine(h.Cwd, "a.txt")));
    }

    [Fact]
    public async Task Input_is_rewritten()
    {
        await using var h = await Harness.StartAsync(extensions: Load("input-shortcuts"));
        h.Model.Reply("ok");
        await h.AskAsync("? why");
        Assert.EndsWith("sentences: why", h.Session.Messages.OfType<UserMessage>().Single().Content.PlainText());
    }

    [Fact]
    public async Task Subagent_returns_its_answer()
    {
        await using var h = await Harness.StartAsync(extensions: Load("subagent"));
        h.Model.Call("subagent", new() { ["task"] = "count files" }).Reply("There are 3").Reply("done");
        await h.AskAsync("go");
        Assert.Equal("There are 3", h.Session.Messages.OfType<ToolResultMessage>().Single().Content.PlainText());
    }

    [Fact]
    public async Task Router_picks_a_real_model()
    {
        await using var h = await Harness.StartAsync(extensions: Load("router"));
        await h.Session.SetModelAsync(h.Runtime.Services.Models.Find("router", "auto")!);
        h.Model.Reply("routed");
        Assert.Equal("routed", await h.AskAsync("hi"));
    }

    [Fact]
    public async Task Compaction_uses_the_configured_model()
    {
        await using var h = await Harness.StartAsync("""{"summaryModel":"faux/faux-2","compaction":{"keepRecentTokens":1}}""", Load("custom-compaction"));
        h.Model.Reply("one").Reply("two");
        await h.AskAsync("first"); await h.AskAsync("second");
        h.Model.Reply("SUMMARY");
        Assert.StartsWith("SUMMARY", (await h.Session.CompactAsync(null)).Summary);
    }
}
