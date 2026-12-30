using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Ui;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;
using TauSharp.Desktop.Views;
using TauSharp.Extensions.ComputerUse;
using TauSharp.Projects;
using MouseButton = Avalonia.Input.MouseButton;
using ThreadState = TauSharp.Projects.ThreadState;

namespace TauSharp.Desktop.Tests;

public sealed class DeskTests
{
    private const string Cart = """
        namespace Shop;

        public sealed class Cart
        {
            private readonly List<Line> _lines = [];

            public decimal Total()
            {
                var sum = 0m;
                foreach (var line in _lines)
                    sum += line.Price * line.Count;
                return Math.Round(sum, 2);
            }
        }
        """;

    private static void Script(Desk d)
    {
        File.WriteAllText(Path.Combine(d.Cwd, "Cart.cs"), Cart);
        d.Model.Reply((_, _) => FauxApi.Message(new ThinkingContent { Thinking = "The total is rounded once at the end, while receipts round per line." },
                new TextContent("I'll look at how the total is calculated."), new ToolCall { Id = "c1", Name = "read", Arguments = new JsonObject { ["path"] = "Cart.cs" } }))
            .Call("edit", new JsonObject { ["path"] = "Cart.cs", ["edits"] = new JsonArray(new JsonObject
            {
                ["oldText"] = "            sum += line.Price * line.Count;\n        return Math.Round(sum, 2);",
                ["newText"] = "            sum += Math.Round(line.Price * line.Count, 2, MidpointRounding.AwayFromZero);\n        return sum;",
            }) })
            .Call("bash", new JsonObject { ["command"] = "echo 'Passed! 14 tests, 0 failed'" })
            .Reply("""
                The total now matches the receipt. The cart rounded **once at the end**, but each receipt line is rounded on its own, so the two could differ by a cent.

                - `Total()` rounds every line and then adds them up.
                - Halves round away from zero, as on the receipt.

                ```csharp
                sum += Math.Round(line.Price * line.Count, 2, MidpointRounding.AwayFromZero);
                ```

                | Case | Before | After |
                |---|---:|---:|
                | 3 × 0.335 | 1.01 | 1.01 |
                | 2 lines of 0.125 | 0.25 | 0.26 |

                All 14 tests pass.
                """);
    }

    [Theory, InlineData(AppTheme.Light), InlineData(AppTheme.Dark)]
    public Task A_task_shows_steps_diffs_and_the_answer(AppTheme theme) => TestApp.Run(async () =>
    {
        await using var d = new Desk(theme: theme);
        Script(d);
        await d.Main.NewSessionAsync(d.Cwd);
        await d.ShotAsync($"new-{theme}");
        d.Send("The cart total is sometimes one cent off from the receipt. Can you fix it?");
        await d.Until(() => d.Session.Items.OfType<TextItem>().Any(t => t.Text.Contains("All 14")), "the answer");
        await d.Idle();

        Assert.Equal(["read", "edit", "bash"], d.Session.Items.OfType<ToolItem>().Select(t => t.Name));
        var edit = d.Session.Items.OfType<ToolItem>().Single(t => t.Name == "edit");
        Assert.True(edit.HasPatch);
        Assert.Equal((2, 2), (edit.Added, edit.Removed));
        Assert.Contains("AwayFromZero", File.ReadAllText(Path.Combine(d.Cwd, "Cart.cs")));
        Assert.Single(d.Session.Changes);
        Assert.Single(d.Session.Items.OfType<UserItem>());
        Assert.DoesNotContain(d.Session.Shown, i => i.IsStep);
        await d.ShotAsync($"chat-{theme}");
        d.Session.ToggleStepsCommand.Execute(d.Session.Work);
        await d.ShotAsync($"steps-{theme}");
        edit.ToggleCommand.Execute(null);
        d.Session.Changes[0].ToggleCommand.Execute(null);
        await d.ShotAsync($"diff-{theme}");
        // The saved session comes back the same.
        await d.Until(() => d.Main.Folders.SelectMany(f => f.All).Any(r => r.Saved is not null), "the saved session");
        var before = d.Session.Items.Count(i => i is not NoticeItem);
        var row = d.Main.Folders.SelectMany(f => f.All).Single();
        await d.Main.CloseSessionCommand.ExecuteAsync(row);
        Assert.Null(d.Main.Session);
        await d.Main.OpenCommand.ExecuteAsync(d.Main.Folders.SelectMany(f => f.All).Single());
        await d.Idle();
        Assert.Equal(before, d.Session.Items.Count(i => i is not NoticeItem));
        Assert.Single(d.Session.Changes);
    });

