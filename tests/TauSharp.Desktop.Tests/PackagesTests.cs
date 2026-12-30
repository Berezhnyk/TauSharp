using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using TauSharp.CodingAgent;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;

namespace TauSharp.Desktop.Tests;

/// <summary>Settings > Extensions with a copy of nuget.org that lives in the test.</summary>
public sealed class PackagesTests
{
    private sealed class Gallery : HttpMessageHandler
    {
        public ConcurrentDictionary<string, byte[]> Files { get; } = [];
        public ConcurrentQueue<string> Requests { get; } = [];
        public bool IsDown { get; set; }
        /// <summary>The answers to a search, as JSON objects.</summary>
        public List<string> Found { get; } = [];

        public Gallery()
        {
            Text("https://api.nuget.org/v3/index.json", """{"resources":[{"@id":"https://old.test/query","@type":"SearchQueryService"},{"@id":"https://broken.test/query","@type":"SearchQueryService/3.5.0"},{"@id":"https://search.test/query","@type":"SearchQueryService/3.5.0"}]}""");
            Text("https://raw.githubusercontent.com/Berezhnyk/TauSharp/main/docs/recommended.json", """{"packages":[{"source":"git:github.com/ada/review-skills","name":"Review skills","description":"Checklists for reviews of C# code","by":"ada","url":"https://github.com/ada/review-skills"}]}""");
        }

        public void Text(string url, string text) => Files[url] = Encoding.UTF8.GetBytes(text);

        public void Publish(string id, string version, params (string Path, string Text)[] files)
        {
            var (i, zip) = (id.ToLowerInvariant(), new MemoryStream());
            using (var z = new ZipArchive(zip, ZipArchiveMode.Create, true))
                foreach (var (path, text) in files)
                {
                    // Many packages have the same time in every version, so that a build can be repeated.
                    var entry = z.CreateEntry(path);
                    entry.LastWriteTime = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    using var w = new StreamWriter(entry.Open());
                    w.Write(text);
                }
            var root = $"https://api.nuget.org/v3-flatcontainer/{i}";
            Text($"{root}/index.json", $$"""{"versions":["{{version}}"]}""");
            Text($"{root}/{version}/{i}.nuspec", """<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><repository type="git" url="https://github.com/ada/todo" /></metadata></package>""");
            Files[$"{root}/{version}/{i}.{version}.nupkg"] = zip.ToArray();
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage m, CancellationToken ct)
        {
            var url = m.RequestUri!.AbsoluteUri;
            Requests.Enqueue(url);
            if (IsDown || url.StartsWith("https://broken.test/")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            if (url.StartsWith("https://search.test/"))
            {
                var query = System.Web.HttpUtility.ParseQueryString(m.RequestUri.Query);
                var all = Found.Where(f => f.Contains(query["q"]!, StringComparison.OrdinalIgnoreCase)).ToList();
                return Answer(Encoding.UTF8.GetBytes($$"""{"totalHits":{{all.Count}},"data":[{{string.Join(',', all.Skip(int.Parse(query["skip"]!)).Take(int.Parse(query["take"]!)))}}]}"""));
            }
            return Files.TryGetValue(url, out var bytes) ? Answer(bytes) : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            static Task<HttpResponseMessage> Answer(byte[] body) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
        }
    }

    private const string Todo = """{"id":"Ada.Todo","version":"1.0.0+build","title":"Todo list","description":"Keeps a list of what is left to do.\nShows it above the message box.","authors":["Microsoft"],"owners":["ada"],"totalDownloads":1204,"projectUrl":"https://example.com/todo","vulnerabilities":[],"packageTypes":[{"name":"TauSharpExtension"}]}""";
    private const string Old = """{"id":"Bob.Old","version":"0.3.0","title":"","description":"Counts words.","owners":"bob","totalDownloads":1,"projectUrl":"javascript:alert(1)","vulnerabilities":[{"severity":2}]}""";
    private static string Source(string tool) => $$"""
        public class Todo : IExtension
        {
            public Task InitializeAsync(IExtensionApi tau)
            {
                tau.RegisterTool(new() { Name = "{{tool}}", Description = "Lists what is left to do", Parameters = S.Object(), Execute = (_, _, _) => Task.FromResult(ToolResult.Text("Nothing")) });
                return Task.CompletedTask;
            }
        }
        """;

    private static (Desk, Gallery) Open(AppTheme theme = AppTheme.Light)
    {
        var gallery = new Gallery();
        gallery.Found.AddRange([Todo, Old]);
        gallery.Publish("Ada.Todo", "1.0.0", ("extensions/todo.cs", Source("todo_one")), ("skills/plan/SKILL.md", "---\nname: plan\ndescription: Plans work\n---\nPlan."));
        PackagesViewModel.Pause = TimeSpan.FromMilliseconds(30);
        return (new Desk(theme: theme, prepare: d => d.Harness.Packages.Http = new(gallery)), gallery);
    }

