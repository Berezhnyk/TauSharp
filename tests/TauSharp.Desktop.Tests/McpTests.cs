using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using TauSharp.CodingAgent;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;
using TauSharp.Desktop.Views;
using TauSharp.Mcp;
using TauSharp.Mcp.Tests;

namespace TauSharp.Desktop.Tests;

/// <summary>Settings > MCP servers, with real servers over stdio and HTTP.</summary>
public sealed class McpTests
{
    private static readonly string Program = Path.Combine(AppContext.BaseDirectory, "TestServer");
    private static string Entry(params string[] args) => new JsonObject { ["command"] = Program, ["args"] = new JsonArray([.. args.Select(a => (JsonNode)a)]) }.ToJsonString();

    private static string UserFile(Desk d) => Path.Combine(d.Harness.AgentDir, "mcp.json");
    private static JsonObject Saved(string path) => (JsonObject)JsonNode.Parse(File.ReadAllText(path))!["mcpServers"]!;
    private static void Write(string path, string servers)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, $$"""{ "mcpServers": {{servers}} }""");
    }

    private static McpViewModel Page(Desk d) => d.Main.Settings.Mcp;
    private static McpServerRow Row(Desk d, string name) => Page(d).Groups.SelectMany(g => g.Rows).Single(r => r.Name == name);
    private static Task Settled(Desk d) => d.Until(() => Page(d).Groups.Count > 0 && Page(d).Groups.SelectMany(g => g.Rows).All(r => !r.IsBusy), "the servers to answer");

    private static void Press(Desk d, PhysicalKey key, RawInputModifiers mod = RawInputModifiers.None)
    {
        d.Window.KeyPressQwerty(key, mod);
        // A switch reacts when the key goes up.
        d.Window.KeyReleaseQwerty(key, mod);
    }
    private static Control? Focused(Desk d) => d.Window.FocusManager?.GetFocusedElement() as Control;
    private static string? FocusedName(Desk d) => Focused(d) is { } c ? c.Name ?? Avalonia.Automation.AutomationProperties.GetName(c) ?? (c as Button)?.Content as string : null;
    private static async Task TabTo(Desk d, string name)
    {
        var seen = new List<string?>();
        for (var i = 0; i < 40; i++)
        {
            if (FocusedName(d) == name) return;
            seen.Add(FocusedName(d));
            Press(d, PhysicalKey.Tab);
            await Task.Delay(1);
        }
        Assert.Fail($"Tab does not reach {name}, only {string.Join(", ", seen)}");
    }

    [Theory, InlineData(AppTheme.Light), InlineData(AppTheme.Dark)]
    public Task A_server_is_added_and_managed_with_the_keyboard(AppTheme theme) => TestApp.Run(async () =>
    {
        await using var d = new Desk(theme: theme);
        await d.Main.NewSessionAsync(d.Cwd);
        await d.Until(() => d.Main.Folders.Count > 0, "the folder in the sidebar, which makes it a place for servers");
        d.Send("/mcp");
        await d.Until(() => d.Main is { IsSettings: true, Settings.IsMcp: true } && Page(d).Groups.Count == 1, "the page");
        Assert.True(Page(d).Groups[0].IsEmpty);
        await d.ShotAsync($"mcp-empty-{theme}");
        (await d.FindAsync<Button>("AddServer")).Focus(NavigationMethod.Tab);
        Press(d, PhysicalKey.Enter);
        await d.Until(() => FocusedName(d) == "NameBox", "the name to have the keyboard");
        d.Window.KeyTextInput("files");
        await TabTo(d, "CommandBox");
        d.Window.KeyTextInput($"\"{Program}\" normal \"two words\"");
        Press(d, PhysicalKey.Tab);
        Assert.Equal("EnvBox", FocusedName(d));
        d.Window.KeyTextInput("REGION=eu=1");
        await d.ShotAsync($"mcp-form-{theme}");
        await TabTo(d, "SaveServer");
        Press(d, PhysicalKey.Enter);
        await d.Until(() => Page(d).Form is null, "the form to close");
        await Settled(d);
        var row = Row(d, "files");
        Assert.Equal("Works, 6 tools", row.Status);
        Assert.True(row.IsOpen);
        var entry = Saved(UserFile(d))["files"]!;
        Assert.Equal(Program, (string?)entry["command"]);
        Assert.Equal(["normal", "two words"], entry["args"]!.AsArray().Select(a => (string?)a));
        Assert.Equal("eu=1", (string?)entry["env"]!["REGION"]);
        await d.Until(() => FocusedName(d) == "AddServer", "the button to have the keyboard again");
        await d.ShotAsync($"mcp-open-{theme}");

        // A session that is open already gets the tools when it reloads.
        IEnumerable<string> Tools() => ((AgentSession)d.Session.Conversation!.Session).AllTools.Select(t => t.Definition.Name).Where(n => n.StartsWith("mcp__files__"));
        Assert.Empty(Tools());
        Assert.True(d.Main.Settings.NeedsReload);
        d.Main.Settings.ReloadSessionsCommand.Execute(null);
        await d.Until(() => Tools().Count() == 6, "the tools in the session");
        Assert.False(d.Main.Settings.NeedsReload);

        // One tool off, by keyboard, and on again.
        await TabTo(d, "echo");
        Press(d, PhysicalKey.Space);
        await d.Until(() => (string?)Saved(UserFile(d))["files"]!["toolExposure"]?["echo"] == "hidden", "the file to hide the tool");
        await d.Until(() => d.Main.Settings.NeedsReload, "the note");
        Assert.Equal("echo", FocusedName(d)); // The page did not rebuild its rows.
        Press(d, PhysicalKey.Space);
        await d.Until(() => Saved(UserFile(d))["files"]!["toolExposure"] is null, "the file to forget it");
        await d.Until(() => !d.Main.Settings.NeedsReload, "the note to go, because nothing is different any more");

        // Off and on.
        row.IsEnabled = false;
        await d.Until(() => row.Status == "Off", "the server to be off");
        Assert.False((bool)Saved(UserFile(d))["files"]!["enabled"]!);
        Assert.False(row.HasTools);
        row.IsEnabled = true;
        await d.Until(() => row.Status == "Works, 6 tools", "the server to work again");

        // Escape leaves the form, not the settings.
        await TabTo(d, "Edit");
        Press(d, PhysicalKey.Enter);
        await d.Until(() => FocusedName(d) == "NameBox", "the form");
        await d.ShotAsync($"mcp-edit-{theme}");
        Press(d, PhysicalKey.Escape);
        await d.Until(() => FocusedName(d) == "Details of files", "the edited server to have the keyboard");
        Assert.True(d.Main.IsSettings);

        Page(d).RemoveCommand.Execute(row);
        await d.Until(() => FocusedName(d) == "ConfirmNo", "the question");
        await d.ShotAsync($"mcp-remove-{theme}");
        Press(d, PhysicalKey.ArrowRight);
        Press(d, PhysicalKey.Enter);
        await d.Until(() => Page(d).Groups[0].IsEmpty, "the server to go");
        Assert.Empty(Saved(UserFile(d)));
        await d.Until(() => FocusedName(d) == "AddServer", "the keyboard to have a place");
    });

    [Fact]
    public Task Signing_in_and_out_works_from_the_list() => TestApp.Run(async () =>
    {
        await using var server = await HttpServer.StartAsync();
        server.RequireAuth = true;
        await using var d = new Desk(theme: AppTheme.Dark);
        // The window opens a browser. Here it is a client that follows the redirects.
        var pages = new List<string>();
        var answer = false;
        Page(d).UrlRequested += url => { pages.Add(url); if (answer) _ = Task.Run(async () => { using var browser = new HttpClient(); await browser.GetAsync(url); }); };
        await d.Main.ShowMcpCommand.ExecuteAsync(null);
        Page(d).AddCommand.Execute(null);
        var form = Page(d).Form!;
        form.UseCommand.Execute(McpKind.Web);
        (form.Name, form.Url, form.Description) = ("tracker", server.Url, "Issues of the shop");
        await d.ShotAsync("mcp-form-web");
        await form.SaveCommand.ExecuteAsync(null);
        await Settled(d);
        var row = Row(d, "tracker");
        Assert.Equal(("Needs you to sign in", true, false), (row.Status, row.CanSignIn, row.CanSignOut));
        await d.ShotAsync("mcp-needs-sign-in");

        await TabTo(d, "Sign in");
        Press(d, PhysicalKey.Enter);
        await d.Until(() => FocusedName(d) == "Details of tracker", "the server to keep the keyboard");
        await d.Until(() => row.SignInUrl is not null && pages.Count == 1, "the page to sign in on");
        Assert.Equal("Finish signing in in your browser", row.Status);
        await d.ShotAsync("mcp-signing-in");
        row.CancelCommand.Execute(null);
        await d.Until(() => !row.IsBusy, "the sign-in to stop");
        Assert.True(row.CanSignIn);

        answer = true;
        await row.SignInCommand.ExecuteAsync(null);
        Assert.Equal(("Works, 1 tool", true), (row.Status, row.CanSignOut));
        await d.ShotAsync("mcp-signed-in");
        await row.SignOutCommand.ExecuteAsync(null);
        Assert.Equal(("Needs you to sign in", false), (row.Status, row.CanSignOut));

        // A sign-in goes with its server.
        await row.SignInCommand.ExecuteAsync(null);
        Assert.Contains("tracker", File.ReadAllText(Path.Combine(d.Harness.AgentDir, "mcp-auth.json")));
        Page(d).Confirm = (_, text) => { Assert.Contains("your sign-in is deleted", text); return Task.FromResult(true); };
        await Page(d).RemoveCommand.ExecuteAsync(row);
        Assert.DoesNotContain("tracker", File.ReadAllText(Path.Combine(d.Harness.AgentDir, "mcp-auth.json")));
    });

    [Theory, InlineData(AppTheme.Light), InlineData(AppTheme.Dark)]
    public Task The_list_says_what_is_wrong(AppTheme theme) => TestApp.Run(async () =>
    {
        await using var d = new Desk(theme: theme);
        await d.Main.NewSessionAsync(d.Cwd);
        await d.Until(() => d.Main.Folders.Count > 0, "the folder in the sidebar, which makes it a place for servers");
        Write(UserFile(d), $$"""
            { "browser": {{Entry("normal")}}, "crash": {{Entry("crash")}}, "gone": { "command": "tausharp-no-such-program" }, "bad": { "type": "sse", "url": "https://example.com/sse" },
              "paused": { "url": "https://example.com/mcp", "enabled": false } }
            """);
        // A folder switches one off, and has one of its own.
        var project = Path.Combine(d.Cwd, ".tausharp", "mcp.json");
        Write(project, $$"""{ "crash": { "enabled": false }, "shop-db": {{Entry("normal")}} }""");
        await d.Main.ShowMcpCommand.ExecuteAsync(null);
        await Settled(d);
        Assert.Equal(["In all folders", "Only in shop"], Page(d).Groups.Select(g => g.Title));
        var (own, folder) = (Page(d).Groups[0], Page(d).Groups[1]);
        Assert.Equal(["browser", "crash", "gone", "paused"], own.Rows.Select(r => r.Name));
        Assert.Equal("Works, 6 tools", own.Rows[0].Status);
        Assert.StartsWith("Does not work: ", own.Rows[1].Status);
        Assert.Contains("missing API key", own.Rows[1].Error);
        Assert.True(own.Rows[2].IsFailed);
        Assert.Equal("Off", own.Rows[3].Status);
        Assert.Contains("legacy SSE", own.Errors);
        Assert.Equal([("crash", "Off", false), ("shop-db", "Works, 6 tools", true)], folder.Rows.Select(r => (r.Name, r.Status, r.CanEdit)));
        own.Rows[1].IsOpen = true;
        await d.ShotAsync($"mcp-list-{theme}");

        // The folder's switch changes only the folder's file.
        folder.Rows[0].IsEnabled = true;
        await d.Until(() => (bool)Saved(project)["crash"]!["enabled"]!, "the folder's file");
        Assert.Null(Saved(UserFile(d))["crash"]!["enabled"]);
        await Settled(d);
        Page(d).RemoveCommand.Execute(folder.Rows[0]);
        d.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ConfirmYes").Command!.Execute(null);
        await d.Until(() => folder.Rows.Count == 1, "the folder's settings to go");
        Assert.True(Saved(UserFile(d)).ContainsKey("crash"));

        // All of them off.
        Page(d).IsOn = false;
        Assert.All(Page(d).Groups.SelectMany(g => g.Rows), r => Assert.Equal("Off", r.Status));
        Assert.Contains("-builtin:mcp", d.Harness.GetSetting("extensions")!.ToJsonString());
        Assert.True(d.Main.Settings.NeedsReload);
        Page(d).IsOn = true;
        await d.Until(() => own.Rows[0].Status == "Works, 6 tools", "the servers to be back");
    });

    [Fact]
    public Task Servers_of_a_folder_without_trust_do_not_start() => TestApp.Run(async () =>
    {
        await using var d = new Desk(prepare: d => d.Harness.SetSetting("defaultProjectTrust", "ask"));
        var started = Path.Combine(d.Root, "started");
        await d.Main.NewSessionAsync(d.Cwd);
        await d.Until(() => d.Main.Folders.Count > 0, "the folder in the sidebar, which makes it a place for servers");
        Write(Path.Combine(d.Cwd, ".tausharp", "mcp.json"), $$"""{ "theirs": {{Entry("normal", "--startup-file", started)}} }""");
        await d.Main.ShowMcpCommand.ExecuteAsync(null);
        await Settled(d);
        var row = Row(d, "theirs");
        Assert.Equal(("Off until you trust this folder", false), (row.Status, row.CanCheck));
        await Page(d).CheckAllCommand.ExecuteAsync(null);
        Assert.False(File.Exists(started));
        await d.ShotAsync("mcp-untrusted");
        new TrustStore(d.Harness.AgentDir).Set(d.Cwd, true);
        await Page(d).CheckAllCommand.ExecuteAsync(null);
        Assert.Equal("Works, 6 tools", row.Status);
        Assert.True(File.Exists(started));
    });

    [Fact]
    public Task Editing_keeps_what_the_form_does_not_show() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        Write(UserFile(d), """
            { "first": { "url": "https://127.0.0.1:1/a", "enabled": false, "oauth": { "clientId": "abc" }, "timeout": 5, "x-note": "mine" },
              "keys": { "command": "run", "args": ["a \"b\"", "", "c\nd"], "env": { "PEM": "line=1\nline=2" }, "enabled": false } }
            """);
        await d.Main.ShowMcpCommand.ExecuteAsync(null);
        async Task<McpForm> EditAsync(string name) { Page(d).EditCommand.Execute(Row(d, name)); await d.FindAsync<TextBox>("NameBox"); return Page(d).Form!; }

        var form = await EditAsync("first");
        Assert.True(form.IsWeb);
        (form.Name, form.Url, form.Headers) = ("renamed", "https://127.0.0.1:1/b", "Authorization: Bearer ${KEY}\nX-Team=a:b\n");
        await form.SaveCommand.ExecuteAsync(null);
        Assert.Null(Page(d).Form);
        Assert.Equal(["renamed", "keys"], Saved(UserFile(d)).Select(s => s.Key));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{ "url": "https://127.0.0.1:1/b", "enabled": false, "oauth": { "clientId": "abc" }, "timeout": 5, "x-note": "mine", "headers": { "Authorization": "Bearer ${KEY}", "X-Team": "a:b" } }"""), Saved(UserFile(d))["renamed"]));

        // A text box cannot hold every value. What was not touched stays exactly as it was.
        var before = Saved(UserFile(d))["keys"]!.DeepClone();
        form = await EditAsync("keys");
        form.Description = "Keys";
        await form.SaveCommand.ExecuteAsync(null);
        before["description"] = "Keys";
        Assert.True(JsonNode.DeepEquals(before, Saved(UserFile(d))["keys"]));

        form = await EditAsync("keys");
        form.Name = "renamed";
        await form.SaveCommand.ExecuteAsync(null);
        Assert.Equal("There is already a server with the name \"renamed\".", form.Error);
        form.Name = "with space";
        await form.SaveCommand.ExecuteAsync(null);
        Assert.StartsWith("Invalid server name", form.Error);
        await d.ShotAsync("mcp-form-error");
        (form.Name, form.Command) = ("keys", "run \"open");
        await form.SaveCommand.ExecuteAsync(null);
        Assert.Equal("A quote in the command is not closed.", form.Error);

        // From a program to an address: nothing of the program stays.
        form.UseCommand.Execute(McpKind.Web);
        form.Url = "https://127.0.0.1:1/c";
        await form.SaveCommand.ExecuteAsync(null);
        Assert.Equal(["enabled", "description", "url"], Saved(UserFile(d))["keys"]!.AsObject().Select(p => p.Key));
    });

    [Fact]
    public Task Configuration_from_a_README_is_pasted() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        await d.Main.NewSessionAsync(d.Cwd);
        await d.Until(() => d.Main.Folders.Count > 0, "the folder in the sidebar, which makes it a place for servers");
        await d.Main.ShowMcpCommand.ExecuteAsync(null);
        Page(d).AddCommand.Execute(null);
        var form = Page(d).Form!;
        form.UseCommand.Execute(McpKind.Paste);
        form.Json = $$"""
            "mcpServers": {
              // the first one
              "one": {{Entry("normal")}},
              "two": {{Entry("normal")}},
            }
            """;
        form.Place = form.Places.Single(p => p.Folder == d.Cwd);
        await d.ShotAsync("mcp-form-paste");
        await form.SaveCommand.ExecuteAsync(null);
        Assert.Null(form.Error);
        await Settled(d);
        var group = Page(d).Groups.Single(g => g.Folder == d.Cwd);
        Assert.Equal([("one", "Works, 6 tools"), ("two", "Works, 6 tools")], group.Rows.Select(r => (r.Name, r.Status)));
        Assert.False(File.Exists(UserFile(d)));

        // One that is there already keeps all of them out.
        Page(d).AddCommand.Execute(null);
        form = Page(d).Form!;
        form.UseCommand.Execute(McpKind.Paste);
        form.Place = form.Places.Single(p => p.Folder == d.Cwd);
        form.Json = $$"""{ "three": {{Entry("normal")}}, "one": {{Entry("normal")}} }""";
        await form.SaveCommand.ExecuteAsync(null);
        Assert.Equal("There is already a server with the name \"one\".", form.Error);
        Assert.False(Saved(group.Path).ContainsKey("three"));
    });

    [Fact]
    public Task Many_quick_switches_all_reach_the_file() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        Write(UserFile(d), $$"""{ "files": {{Entry("normal")}} }""");
        await d.Main.ShowMcpCommand.ExecuteAsync(null);
        await Settled(d);
        var row = Row(d, "files");
        foreach (var tool in row.Tools) tool.IsOn = false;
        await d.Until(() => row.Tools.All(t => !t.IsOn), "all tools to be off");
        Assert.Equal(6, Saved(UserFile(d))["files"]!["toolExposure"]!.AsObject().Count);
        row.Exposure = McpViewModel.ExposureChoices.Single(c => c.Value == "direct");
        await d.Until(() => row.ExposureNote.StartsWith("Every request"), "the exposure");
        row.Tools[0].IsOn = true;
        await d.Until(() => row.Tools[0].IsOn, "one tool to be on");
        Assert.Equal(5, Saved(UserFile(d))["files"]!["toolExposure"]!.AsObject().Count);

        // The file is broken by hand meanwhile: the switch goes back and the app says why.
        File.WriteAllText(UserFile(d), "{ broken");
        row.IsEnabled = false;
        await d.Until(() => d.Main.Problem is not null, "the reason");
        Assert.StartsWith("files could not be changed: ", d.Main.Problem);
        Assert.True(row.IsEnabled);
        Assert.Equal("{ broken", File.ReadAllText(UserFile(d)));
    });

    [Theory]
    [InlineData("npx -y server .", "npx", "-y", "server", ".")]
    [InlineData("\"C:\\Program Files\\x.exe\"  a\\b", "C:\\Program Files\\x.exe", "a\\b")]
    [InlineData("run '{\"a\": 1}' \"\" x\"y z\"", "run", "{\"a\": 1}", "", "xy z")]
    [InlineData("  ")]
    public void A_command_line_is_split(string line, params string[] parts)
    {
        Assert.Equal(parts, McpInput.Split(line));
        Assert.Equal(parts, McpInput.Split(McpInput.Join(parts)));
    }

    [Fact]
    public void Parts_with_quotes_survive_the_form()
    {
        string[] parts = ["a\"b", "'", "", " ", "\"\"", "it's \"so\"", "C:\\dir\\", "C:\\my dir\\"];
        Assert.Equal(parts, McpInput.Split(McpInput.Join(parts)));
    }

    [Fact]
    public void Pasted_text_has_many_forms()
    {
        string Names(string text, string name = "") => string.Join(",", McpInput.Servers(text, name).Select(s => s.Key));
        Assert.Equal("a,b", Names("""{ "mcpServers": { "a": { "command": "x" }, "b": { "url": "https://x" } } }"""));
        Assert.Equal("a", Names("""{ "inputs": [], "servers": { "a": { "command": "x" } } }"""));
        Assert.Equal("a", Names("""{ "mcp": { "servers": { "a": { "command": "x" } } } }"""));
        Assert.Equal("a", Names(""" "a": { "command": "x" }, """));
        Assert.Equal("mcp", Names("""{ "mcp": { "command": "x" } }"""));
        Assert.Equal("mine", Names("""{ "command": "x" }""", "mine"));
        Assert.Contains("name", Assert.Throws<McpConfigException>(() => Names("""{ "command": "x" }""")).Message);
        Assert.Contains("\"b\"", Assert.Throws<McpConfigException>(() => Names("""{ "a": { "command": "x" }, "b": {} }""")).Message);
        Assert.Contains("not JSON", Assert.Throws<McpConfigException>(() => Names("npx -y x")).Message);
        Assert.Contains("no server", Assert.Throws<McpConfigException>(() => Names("{}")).Message);
    }
}