    [Fact]
    public Task Typing_completes_commands_and_files_and_sends() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        File.WriteAllText(Path.Combine(d.Cwd, "Receipt.cs"), "");
        d.Model.Reply("Done.");
        await d.Main.NewSessionAsync(d.Cwd);
        (await d.FindAsync<Avalonia.Controls.TextBox>("Input")).Focus();
        d.Window.KeyTextInput("/mod");
        await d.Until(() => d.Session.Completions.Any(c => c.Label.Contains("model")), "command completions");
        await d.ShotAsync("commands");
        d.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await d.Until(() => d.Session.Completions.Count == 0, "the list to close");
        d.Session.Draft = "";
        d.Window.KeyTextInput("Look at @Rece");
        await d.Until(() => d.Session.Completions.Count > 0, "file completions");
        d.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Assert.Contains("Receipt.cs", d.Session.Draft);
        await d.Until(() => d.Session.Completions.Count == 0, "the list to close");
        d.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await d.Until(() => d.Session.Items.OfType<TextItem>().Any(t => t.Text == "Done."), "the answer");
        Assert.Equal("", d.Session.Draft);
    });

    [Fact]
    public Task Stop_ends_a_run_and_messages_queue_meanwhile() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        d.Model.DeltaDelay = TimeSpan.FromMilliseconds(30);
        d.Model.Reply(string.Join(" ", Enumerable.Range(1, 2000)));
        await d.Main.NewSessionAsync(d.Cwd);
        d.Send("Count");
        await d.Until(() => d.Session.Items.OfType<TextItem>().Any(t => t.Text.Length > 40), "streaming");
        Assert.True(d.Session.IsRunning);
        d.Send("Then stop at 100");
        await d.Until(() => d.Session.Queue.Count == 1, "the queue");
        await d.ShotAsync("running");
        d.Session.EditQueueCommand.Execute(null);
        await d.Until(() => d.Session.Queue.Count == 0, "the queue to empty");
        Assert.Contains("Then stop at 100", d.Session.Draft);
        await d.Session.StopCommand.ExecuteAsync(null);
        await d.Idle();
    });

    [Fact]
    public Task Questions_from_the_agent_show_above_the_message_box() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        await d.Main.NewSessionAsync(d.Cwd);
        var answer = d.Session.UI.SelectAsync("Which database should the tests use?", ["SQLite in memory", "PostgreSQL in a container", "Skip these tests"]);
        await d.Until(() => d.Session.NeedsYou, "the question");
        await d.ShotAsync("question");
        d.Session.CurrentDialog!.Choices[1].Pick.Execute(null);
        Assert.Equal("PostgreSQL in a container", await answer);
        await d.Until(() => !d.Session.NeedsYou, "the question to close");
    });

    [Fact]
    public Task Without_a_provider_the_start_page_leads_to_sign_in() => TestApp.Run(async () =>
    {
        await using var d = new Desk(withModel: false);
        await d.ShotAsync("start-empty");
        await d.Main.ShowProvidersCommand.ExecuteAsync(null);
        Assert.NotEmpty(d.Main.Settings.Others);
        await d.ShotAsync("settings-providers");
    });

    [Fact]
    public Task Settings_change_the_shared_files() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        await d.Main.NewSessionAsync(d.Cwd);
        d.Main.ShowSettingsCommand.Execute(null);
        foreach (var section in Enum.GetValues<SettingsSection>())
        {
            await d.Main.Settings.ShowCommand.ExecuteAsync(section);
            await d.ShotAsync($"settings-{section}".ToLowerInvariant());
        }
        var mcp = d.Main.Settings.Resources.SelectMany(g => g.Rows).Single(r => r.Name == "mcp");
        mcp.IsEnabled = false;
        Assert.True(d.Main.Settings.ResourcesChanged);
        mcp.IsEnabled = true;
        Assert.False(d.Main.Settings.ResourcesChanged);
        mcp.IsEnabled = false;
        Assert.Contains("-builtin:mcp", d.Harness.GetSetting("extensions")!.ToJsonString());
        d.Main.Settings.SetThemeCommand.Execute(AppTheme.Dark);
        Assert.Equal(AppTheme.Dark, DesktopState.Load(d.Harness.AgentDir).Theme);
        await d.ShotAsync("settings-dark");
    });

    [Fact]
    public Task A_narrow_window_shows_one_side_at_a_time() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        await d.Main.NewSessionAsync(d.Cwd);
        d.Window.Width = 900;
        await d.Until(() => d.Main is { IsNarrow: true, PanelOpen: false, SidebarOpen: true }, "the panel to close");
        d.Main.TogglePanelCommand.Execute(null);
        Assert.False(d.Main.SidebarOpen);
        await d.ShotAsync("narrow");
        d.Window.Width = 1300;
        await d.Until(() => d.Main is { IsNarrow: false, PanelOpen: true }, "the panel to stay open");
    });

    [Fact]
    public Task The_sidebar_and_the_panel_can_be_resized() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        d.Window.Width = 3440;
        d.Window.Height = 1440;
        await d.Main.NewSessionAsync(d.Cwd);
        var (left, right) = (await d.FindAsync<PanelEdge>("SidebarEdge"), await d.FindAsync<PanelEdge>("PanelEdge"));
        await d.Until(() => d.Main.PanelWidth == 520 && right.Bounds.Height > 0, "the wide window");
        // Moves the edge in two steps, as a hand does.
        // Each starts at another height, or two in a row would count as a double click.
        var y = 60;
        void Drag(PanelEdge edge, double by)
        {
            var from = edge.TranslatePoint(new(4, y += 40), d.Window)!.Value;
            d.Window.MouseDown(from, MouseButton.Left);
            d.Window.MouseMove(from.WithX(from.X + by / 2));
            d.Window.MouseMove(from.WithX(from.X + by));
            d.Window.MouseUp(from.WithX(from.X + by), MouseButton.Left);
        }
        DesktopState Saved() => DesktopState.Load(Path.Combine(d.Root, "agent"));

        var input = await d.FindAsync<TextBox>("Input");
        await d.Until(() => input.IsFocused, "the message box to have the keyboard");
        Drag(left, 0);
        Assert.Null(Saved().SidebarWidth);
        Drag(left, 150);
        Assert.Equal((422, 520), (d.Main.SidebarWidth, d.Main.PanelWidth));
        Drag(right, -600);
        Assert.Equal((422, 1120), (d.Main.SidebarWidth, d.Main.PanelWidth));
        Assert.Equal((422d, 1120d), (Saved().SidebarWidth, Saved().PanelWidth));
        Assert.True(input.IsFocused);
        await d.ShotAsync("resized");
        Assert.Equal(1120, d.Window.GetVisualDescendants().OfType<SidePanel>().Single().Bounds.Width);

        // The conversation keeps its room, in a drag and in a smaller window, which does not forget the choice.
        Drag(left, 3000);
        Assert.Equal(3440 - 1120 - 400, d.Main.SidebarWidth);
        Drag(left, -3000);
        Assert.Equal(200, d.Main.SidebarWidth);
        d.Window.Width = 1300;
        await d.Until(() => d.Main.PanelWidth == 700, "the panel to make room");
        await d.ShotAsync("resized-small");
        d.Window.Width = 3440;
        await d.Until(() => d.Main.PanelWidth == 1120, "the chosen width");

        right.Focus();
        d.Window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
        Assert.Equal(1136, Saved().PanelWidth);
        await d.ShotAsync("resize-edge");
        var at = right.TranslatePoint(new(4, 20), d.Window)!.Value;
        for (var i = 0; i < 2; i++) { d.Window.MouseDown(at, MouseButton.Left); d.Window.MouseUp(at, MouseButton.Left); }
        Assert.Equal(520, d.Main.PanelWidth);
        Assert.Null(Saved().PanelWidth);
    });

    [Fact]
    public Task Chosen_widths_come_back_after_a_restart() => TestApp.Run(async () =>
    {
        await using var d = new Desk(prepare: d =>
        {
            var state = DesktopState.Load(Path.Combine(d.Root, "agent"));
            (state.Width, state.SidebarWidth, state.PanelWidth) = (2000, 340, 610);
            state.Save();
        });
        await d.Main.NewSessionAsync(d.Cwd);
        await d.Until(() => (d.Main.SidebarWidth, d.Main.PanelWidth) == (340, 610), "the chosen widths");
    });

    [Fact]
    public Task Several_projects_and_a_session_stay_open_side_by_side() => TestApp.Run(async () =>
    {
        await using var d = new Desk(prepare: d =>
        {
            d.Harness.Projects.Create("First", null, [d.Cwd]);
            d.Harness.Projects.Create("Second", null, [d.Cwd]);
        });
        foreach (var row in d.Main.Projects.ToList()) await d.Main.OpenProjectCommand.ExecuteAsync(row);
        await d.Main.NewSessionAsync(d.Cwd);
        Assert.Null(d.Main.Project);
        d.Model.Reply("Hello from the session.");
        d.Send("Hi");
        await d.Until(() => d.Session.Items.OfType<TextItem>().Any(), "the answer");
        await d.Idle();
        foreach (var row in d.Main.Projects.ToList())
        {
            await d.Main.OpenProjectCommand.ExecuteAsync(row);
            Assert.Equal(row.Name, d.Main.Project!.Name);
            // The coordinator tools and commands work only in the conversation that has the project open.
            d.Send("/project pause");
            await d.Until(() => d.Main.Project.IsPaused, row.Name + " to pause");
            Assert.DoesNotContain(d.Session.Items.OfType<NoticeItem>(), n => n.IsError);
        }
    });

    [Fact]
    public Task A_conversation_without_a_folder_asks_a_closed_project_and_gets_the_answer() => TestApp.Run(async () =>
    {
        await using var d = new Desk(prepare: d =>
        {
            var p = d.Harness.Projects.Create("Payments", "Move checkout to the new payment service.", [d.Cwd]);
            p.CreateThread(id => new() { Id = id, Title = "Migrate refunds", Task = "Migrate refunds", Directory = d.Cwd, State = ThreadState.WaitingOnYou, Decisions = [new() { Id = "d", Question = "Keep the old refund window?" }] });
        });
        await d.ShotAsync("start-conversation");
        // Both conversations use the same scripted model, so it answers by what it was sent last.
        AssistantMessage Next(IReadOnlyList<Message> messages) => messages.Last(m => m is not SystemMessage) switch
        {
            ToolResultMessage { ToolName: "projects_look" } => FauxApi.Message(new TextContent("**Payments** has one open thread, *Migrate refunds*. It waits for you: should the old refund window stay?")),
            ToolResultMessage => FauxApi.Message(new TextContent("I passed it on.")),
            UserMessage m when m.PreviewText().Contains("outside_message") => FauxApi.Message(new ToolCall { Id = "a1", Name = "conversation_message", Arguments = new JsonObject { ["to"] = System.Text.RegularExpressions.Regex.Match(m.PreviewText(), "reply_to=\"([^\"]+)\"").Groups[1].Value, ["text"] = "Refunds ship on Friday." } }),
            UserMessage m when m.PreviewText().Contains("another conversation: Payments") => FauxApi.Message(new TextContent("Payments says that refunds ship on Friday.")),
            UserMessage m when m.PreviewText().Contains("How is") => FauxApi.Message(new ToolCall { Id = "l1", Name = "projects_look", Arguments = new JsonObject { ["project"] = "Payments" } }),
            _ => FauxApi.Message(new ToolCall { Id = "m1", Name = "conversation_message", Arguments = new JsonObject { ["to"] = "Payments", ["text"] = "When do refunds ship?" } }),
        };
        for (var i = 0; i < 12; i++) d.Model.Reply((messages, _) => Next(messages));

        d.Window.KeyPressQwerty(PhysicalKey.N, (OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control) | RawInputModifiers.Shift);
        await d.Until(() => d.Main.Session is { IsConversation: true, IsOpening: false }, "the conversation");
        Assert.Empty(d.Main.Folders);
        await d.ShotAsync("conversation-new");
        d.Send("How is the payments project doing?");
        await d.Until(() => d.Session.Items.OfType<TextItem>().Any(t => t.Text.Contains("one open thread")), "the state of the project");
        await d.Idle();
        d.Send("Ask them when refunds ship.");
        await d.Until(() => d.Session.NeedsYou, "the question before sending");
        await d.ShotAsync("conversation-asks");
        d.Session.CurrentDialog!.Choices[0].Pick.Execute(null);
        await d.Until(() => d.Session.Items.OfType<TextItem>().Any(t => t.Text.Contains("ship on Friday")), "the answer from the project");
        await d.Idle();
        Assert.True(d.Session.IsConversation); // The project opened in the background.
        await d.ShotAsync("conversation-answered");
        Assert.Equal("How is the payments project doing?", Assert.Single(d.Main.Conversations.Rows).Title);
        Assert.Empty(d.Main.Folders);
        // A new session or project does not start in the place where conversations keep their files.
        var asked = false;
        d.Main.PickFolderRequested += () => asked = true;
        await d.Main.NewCommand.ExecuteAsync(null);
        Assert.True(asked);
        await d.Main.OpenProjectCommand.ExecuteAsync(d.Main.Projects.Single());
        await d.Idle();
        Assert.Contains(d.Session.Items.OfType<NoticeItem>(), n => n.Text.Contains("When do refunds ship?"));
        await d.ShotAsync("conversation-project");
    });

    /// <param name="busy">The window is busy until the answer is there, so it hears nothing of the run.</param>
    [Theory, InlineData(false), InlineData(true)]
    public Task A_message_opens_a_closed_conversation_in_the_background(bool busy) => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        d.Model.Reply("Noted.").Reply("The guide is done, so I can plan the release.");
        await d.Main.NewConversationCommand.ExecuteAsync(null);
        d.Send("Tell me when the guide is done");
        await d.Until(() => d.Session.Items.OfType<TextItem>().Any(), "the answer");
        await d.Idle();
        await d.Until(() => d.Main.Conversations.All.Any(r => r.Saved is not null), "the saved conversation");
        await d.Main.CloseSessionCommand.ExecuteAsync(d.Main.Conversations.All.Single());
        var me = Assert.Single(d.Harness.Conversations.List());
        Assert.Equal("Tell me when the guide is done", me.Title);
        d.Harness.Conversations.Send(me.Id, new("docs", "Docs", "The guide is done.", 1, DateTimeOffset.UtcNow));
        if (busy)
        {
            await d.Until(() => d.Main.Conversations.All.Single().Open is not null, "the conversation to open");
            Assert.True(SpinWait.SpinUntil(() => d.Model.Requests.Count == 2, 20_000));
            Thread.Sleep(500);
        }
        await d.Until(() => d.Main.Conversations.All.Single() is { IsUnread: true, IsRunning: false }, "the conversation to answer");
        Assert.Null(d.Main.Session);
        await d.ShotAsync("conversation-unread");
        d.Main.Confirm = (_, _) => Task.FromResult(true);
        await d.Main.DeleteCommand.ExecuteAsync(d.Main.Conversations.All.Single());
        Assert.Empty(Directory.GetDirectories(d.Harness.Conversations.Root).Where(x => Path.GetFileName(x) != "files"));
    });

    [Fact]
    public Task A_default_provider_and_model_start_new_sessions() => TestApp.Run(async () =>
    {
        await using var d = new Desk(theme: AppTheme.Dark, prepare: d => d.Harness.Services.Models.Register("other", new JsonObject
        {
            ["name"] = "Other", ["baseUrl"] = "http://other", ["api"] = FauxApi.ApiId, ["apiKey"] = "key",
            ["models"] = new JsonArray(new JsonObject { ["id"] = "o-1", ["name"] = "Other: One" }, new JsonObject { ["id"] = "o-2", ["name"] = "Other: Two" }),
        }));
        await d.Main.NewSessionAsync(d.Cwd);
        Assert.Equal("Faux Large", d.Session.ModelName);
        var settings = d.Main.Settings;
        d.Main.ShowSettingsCommand.Execute(null);
        await settings.ShowCommand.ExecuteAsync(SettingsSection.Model);
        Assert.Equal("faux", settings.DefaultProvider!.Value);
        settings.DefaultProvider = settings.ModelProviders.Single(p => p.Value == "other");
        // The provider's name in front of the model's would only repeat it.
        Assert.Equal("One", settings.DefaultModelName);
        settings.PickDefaultModelCommand.Execute(null);
        Assert.Equal(["One", "Two"], d.Main.PaletteItems.Select(i => i.Title));
        await d.ShotAsync("default-model");
        await d.Main.RunPalette(d.Main.PaletteItems[1]);
        Assert.Equal(("other", "o-2"), (d.Harness.GetSetting("defaultProvider")!.GetValue<string>(), d.Harness.GetSetting("defaultModel")!.GetValue<string>()));
        await d.ShotAsync("settings-model-dark");
        await settings.ShowCommand.ExecuteAsync(SettingsSection.Providers);
        Assert.Equal("Other", settings.Connected.Single(p => p.IsDefault).Name);
        await d.ShotAsync("settings-connected-dark");
        // The empty session follows the new default, and a chosen model can become the default from its session.
        await d.Until(() => d.Session.ModelName == "Two", "the open session to follow");
        d.Main.OpenModelsCommand.Execute("faux small");
        await d.Main.RunPalette(null);
        Assert.Equal("o-2", settings.DefaultModel!.Id);
        d.Main.OpenModelsCommand.Execute(null);
        await d.Main.RunPalette(d.Main.PaletteItems.Single(i => i.Icon == "star"));
        Assert.Equal("faux-2", settings.DefaultModel!.Id);
    });

    [Fact]
    public Task Full_screen_has_a_way_back() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        await d.Main.NewSessionAsync(d.Cwd);
        d.Window.WindowState = Avalonia.Controls.WindowState.Maximized;
        d.Window.KeyPressQwerty(PhysicalKey.F11, RawInputModifiers.None);
        Assert.Equal(Avalonia.Controls.WindowState.FullScreen, d.Window.WindowState);
        var exit = await d.FindAsync<Avalonia.Controls.Button>("ExitFullScreen");
        Assert.True(exit.IsVisible);
        Assert.Empty(TitleBars(d));
        exit.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        Assert.Equal(Avalonia.Controls.WindowState.Maximized, d.Window.WindowState);
        Assert.False(exit.IsVisible);
        Assert.NotEmpty(TitleBars(d));
    });

    private static List<Avalonia.Visual> TitleBars(Desk d) =>
        [.. Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(d.Window).Where(v => Avalonia.Controls.Chrome.WindowDecorationProperties.GetElementRole(v) == WindowDecorationsElementRole.TitleBar)];

    [Fact]
    public Task A_running_thread_shows_its_work_live() => TestApp.Run(async () =>
    {
        await using var d = new Desk(prepare: d => d.Harness.Projects.Create("Live", null, [d.Cwd]));
        await d.Main.OpenProjectCommand.ExecuteAsync(d.Main.Projects.Single());
        var go = Path.Combine(d.Cwd, "go");
        d.Model.Reply((_, _) => FauxApi.Message(new TextContent("I'll wait for the file first."), new ToolCall { Id = "c1", Name = "bash", Arguments = new JsonObject { ["command"] = "while [ ! -f go ]; do sleep 0.1; done; echo found" } }))
            .Reply("The file is there.");
        d.Send("/thread new Wait for the file");
        var project = d.Main.Project!;
        await d.Until(() => project.Groups.Any(g => g.Title == "Working"), "the thread to work");
        project.OpenCommand.Execute(project.Groups.Single().Threads.Single());
        await d.Until(() => project.StatusText?.StartsWith("Run while") == true, "the running command");
        Assert.Equal(["", "Run"], project.Activity.Select(a => a.Verb));
        Assert.True(project.IsWorking);
        File.WriteAllText(go, "");
        await d.Until(() => project.Status == "Finished", "the thread to finish");
        Assert.Contains(project.Messages, m => m.Text == "The file is there.");
        // The thread's own session belongs to the project and not into the list of sessions.
        await d.Main.LoadAsync();
        Assert.DoesNotContain(d.Main.Folders.SelectMany(f => f.All), r => r.Title.Contains("Wait for"));
    });

    [Fact]
    public Task A_local_server_connects_and_answers() => TestApp.Run(async () =>
    {
        using var server = new LocalServer();
        await using var d = new Desk(withModel: false);
        var settings = d.Main.Settings;
        await d.Main.ShowProvidersCommand.ExecuteAsync(null);
        // No session is open, so the app itself has to know the servers.
        await d.Until(() => settings.Local.Any(p => p.Id == "lm-studio"), "the local servers");
        Assert.DoesNotContain(settings.Others, p => p.Server is not null);
        await d.Until(() => settings.Local.Where(p => p.Address is not null).All(p => p.IsRunning is not null), "the first check");
        await d.ShotAsync("local-start");

        async Task Connect(string address)
        {
            settings.EnterKeyCommand.Execute(settings.Local.Single(p => p.Id == "lm-studio"));
            await d.Until(() => settings.LoginDialog is { IsSecret: false }, "the address question");
            settings.LoginDialog!.Text = address;
            await d.ShotAsync("local-address");
            settings.LoginDialog.SubmitCommand.Execute(null);
            await d.Until(() => settings.LoginDialog is { IsSecret: true }, "the key question");
            settings.LoginDialog!.SubmitCommand.Execute(null);
        }
        await Connect("127.0.0.1:1");
        await d.Until(() => settings.LoginError is not null, "the error");
        Assert.Contains("does not answer", settings.LoginError);
        await d.ShotAsync("local-off");
        await Connect(server.Url);
        await d.Until(() => !settings.IsSigningIn, "the connection");
        var row = settings.Local.Single(p => p.Id == "lm-studio");
        Assert.Equal((true, true, 2), (row.IsConnected, row.IsRunning, row.ModelCount));
        settings.UseByDefaultCommand.Execute(row);
        await d.Until(() => settings.DefaultModel?.Provider == "lm-studio", "the default");
        await d.ShotAsync("local-connected");
        d.Main.State.Theme = AppTheme.Dark;
        settings.SetThemeCommand.Execute(AppTheme.Dark);
        await d.ShotAsync("local-connected-dark");
        d.Main.CloseSettingsCommand.Execute(null);

        await d.Main.NewSessionAsync(d.Cwd);
        Assert.Equal("lm-studio", d.Session.Conversation!.Session.Model?.Provider);
        d.Send("Hello");
        await d.Until(() => d.Session.Items.OfType<TextItem>().Any(t => t.Text.Contains("from this computer")), "the local answer");
        await d.Idle();
        await d.ShotAsync("local-chat");
        // Another session comes and goes without taking the models away.
        var first = d.Session;
        await d.Main.NewSessionAsync(d.Cwd);
        SessionRow? Other() => d.Main.Folders.SelectMany(f => f.All).FirstOrDefault(r => r.Open is not null && r.Open != first);
        await d.Until(() => Other() is not null, "the second session in the sidebar");
        await d.Main.CloseSessionCommand.ExecuteAsync(Other()!);
        Assert.Equal(2, d.Harness.Models.GetModels("lm-studio").Count);
        Assert.Equal("Free", first.CostText);
    });

    [Fact]
    public Task Computer_use_is_set_up_and_shown() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        var settings = d.Main.Settings;
        d.Main.ShowSettingsCommand.Execute(null);
        await settings.ShowCommand.ExecuteAsync(SettingsSection.Computer);
        Assert.Equal(("Ask first", null), (settings.ComputerMode!.Label, settings.VisionModel));
        await d.ShotAsync("computer-settings");
        settings.PickVisionModelCommand.Execute(null);
        await d.ShotAsync("computer-models");
        d.Main.PaletteQuery = "Faux Small";
        await d.Main.PaletteItems.Single().Run();
        d.Main.IsPalette = false;
        settings.ComputerMode = SettingsViewModel.ComputerChoices[1];
        var saved = ComputerUseConfig.Load(d.Harness.AgentDir);
        Assert.Equal((ComputerUseMode.Look, "faux/faux-2"), (saved.Mode, saved.VisionModel));
        Assert.Equal("Faux Small", settings.VisionModelName);
        d.Main.CloseSettingsCommand.Execute(null);

        // A new conversation starts as chosen and says so until it is turned off.
        await d.Main.NewSessionAsync(d.Cwd);
        await d.Until(() => d.Session.UI.ComputerAccess == "Can see the screen", "the notice");
        await d.ShotAsync("computer-allowed");
        await d.Session.EndComputerAccessCommand.ExecuteAsync(null);
        await d.Until(() => d.Session.UI.ComputerAccess is null, "the notice to go");
    });

    [Fact]
    public void Costs_tell_small_free_and_unknown_apart()
    {
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        Assert.Equal(["$0", "under $0.0001", "$0.00043", "$0.0043", "$0.04", "$12.30"], new[] { 0m, 0.00001m, 0.00043m, 0.0043m, 0.04m, 12.3m }.Select(ProjectView.Money));
        Assert.Equal("Nothing yet", SessionViewModel.Cost(new(0, 0, 0, 0, 0)));
        Assert.Equal("Free", SessionViewModel.Cost(new(10, 1, 0, 0, 0)));
        Assert.Equal("Price unknown", SessionViewModel.Cost(new(10, 1, 0, 0, 0, UnpricedTokens: 11)));
        Assert.Contains("not included", SessionViewModel.Note(new(10, 1, 0, 0, 0.1m, UnpricedTokens: 5)));
    }

    [Fact]
    public Task The_palette_finds_models() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        await d.Main.NewSessionAsync(d.Cwd);
        d.Main.OpenPalette();
        await d.ShotAsync("palette");
        d.Main.OpenModelsCommand.Execute("faux small");
        await d.Main.RunPalette(null);
        Assert.Equal("Faux Small", d.Session.ModelName);
    });

    [Fact]
    public Task A_long_list_of_models_stays_quick() => TestApp.Run(async () =>
    {
        await using var d = new Desk(theme: AppTheme.Dark, prepare: d => d.Harness.Models.Credentials.ModifyAsync("openrouter", _ => Task.FromResult<Credential?>(Credential.ApiKey("test"))).GetAwaiter().GetResult());
        await d.Main.NewSessionAsync(d.Cwd);
        Assert.True(d.Harness.Models.Available.Count > 300);
        d.Main.Settings.DefaultProvider = d.Main.Settings.ModelProviders.Single(c => c.Value == "openrouter");
        d.Main.Settings.PickDefaultModelCommand.Execute(null);
        var first = d.Main.PaletteItems[0];
        Assert.EndsWith(", default", first.Detail);
        // Names that start with the letters come before those that only contain them, such as "Claude".
        d.Main.PaletteQuery = "de";
        Assert.All(d.Main.PaletteItems.Take(5), i => Assert.StartsWith("DeepSeek", i.Title));
        await d.ShotAsync("models-de");
        d.Main.PaletteQuery = "claude de";
        Assert.All(d.Main.PaletteItems, i => Assert.Contains("Claude", i.Title));
        d.Main.PaletteQuery = "no such model";
        Assert.Empty(d.Main.PaletteItems);
        // Typing filters what was collected when the list opened. Building it again read the settings for every model.
        d.Main.PaletteQuery = "";
        Assert.Same(first, d.Main.PaletteItems[0]);
        d.Main.PaletteQuery = "deepseek";
        var pick = d.Main.PaletteItems[0].Title;
        await d.Main.RunPalette(null);
        Assert.Equal(pick, d.Main.Settings.DefaultModelName);
    });

    [Theory]
    [InlineData("Thread #8 is on it.", "Thread #8=8")]
    [InlineData("I've redirected thread #7: it rebuilds.", "thread #7=7")]
    [InlineData("Threads #7, #8 and #99 run.", "#7=7|#8=8")]
    [InlineData("#7 Pack the app: finished", "#7=7")]
    [InlineData("PRs #7 and #8, issue #7, fixes #8, shop/web#7, page#8 and &#8;", "")]
    [InlineData("PR #7 comes from thread #8", "thread #8=8")]
    [InlineData("#77 and # 7", "")]
    public void Mentions_of_threads_are_found(string text, string links)
    {
        var parts = ThreadMentions.Split(text, id => id is 7 or 8).ToList();
        Assert.Equal(text, string.Concat(parts.Select(p => p.Text)));
        Assert.Equal(links, string.Join('|', parts.Where(p => p.Thread is not null).Select(p => $"{p.Text}={p.Thread}")));
    }

    [Theory, InlineData(AppTheme.Light), InlineData(AppTheme.Dark)]
    public Task A_mention_of_a_thread_opens_it(AppTheme theme) => TestApp.Run(async () =>
    {
        await using var d = new Desk(theme: theme, prepare: d =>
        {
            var p = d.Harness.Projects.Create("Flowify", null, [d.Cwd]);
            foreach (var title in new[] { "Package the desktop app", "Make the panel easy to hide" })
                p.CreateThread(id => new() { Id = id, Title = title, Task = title, State = ThreadState.Resolved, Directory = d.Cwd });
        });
        await d.Main.OpenProjectCommand.ExecuteAsync(d.Main.Projects.Single());
        await d.Until(() => d.Main.Project is { Groups.Count: > 0 }, "threads");
        d.Model.Reply((_, _) => FauxApi.Message(new ToolCall { Id = "t1", Name = "project_read_thread", Arguments = new() { ["thread"] = 2 } }, new ToolCall { Id = "t2", Name = "project_start_thread", Arguments = new() { ["title"] = "Add a release workflow", ["task"] = "Do it.", ["suggest"] = true } }));
        d.Model.Reply("**Thread #3** can add the release workflow, like PR #1 did. I also looked at thread #2:\n\n- #1 packaged the app\n- #40 does not exist");
        d.Send("What does thread #2 do? Add releases too.");
        await d.Until(() => d.Session.Items.OfType<TextItem>().Any(), "the answer");
        await d.Idle();
        List<(string Text, Button Button)> Links() => [.. d.Window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("inlineLink") && b.IsEffectivelyVisible && b.Content is TextBlock)
            .Select(b => (((TextBlock)b.Content!).Text ?? "", b))];
        void Click(string text) { var b = Links().First(l => l.Text == text).Button; b.Command?.Execute(b.CommandParameter); b.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); }
        d.Session.ToggleStepsCommand.Execute(d.Session.Work);
        d.Session.UI.Notify("#1 Package the desktop app: finished", Extensibility.NotifyLevel.Info);
        await d.Until(() => d.Session.Items.Last() is NoticeItem, "the notice");
        await d.ShotAsync($"mentions-{theme}");
        Assert.Equal(["thread #2", "#2", "Add a release workflow", "Thread #3", "thread #2", "#1", "#1"], Links().Select(l => l.Text));

        // The side opens by itself, on the thread, also when that one is resolved.
        d.Main.PanelOpen = false;
        Click("#1");
        Assert.True(d.Main.PanelOpen);
        Assert.Equal(1, d.Main.Project!.Selected!.Id);
        d.Main.Project.Reply = "Not sent yet";
        Click("#1");
        Assert.Equal("Not sent yet", d.Main.Project.Reply);
        // The link in a row opens the thread and leaves the row closed.
        Click("Add a release workflow");
        Assert.Equal(3, d.Main.Project.Selected.Id);
        Assert.All(d.Session.Items.OfType<ToolItem>(), t => Assert.False(t.IsExpanded));
        await d.ShotAsync($"mention-open-{theme}");
        // Copied text keeps the words of its links.
        var answer = d.Window.GetVisualDescendants().OfType<LinkedTextBlock>().First(b => b.IsEffectivelyVisible && b.Inlines!.Text!.Contains("can add"));
        answer.SelectAll();
        answer.Copy();
        await d.Until(() => d.Window.Clipboard!.TryGetTextAsync().Result?.StartsWith("Thread #3 can add") == true, "the copied text");
        Assert.Equal("Thread #3 can add the release workflow, like PR #1 did. I also looked at thread #2:", await d.Window.Clipboard!.TryGetTextAsync());
        (answer.SelectionStart, answer.SelectionEnd) = (5, answer.SelectionEnd);
        Assert.EndsWith("looked at thread #2:", answer.SelectedWords);
    });

    [Theory, InlineData(AppTheme.Light), InlineData(AppTheme.Dark)]
    public Task Projects_show_threads_questions_and_memory(AppTheme theme) => TestApp.Run(async () =>
    {
        await using var d = new Desk(theme: theme, prepare: d =>
        {
            var p = d.Harness.Projects.Create("Checkout rewrite", "Move checkout to the new payment service without downtime.", [d.Cwd]);
            ProjectThread Make(string title, ThreadState state, string text, params (string, string)[] steps) => p.CreateThread(id => new()
            {
                Id = id, Title = title, Task = title, State = state, Directory = d.Cwd, LastText = text, Steps = [.. steps.Select(s => new Step(s.Item1, s.Item2))],
            });
            var ask = Make("Choose the retry policy", ThreadState.WaitingOnYou, "The payment service allows retries for 24 hours.", ("Read the payment API", "done"), ("Compare policies", "doing"), ("Write the client", "todo"));
            p.UpdateThread(ask.Id, t => t with { Decisions = [new Decision { Id = "d1", Question = "How often should a failed payment be retried?", Options = ["Three times over an hour", "Once, then ask the customer"], Recommended = 0 }] });
            p.AppendTranscript(ask.Id, Author.Coordinator, null, "Find out how failed payments should be retried.");
            p.AppendTranscript(ask.Id, Author.Thread, null, "The service allows retries for **24 hours**. Most shops stop after an hour.");
            var busy = Make("Add idempotency keys", ThreadState.Working, "");
            p.AppendTranscript(busy.Id, Author.Coordinator, null, Prompts.Task("Add idempotency keys\n\n- One key per payment\n- Keep it on a retry", ["No payment may ever run twice."]));
            p.AppendActivity(busy.Id, ActivityKind.Tool, Path.Combine(d.Cwd, "src", "PaymentClient.cs"), "read");
            p.AppendActivity(busy.Id, ActivityKind.Text, "The client has one place that sends requests, so the key belongs there.");
            p.AppendActivity(busy.Id, ActivityKind.Tool, "dotnet test --filter Payments", "bash");
            p.AppendActivity(busy.Id, ActivityKind.Problem, "Failed! 2 of 31 tests failed.");
            p.AppendActivity(busy.Id, ActivityKind.Tool, "npm run dev", "bash");
            var failed = Make("Update the changelog", ThreadState.Failed, "");
            p.UpdateThread(failed.Id, t => t with { Usage = new(150_000, 4_000, 30_000, 0, 0.0043m), Error = "The provider answered 402: insufficient balance." });
            var stopped = Make("Draw the flow chart", ThreadState.Idle, "");
            p.UpdateThread(stopped.Id, t => t with { Stopped = true });
            Make("Remove the old gateway", ThreadState.Suggested, "");
            Make("Map error codes", ThreadState.Resolved, "All 31 codes have a message.");
            p.Instructions = "Never call the live payment service.";
            p.Memory.Write("payments.md", "Sandbox keys are in `.env.test`.", "new");
        });
        d.Model.Reply("Two threads are running. One needs your answer on retries.");
        await d.Main.OpenProjectCommand.ExecuteAsync(d.Main.Projects.Single());
        await d.Until(() => d.Main.Project is { Groups.Count: > 0 }, "threads");
        Assert.True(d.Session.IsNew);
        // Opening a project marks threads that nobody runs as interrupted, so this one goes to work afterwards.
        var store = d.Harness.Projects.List().Single();
        await d.Until(() => d.Main.Project!.Groups.Any(g => g.Title == "Interrupted"), "the interrupted thread");
        var now = DateTimeOffset.UtcNow;
        var working = store.ListThreads().First(t => t.Title == "Add idempotency keys").Id;
        store.WritePulse(working, new(now.AddMinutes(-9), now.AddMinutes(-4), now.AddMinutes(-4), "npm run dev", "bash"));
        store.UpdateThread(working, t => t with { State = ThreadState.Working });
        d.Main.Project!.Refresh();
        Assert.Equal(["Waiting on you", "Failed", "Working", "Suggested", "Stopped", "Resolved"], d.Main.Project.Groups.Select(g => g.Title));
        await d.ShotAsync($"project-{theme}");
        d.Window.Width = 2200;
        await d.ShotAsync($"wide-{theme}");
        d.Window.Width = 1280;
        var row = d.Main.Project!.Groups.SelectMany(g => g.Threads).Single(t => t.Title == "Choose the retry policy");
        d.Main.Project.OpenCommand.Execute(row);
        await d.ShotAsync($"thread-{theme}");
        Assert.Equal(2, d.Main.Project.Answers.Count);
        // The question of a thread is reached from the message box, and a refresh leaves the keyboard on its answer.
        (await d.FindAsync<TextBox>("Input")).Focus();
        d.Window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Shift);
        d.Window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
        d.Main.Project.Refresh();
        Assert.Equal("Once, then ask the customer", ((d.Window.FocusManager?.GetFocusedElement() as Button)?.DataContext as AnswerRow)?.Text);
        ThreadRow Row(string title) => d.Main.Project!.Groups.SelectMany(g => g.Threads).Single(t => t.Title == title);
        // A working thread shows what it does, and says so when nothing has moved for long.
        d.Main.Project.OpenCommand.Execute(Row("Add idempotency keys"));
        Assert.Equal("Working for 9 min", d.Main.Project.Status);
        Assert.Equal("Run npm run dev, 4 min", d.Main.Project.StatusText);
        Assert.Contains("nothing new for 4 min", d.Main.Project.Warning);
        Assert.Equal(5, d.Main.Project.Activity.Count);
        Assert.Empty(d.Main.Project.Messages);
        Assert.StartsWith("Add idempotency keys", d.Main.Project.Brief);
        Assert.DoesNotContain("quoted_person", d.Main.Project.Brief);
        await d.ShotAsync($"working-{theme}");
        d.Main.Project.OpenCommand.Execute(Row("Update the changelog"));
        Assert.Equal(("Failed", "The provider answered 402: insufficient balance."), (d.Main.Project.Status, d.Main.Project.StatusText));
        await d.ShotAsync($"failed-{theme}");
        d.Main.Project.OpenCommand.Execute(Row("Draw the flow chart"));
        Assert.Equal("Stopped", d.Main.Project.Status);
        Assert.True(d.Main.Project.CanContinue);
        d.Main.Project.BackCommand.Execute(null);
        (await d.FindAsync<Avalonia.Controls.TabControl>("Tabs")).SelectedIndex = 1;
        await d.ShotAsync($"memory-{theme}");
        // What the threads used counts too, not only the coordinator's conversation.
        Assert.Equal(("180k in, 4k out", "$0.0043", "$0.0043"), (d.Main.Project.ThreadTokens, d.Main.Project.ThreadCost, d.Main.Project.TotalCost));
        (await d.FindAsync<Avalonia.Controls.TabControl>("Tabs")).SelectedIndex = 3;
        await d.ShotAsync($"usage-{theme}");
    });
}