    private static PackagesViewModel Page(Desk d) => d.Main.Settings.Packages;
    private static void Press(Desk d, PhysicalKey key) { d.Window.KeyPressQwerty(key, RawInputModifiers.None); d.Window.KeyReleaseQwerty(key, RawInputModifiers.None); }
    private static string? Focused(Desk d) => d.Window.FocusManager?.GetFocusedElement() is Control c ? c.Name ?? AutomationProperties.GetName(c) ?? (c as Button)?.Content as string : null;
    private static async Task TabTo(Desk d, string name)
    {
        for (var i = 0; i < 60 && Focused(d) != name; i++) { Press(d, PhysicalKey.Tab); await Task.Delay(1); }
        Assert.Equal(name, Focused(d));
    }
    private static string ConfirmText(Desk d) => d.Window.GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "ConfirmText").Text!;
    private static async Task Answer(Desk d, bool yes)
    {
        await d.Until(() => Focused(d) == "ConfirmNo", "the question");
        if (yes) Press(d, PhysicalKey.ArrowRight);
        Press(d, PhysicalKey.Enter);
    }

    [Theory, InlineData(AppTheme.Light), InlineData(AppTheme.Dark)]
    public Task An_extension_is_found_installed_updated_and_removed_with_the_keyboard(AppTheme theme) => TestApp.Run(async () =>
    {
        var (d, gallery) = Open(theme);
        await using var _ = d;
        await d.Main.NewSessionAsync(d.Cwd);
        IEnumerable<string> Tools() => ((AgentSession)d.Session.Conversation!.Session).AllTools.Select(t => t.Definition.Name).Where(n => n.StartsWith("todo_"));
        d.Send("/extensions");
        await d.Until(() => Page(d) is { IsFinding: true, Results.Count: 2, HasRecommended: true }, "the results");
        await d.Until(() => Focused(d) == "Search", "the search to have the keyboard");
        await d.ShotAsync($"packages-find-{theme}");
        var search = gallery.Requests.Last(r => r.StartsWith("https://search.test/"));
        Assert.Contains("packageType=TauSharpExtension", search);
        Assert.DoesNotContain(gallery.Requests, r => r.StartsWith("https://old.test/"));
        var (todo, old) = (Page(d).Results[0], Page(d).Results[1]);
        // The owner is an account on nuget.org. The author is whatever the package says.
        Assert.Equal($"by ada, 1.0.0, {1_204:N0} downloads", todo.About);
        Assert.Equal(("Bob.Old", null, "by bob, 0.3.0, 1 download"), (old.Name, old.Website, old.About));
        Assert.NotNull(old.Warning);

        d.Window.KeyTextInput("todo");
        await d.Until(() => Page(d).Results.Count == 1, "the filter");
        Assert.False(Page(d).HasRecommended);
        await TabTo(d, "Install or remove Todo list");
        Press(d, PhysicalKey.Enter);
        await Answer(d, false);
        await d.Until(() => !Page(d).Results[0].IsBusy, "the no");
        Assert.Empty(Page(d).Installed);
        await d.Until(() => Focused(d) == "Install or remove Todo list", "the button to have the keyboard again");
        Press(d, PhysicalKey.Enter);
        await d.Until(() => Focused(d) == "ConfirmNo", "the question");
        Assert.Contains("Published by ada on nuget.org", ConfirmText(d));
        Assert.Contains("https://github.com/ada/todo", ConfirmText(d));
        await d.ShotAsync($"packages-confirm-{theme}");
        await Answer(d, true);
        await d.Until(() => Page(d).Results[0] is { IsInstalled: true, IsBusy: false }, "the package");
        Assert.Equal("nuget:Ada.Todo", (string?)d.Harness.GetSetting("packages")!.AsArray().Single());
        Assert.Equal("Install or remove Todo list", Focused(d));

        // Open sessions get it when they reload.
        await d.Until(() => d.Main.Settings.NeedsReload, "the note");
        Assert.Empty(Tools());
        d.Main.Settings.ReloadSessionsCommand.Execute(null);
        await d.Until(() => Tools().SequenceEqual(["todo_one"]), "the tool in the session");
        Assert.False(d.Main.Settings.NeedsReload);

        // A newer version.
        gallery.Publish("Ada.Todo", "1.1.0", ("extensions/todo.cs", Source("todo_two")));
        Page(d).ShowInstalledCommand.Execute(null);
        await d.Main.Settings.ShowCommand.ExecuteAsync(SettingsSection.Extensions);
        await d.Until(() => Page(d).Installed.Single().CanUpdate, "the newer version");
        Assert.Equal("1.0.0, 1 extension, 1 skill", Page(d).Installed.Single().Status);
        await d.ShotAsync($"packages-installed-{theme}");
        (await d.FindAsync<Button>("ShowInstalled")).Focus(NavigationMethod.Tab);
        await TabTo(d, "Update to 1.1.0");
        Press(d, PhysicalKey.Enter);
        await d.Until(() => Page(d).Installed.Single() is { Version: "1.1.0", CanUpdate: false }, "the update");
        await d.Until(() => d.Main.Settings.NeedsReload, "the note");
        await d.Until(() => Focused(d) == "ShowInstalled", "the keyboard to have a place");
        d.Main.Settings.ReloadSessionsCommand.Execute(null);
        await d.Until(() => Tools().SequenceEqual(["todo_two"]), "the new tool");

        await TabTo(d, "Remove Ada.Todo");
        Press(d, PhysicalKey.Enter);
        await Answer(d, true);
        await d.Until(() => Page(d).Installed.Count == 0, "the package to go");
        Assert.Null(d.Harness.GetSetting("packages"));
        Assert.False(Directory.Exists(Path.Combine(d.Harness.AgentDir, "packages", "nuget", "ada.todo")));
        await d.Until(() => !Page(d).Results[0].IsInstalled, "the result to be installable again");
    });

    [Fact]
    public Task What_TauSharp_cannot_use_is_not_kept() => TestApp.Run(async () =>
    {
        var (d, gallery) = Open();
        await using var _ = d;
        gallery.Publish("Empty", "1.0.0", ("readme.txt", "Nothing here"));
        gallery.Publish("Broken", "1.0.0", ("extensions/broken.cs", "public class Broken : IExtension { }"));
        await d.Main.ShowExtensionsCommand.ExecuteAsync(null);
        foreach (var (source, reason) in new[] { ("nuget:Empty", "no extension"), ("nuget:Broken", "does not work with this version"), ("nuget:Missing", "Package not found"), ("no-such-folder", "does not exist"), ("nuget:../x", "Invalid package id") })
        {
            Page(d).Other = source;
            var install = Page(d).InstallOtherCommand.ExecuteAsync(null);
            if (source != "nuget:../x") await Answer(d, true);
            await install;
            Assert.Contains(reason, Page(d).OtherError);
            Assert.Null(d.Harness.GetSetting("packages"));
        }
        await d.ShotAsync("packages-other-error");
        Assert.Empty(Page(d).Installed);
        Assert.False(File.Exists(Path.Combine(d.Harness.AgentDir, "packages", "nuget", "broken", ".version")));
    });

    [Fact]
    public Task Without_a_connection_the_page_says_so_and_tries_again() => TestApp.Run(async () =>
    {
        var (d, gallery) = Open();
        await using var _ = d;
        gallery.IsDown = true;
        await d.Main.ShowExtensionsCommand.ExecuteAsync(null);
        await d.Until(() => Page(d).IsFailed, "the failure");
        await d.ShotAsync("packages-offline");
        gallery.IsDown = false;
        await Page(d).AgainCommand.ExecuteAsync(null);
        Assert.Equal((2, null, false), (Page(d).Results.Count, Page(d).Note, Page(d).IsFailed));

        // More than one page of results.
        gallery.Found.AddRange(Enumerable.Range(0, 30).Select(i => $$"""{"id":"Many.N{{i}}","version":"1.0.0"}"""));
        Page(d).Query = "Many";
        await d.Until(() => Page(d) is { Results.Count: 20, HasMore: true }, "the first page");
        await Page(d).MoreCommand.ExecuteAsync(null);
        Assert.Equal((30, false), (Page(d).Results.Count, Page(d).HasMore));
        Page(d).Query = "nothing like it";
        await d.Until(() => Page(d).Note == "Nothing on nuget.org matches.", "no results");
    });

    /// <summary>The desktop app has Markdig, but the terminal version, which loads the same files, does not.</summary>
    [Fact]
    public async Task Libraries_that_only_the_desktop_app_has_are_installed_with_an_extension()
    {
        var dir = Directory.CreateTempSubdirectory("tausharp-packages-").FullName;
        try
        {
            var gallery = new Gallery();
            string Spec(string dependencies) => $"""<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><dependencies><group targetFramework="net11.0">{dependencies}</group></dependencies></metadata></package>""";
            gallery.Publish("Notes", "1.0.0", ("Notes.nuspec", Spec("""<dependency id="TauSharp.Extensibility" version="0.1.7" /><dependency id="Markdig" version="1.8.0" />""")), ("lib/net11.0/Notes.dll", "x"));
            gallery.Publish("Markdig", "1.8.0", ("Markdig.nuspec", Spec("")), ("lib/net8.0/Markdig.dll", "x"));
            var manager = new PackageManager(dir, dir, new(gallery));
            var source = PackageSource.Parse("nuget:Notes", dir);
            var path = await manager.EnsureAsync(source, SettingsScope.Global, false);
            Assert.Equal(["Markdig.dll", "Notes.dll"], Directory.GetFiles(Path.Combine(path, "extensions", "Notes")).Select(Path.GetFileName).Order());
            Assert.Equal(("1.0.0", null), (await manager.InstalledVersionAsync(source, SettingsScope.Global), await manager.NewerVersionAsync(source, SettingsScope.Global)));
            gallery.Text("https://api.nuget.org/v3-flatcontainer/notes/index.json", """{"versions":["1.0.0","1.2.0","2.0.0-beta"]}""");
            Assert.Equal("1.2.0", await manager.NewerVersionAsync(source, SettingsScope.Global));
            Assert.Null(await manager.NewerVersionAsync(PackageSource.Parse("nuget:Notes@1.0.0", dir), SettingsScope.Global));
        }
        finally { Directory.Delete(dir, true); }
    }
}
