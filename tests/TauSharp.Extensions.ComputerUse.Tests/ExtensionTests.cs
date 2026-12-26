namespace TauSharp.Extensions.ComputerUse.Tests;

[Collection("mouse")] // Only one conversation of a process has the mouse.
public class ExtensionTests
{
    static readonly Model Blind = FauxApi.Model() with { Input = ["text"] };
    const string LocalModel = "faux/faux-2";

    static Task<Harness> Start(IDesktop desktop, ComputerUseConfig config, Model? model = null, string? projectSettings = null, RunMode mode = RunMode.Interactive, Dictionary<string, object?>? flags = null, ExtensionFactory? other = null) =>
        Harness.StartAsync(extensions: [new("computer-use", () => new ComputerUseExtension(() => desktop)), .. other is null ? Array.Empty<ExtensionFactory>() : [other]], model: model ?? Blind, mode: mode, flags: flags, prepare: h =>
        {
            config.Save(h.AgentDir);
            if (projectSettings is not null) h.Dir.Write("project/.tausharp/computer-use.json", projectSettings);
        });

    static ToolResultMessage[] Results(Harness h) => [.. h.Session.Messages.OfType<ToolResultMessage>()];
    static string Last(Harness h) => Results(h).Last().Content.PlainText();

    [Fact]
    public async Task Is_off_until_the_user_turns_it_on()
    {
        await using var h = await Start(new FakeDesktop(), new(), projectSettings: """{"mode": "control"}""");
        Assert.DoesNotContain(h.Session.ActiveTools, t => t is "screen" or "computer");
        ComputerUseConfig.Load(h.AgentDir); // The project's file changed nothing.
        (new ComputerUseConfig { VisionModel = LocalModel }).Save(h.AgentDir);
        await h.Session.PromptAsync("/computer look");
        Assert.Contains("screen", h.Session.ActiveTools); Assert.DoesNotContain("computer", h.Session.ActiveTools);
        await h.Session.PromptAsync("/computer control");
        Assert.Contains("computer", h.Session.ActiveTools);
        await h.Session.PromptAsync("/computer off");
        Assert.DoesNotContain(h.Session.ActiveTools, t => t is "screen" or "computer");
    }

    /// <summary>Answers menus with the option that starts with the next answer.</summary>
    public class Answers : System.Reflection.DispatchProxy
    {
        Queue<string> _next = [];
        public List<string> Questions { get; } = [];
        internal static Answers Give(Harness h, params string[] answers)
        {
            var ui = Create<IExtensionUI, Answers>();
            h.Session.UI = ui;
            var a = (Answers)(object)ui;
            a._next = new(answers);
            return a;
        }
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method!.Name != "SelectAsync") return method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
            Questions.Add((string)args![0]!);
            var answer = _next.Dequeue();
            return Task.FromResult<string?>(((IReadOnlyList<string>)args[1]!).First(o => o.StartsWith(answer)));
        }
    }

    [Theory]
    [InlineData("Allow in", ComputerUseMode.Off, true)] [InlineData("Always", ComputerUseMode.Control, true)] [InlineData("Only", ComputerUseMode.Off, false)]
    public async Task The_agent_asks_and_then_has_the_tools_in_the_same_run(string answer, ComputerUseMode saved, bool control)
    {
        var desktop = new FakeDesktop();
        await using var h = await Start(desktop, new() { VisionModel = LocalModel });
        var ui = Answers.Give(h, answer);
        Assert.Contains("request_computer_use", h.Session.ActiveTools);
        h.Model.Call("request_computer_use", new() { ["reason"] = "Draw a puppy in Paint" });
        if (control) h.Model.Call("computer", new() { ["steps"] = new JsonArray(new JsonObject { ["action"] = "click", ["x"] = 10, ["y"] = 10 }) });
        h.Model.Reply("done");
        Assert.Equal("done", await h.AskAsync("Use computer use to draw a puppy in paint"));
        Assert.Contains("Draw a puppy in Paint", ui.Questions.Single());
        Assert.All(Results(h), r => Assert.False(r.IsError, r.Content.PlainText()));
        Assert.Contains("screen", h.Session.ActiveTools); Assert.Equal(control, h.Session.ActiveTools.Contains("computer")); Assert.DoesNotContain("request_computer_use", h.Session.ActiveTools);
        Assert.Equal(control, desktop.Log.Contains("Left down"));
        Assert.Equal(saved, ComputerUseConfig.Load(h.AgentDir).Mode);
    }

    [Fact]
    public async Task A_project_thread_gets_what_its_conversation_has_or_asks()
    {
        var desktop = new FakeDesktop();
        IExtensionApi? api = null;
        await using var h = await Start(desktop, new() { VisionModel = LocalModel }, other: Inline.Of(tau => api ??= tau));
        async Task<AgentSession> Thread()
        {
            var flags = new Dictionary<string, object?>();
            await api!.Events.EmitAsync(EventChannels.SessionFlags, flags);
            return Assert.IsType<AgentSession>(await api.CreateAgentSessionAsync(new() { InMemory = true, Flags = flags, UI = h.Session.UI }));
        }
        Answers.Give(h);
        await using (var asks = await Thread()) { Assert.Contains("request_computer_use", asks.ActiveTools); Assert.DoesNotContain("computer", asks.ActiveTools); }

        await h.Session.PromptAsync("/computer control");
        await using var thread = await Thread();
        Assert.Contains("computer", thread.ActiveTools); Assert.DoesNotContain("request_computer_use", thread.ActiveTools);
        var click = new JsonObject { ["steps"] = new JsonArray(new JsonObject { ["action"] = "click", ["x"] = 10, ["y"] = 10 }) };
        h.Model.Call("computer", (JsonObject)click.DeepClone()).Reply("ok");
        await thread.PromptAsync("go");
        Assert.Contains("Left down", desktop.Log);

        await h.Session.PromptAsync("/computer off");
        desktop.Log.Clear();
        h.Model.Call("computer", click).Reply("ok");
        await thread.PromptAsync("go");
        Assert.Contains("turned this off", thread.Messages.OfType<ToolResultMessage>().Last().Content.PlainText());
        Assert.Empty(desktop.Log);
    }

    [Fact]
    public async Task The_agent_does_not_ask_again_after_a_no()
    {
        await using var h = await Start(new FakeDesktop(), new() { VisionModel = LocalModel });
        Answers.Give(h, "Do not");
        h.Model.Call("request_computer_use", new() { ["reason"] = "Draw" }).Reply("ok");
        await h.AskAsync("go");
        Assert.Contains("did not allow", Last(h)); Assert.Contains("Do not use scripts", Last(h));
        Assert.DoesNotContain(h.Session.ActiveTools, t => t is "screen" or "computer" or "request_computer_use");
    }

    [Fact]
    public async Task A_drawing_is_one_call_with_a_look_at_the_end()
    {
        var desktop = new FakeDesktop();
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Control }, FauxApi.Model()); // Sees pictures itself
        static JsonArray Path(params int[] xy) => [.. xy.Chunk(2).Select(p => (JsonNode)new JsonArray(p[0], p[1]))];
        h.Model.Call("computer", new() { ["look"] = "Is it there?", ["steps"] = new JsonArray(new JsonObject { ["action"] = "open", ["text"] = "paint" }) })
            // The picture is the window at 1400, 200 with 400 x 300 pixels, and positions are in that picture now.
            .Call("computer", new() { ["steps"] = new JsonArray(
                new JsonObject { ["action"] = "draw", ["path"] = Path(100, 100, 120, 100, 120, 110) },
                new JsonObject { ["action"] = "draw", ["path"] = Path(10, 20) }) })
            .Reply("done");
        await h.AskAsync("draw");
        Assert.All(Results(h), r => Assert.False(r.IsError, r.Content.PlainText()));
        Assert.Contains("Picture of 400 x 300", Results(h)[0].Content.PlainText());
        Assert.Single(Results(h)[0].Content.OfType<ImageContent>());
        Assert.Equal(["open paint", "activate paint", "capture 1400,200 400x300",
            "move 1500,300", "Left down", "move 1520,300", "move 1520,310", "Left up",
            "move 1410,220", "Left down", "Left up"], desktop.Log);
        Assert.Contains("Drew a line of 3 points. Drew a line of 1 points.", Last(h));
    }

    [Fact]
    public async Task A_failed_step_says_what_was_done()
    {
        var desktop = new FakeDesktop();
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Control, VisionModel = LocalModel });
        h.Model.Call("computer", new() { ["steps"] = new JsonArray(new JsonObject { ["action"] = "move", ["x"] = 1, ["y"] = 1 }, new JsonObject { ["action"] = "click", ["x"] = 5000, ["y"] = 1 }, new JsonObject { ["action"] = "type", ["text"] = "no" }) }).Reply("ok");
        await h.AskAsync("go");
        Assert.True(Results(h).Single().IsError);
        Assert.Contains("Done: Moved the mouse to 1, 1. Step 2 of 3 failed", Last(h));
        Assert.Equal(["move 3,3"], desktop.Log);
    }

    [Fact]
    public async Task A_very_wide_screen_is_not_reduced_as_much()
    {
        var desktop = new FakeDesktop(new DisplayInfo(new(0, 0, 3440, 1440), true));
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Look }, FauxApi.Model());
        h.Model.Call("screen", []).Reply("ok");
        await h.AskAsync("go");
        Assert.Contains("Screen of 1568 x 656", Last(h));
    }

    [Fact]
    public async Task The_saved_mode_is_only_for_conversations_with_the_user()
    {
        var saved = new ComputerUseConfig { Mode = ComputerUseMode.Control, VisionModel = LocalModel };
        IExtensionApi? api = null;
        await using (var h = await Start(new FakeDesktop(), saved, other: Inline.Of(tau => api ??= tau)))
        {
            Assert.Contains("computer", h.Session.ActiveTools);
            await using var thread = await api!.CreateAgentSessionAsync(new() { InMemory = true }); // How project threads and subagents start
            Assert.DoesNotContain(Assert.IsType<AgentSession>(thread).ActiveTools, t => t is "screen" or "computer" or "request_computer_use");
        }
        await using (var h = await Start(new FakeDesktop(), saved, mode: RunMode.Print)) Assert.DoesNotContain(h.Session.ActiveTools, t => t is "screen" or "computer");
        await using (var h = await Start(new FakeDesktop(), saved, mode: RunMode.Print, flags: new() { ["computer"] = "look" }))
        {
            Assert.Contains("screen", h.Session.ActiveTools); Assert.DoesNotContain("computer", h.Session.ActiveTools);
        }
    }

    [Fact]
    public async Task The_vision_model_describes_the_screen_and_the_conversation_gets_no_picture()
    {
        await using var h = await Start(new FakeDesktop(), new() { Mode = ComputerUseMode.Look, VisionModel = LocalModel });
        h.Model.Call("screen", new() { ["question"] = "Is there an error?" }).ReplyWithRed();
        h.Model.Reply((request, _) => FauxApi.Message(new TextContent("No error.\n" + Pictures.FindRed(request))));
        h.Model.Reply("fine");
        Assert.Equal("fine", await h.AskAsync("look"));

        // The square is at 1500 to 1600, 300 to 400 of 2560 x 1440, and the model works with 1280 x 720.
        Assert.Matches("""^Screen of 1280 x 720\. Active window: Editor\.\s+No error\.\s+Positions \(x, y\):\s+77[3-6], 17[3-6]  red area$""", Last(h));
        var requests = h.Model.Requests.ToArray();
        Assert.All(requests[1..3], r => Assert.Contains("Is there an error?", r.OfType<UserMessage>().Single().Content.PlainText()));
        // First everything, reduced, and then a sharp part.
        Assert.Equal([(1024, 576), (480, 300)], requests[1..3].Select(Pictures.SizeOf));
        Assert.All(new[] { requests[0], requests[3] }, r => Assert.DoesNotContain(r, m => m is UserMessage u && u.Content.OfType<ImageContent>().Any() || m is ToolResultMessage t && t.Content.OfType<ImageContent>().Any()));
    }

    [Fact]
    public async Task A_model_that_writes_longer_than_it_looks_gets_one_larger_picture()
    {
        const string model = "faux/faux-1";
        var desktop = new FakeDesktop();
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Control, VisionModel = model });
        // Set before each request, because a slow build server is measured as well.
        ScreenReader.WritesLongerThanItLooks[model] = true;
        h.Model.Call("screen", new() { ["question"] = "Where is the red square?" }).ReplyWithRed().Reply("ok");
        await h.AskAsync("look");
        ScreenReader.WritesLongerThanItLooks[model] = true;
        h.Model.Call("computer", new() { ["action"] = "move", ["target"] = "the red square" }).ReplyWithRed().Reply("ok");
        await h.AskAsync("go");
        Assert.All(Results(h), r => Assert.False(r.IsError, r.Content.PlainText()));
        var requests = h.Model.Requests.ToArray();
        Assert.Equal([(2400, 1350), (2400, 1350)], new[] { requests[1], requests[4] }.Select(Pictures.SizeOf));
        var to = desktop.Log.Last()[5..].Split(',').Select(int.Parse).ToArray();
        Assert.InRange(to[0], 1544, 1556); Assert.InRange(to[1], 344, 356);
    }

    [Fact]
    public async Task Controls_of_the_system_come_with_every_look_and_are_found_by_name()
    {
        var desktop = new FakeDesktop { Controls = { new("button", "Fill", new(200, 100, 40, 40), "on"), new("field", "File name", new(400, 100, 200, 40), "", "puppy.png"), new("button", "Elsewhere", new(3000, 100, 40, 40)), new("text", "It exists already", new(0, 0, 100, 20)) } };
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Control, VisionModel = LocalModel, OverviewSize = 0 });
        h.Model.Call("screen", new() { ["question"] = "Which tool is on?" }).Reply("None.")
            .Call("computer", new() { ["steps"] = new JsonArray(new JsonObject { ["action"] = "click", ["target"] = "fill" }) }).Reply("ok");
        await h.AskAsync("go");
        Assert.EndsWith("Controls of the active window, from the system (x, y):\n110, 60  button \"Fill\" (on)\n250, 60  field \"File name\" contains \"puppy.png\"\n25, 5  text \"It exists already\"", Results(h)[0].Content.PlainText());
        Assert.Contains("Clicked \"fill\".", Last(h));
        Assert.Contains("move 220,120", desktop.Log); // Without asking the vision model
        Assert.DoesNotContain("Controls", Last(h)); // The window is still the same.
    }

    [Fact]
    public async Task Areas_come_first_with_their_edges()
    {
        var desktop = new FakeDesktop();
        for (var i = 0; i < 95; i++) desktop.Controls.Add(new("button", $"Color {i}", new(10 + i * 20, 100, 16, 16)));
        desktop.Controls.Add(new(ControlInfo.Area, "Using Brush on Canvas", new(400, 300, 1000, 600)));
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Look, VisionModel = LocalModel, OverviewSize = 0 });
        h.Model.Call("screen", new() { ["question"] = "Where is the canvas?" }).Reply("There.").Reply("ok");
        await h.AskAsync("go");
        Assert.Contains("from the system (x, y):\n450, 300  area \"Using Brush on Canvas\" (from 200, 150 to 700, 450)\n", Last(h));
        Assert.EndsWith("6 more. Look at a part of the screen to see those in it.", Last(h));
    }

    [Fact]
    public async Task A_button_in_a_list_item_of_the_same_name_counts_once()
    {
        // As in the shapes of Paint
        var desktop = new FakeDesktop { Controls = { new("item", "Oval", new(200, 100, 22, 22), "selected"), new("button", "Oval", new(202, 102, 20, 20), "on"), new("item", "Line", new(240, 100, 22, 22)), new("button", "Other", new(242, 102, 18, 18)) } };
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Control, VisionModel = LocalModel, OverviewSize = 0 });
        h.Model.Call("screen", new() { ["question"] = "Which shape?" }).Reply("None.")
            .Call("computer", new() { ["steps"] = new JsonArray(new JsonObject { ["action"] = "click", ["target"] = "Oval" }) }).Reply("ok");
        await h.AskAsync("go");
        Assert.EndsWith("(x, y):\n106, 56  button \"Oval\" (selected, on)\n125, 55  item \"Line\"\n125, 55  button \"Other\"", Results(h)[0].Content.PlainText());
        Assert.Contains("move 212,112", desktop.Log); // Without asking the vision model
    }

    static JsonObject Steps(string steps, string? look = null)
    {
        var arguments = new JsonObject { ["steps"] = JsonNode.Parse(steps) };
        if (look is not null) arguments["look"] = look;
        return arguments;
    }

    [Fact]
    public async Task Sets_a_slider_and_tells_what_changed_without_the_vision_model()
    {
        var desktop = new FakeDesktop { Controls = { new("button", "Size", new(600, 100, 40, 40), "disabled"), new("slider", "Size", new(20, 200, 40, 400), "", "3 pixel"), new("button", "Fill", new(200, 100, 40, 40)) } };
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Control, VisionModel = LocalModel });
        h.Model.Call("computer", Steps("""[{"action": "set", "target": "size", "value": 8}]""")).Call("computer", Steps("""[{"action": "set", "target": "Size", "value": 500}]"""))
            .Call("computer", Steps("""[{"action": "set", "target": "Opacity", "value": 5}]""")).Call("screen", new() { ["controls_only"] = true }).Reply("ok");
        await h.AskAsync("go");
        Assert.Contains("Set \"size\" to 8, which it shows as \"8 pixel\".", Results(h)[0].Content.PlainText());
        Assert.EndsWith("Controls that changed (x, y):\n20, 200  slider \"Size\" contains \"8 pixel\"", Results(h)[0].Content.PlainText());
        Assert.Contains("Set \"Size\" to 100, which", Results(h)[1].Content.PlainText());
        Assert.True(Results(h)[2].IsError); Assert.Contains("There are: Size", Results(h)[2].Content.PlainText());
        Assert.Contains("button \"Fill\"", Last(h)); Assert.Contains("contains \"100 pixel\"", Last(h));
        Assert.DoesNotContain(desktop.Log, l => l.StartsWith("capture"));
    }

    [Theory]
    [InlineData(9.5, true)] [InlineData(120, false)]
    public async Task Tells_once_that_a_local_vision_model_is_slow(double speed, bool warns)
    {
        const string Slow = "faux/faux-3";
        await using var h = await Start(new FakeDesktop(), new() { Mode = ComputerUseMode.Look, VisionModel = Slow, OverviewSize = 0 }, FauxApi.Model("faux-3") with { Input = ["text"], BaseUrl = "http://localhost:1234/v1" });
        try
        {
            ScreenReader.WritingSpeed[Slow] = speed;
            h.Model.Call("screen", new() { ["question"] = "Which color?" }).Reply("Blue.").Call("screen", new() { ["question"] = "Which color?" }).Reply("Blue.").Reply("ok");
            await h.AskAsync("go");
            Assert.Equal(warns, Results(h)[0].Content.PlainText().Contains("very slow")); Assert.DoesNotContain("very slow", Last(h));
        }
        finally { ScreenReader.WritingSpeed.TryRemove(Slow, out _); }
    }

    [Fact]
    public async Task Maximizes_the_window_with_a_title_or_the_one_in_front()
    {
        var desktop = new FakeDesktop { Windows = { new(1, "Editor", new(0, 0, 500, 500)), new(2, "Untitled - Paint", new(100, 100, 500, 500)) } };
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Control, VisionModel = LocalModel });
        h.Model.Call("computer", Steps("""[{"action": "maximize"}, {"action": "maximize", "text": "Paint"}]""")).Reply("ok");
        await h.AskAsync("go");
        Assert.Equal(["maximize Editor", "activate Untitled - Paint", "maximize Untitled - Paint"], desktop.Log.Where(l => l.Contains("imize") || l.StartsWith("activate")));
    }

    [Fact]
    public async Task A_look_after_drawing_sends_only_the_canvas_in_one_request()
    {
        var desktop = new FakeDesktop { Controls = { new("button", "Fill", new(200, 100, 40, 40)), new(ControlInfo.Area, "Canvas", new(400, 300, 1500, 1000)) } };
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Control, VisionModel = LocalModel });
        (int, int) size = default;
        h.Model.Call("computer", Steps("""[{"action": "drag", "x": 300, "y": 200, "to_x": 400, "to_y": 300}]""", "Is there a circle?"))
            .Reply((request, _) => { size = Pictures.SizeOf(request); return FauxApi.Message(new TextContent("Yes.")); }).Reply("ok");
        await h.AskAsync("go");
        Assert.Equal((1024, 683), size);
        Assert.Contains("The answer is about the part from 200, 150 to 950, 650", Last(h)); Assert.Contains("Yes.", Last(h)); Assert.Contains("button \"Fill\"", Last(h));
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task Brings_a_skill_for_Paint_on_Windows(bool isWindows)
    {
        await using var h = await Harness.StartAsync(extensions: [new("computer-use", () => new ComputerUseExtension(() => new FakeDesktop(), isWindows))], model: Blind, mode: RunMode.Interactive);
        var skill = h.Session.Resources.Skills.SingleOrDefault(s => s.Name == "ms-paint");
        Assert.Equal(isWindows, skill is not null);
        if (skill is not null) Assert.Contains("canvas", File.ReadAllText(skill.FilePath));
        Assert.DoesNotContain(h.Session.Resources.Diagnostics, d => d.Path?.Contains("ms-paint") == true);
    }

    [Fact]
    public async Task A_vision_model_that_repeats_itself_is_stopped()
    {
        await using var h = await Start(new FakeDesktop(), new() { Mode = ComputerUseMode.Look, VisionModel = LocalModel, OverviewSize = 0 });
        h.Model.Call("screen", new() { ["question"] = "Which colors?" }).Reply("Many.\n" + string.Concat(Enumerable.Range(0, 400).Select(i => $$"""{"bbox_2d": [{{i}}, 10, {{i + 2}}, 20], "label": "swatch"}""" + "\n"))).Reply("ok");
        await h.AskAsync("look");
        Assert.False(Results(h).Single().IsError, Last(h));
        Assert.Contains("Many.", Last(h));
        Assert.Equal(20, Last(h).Split("swatch").Length - 1);
    }

    [Fact]
    public async Task States_the_edges_of_a_large_area()
    {
        await using var h = await Start(new FakeDesktop(), new() { Mode = ComputerUseMode.Look, VisionModel = LocalModel, OverviewSize = 0 });
        h.Model.Call("screen", new() { ["question"] = "Where is the canvas?" }).Reply("""In the middle. {"bbox_2d": [250, 250, 750, 500], "label": "canvas"}""").Reply("ok");
        await h.AskAsync("look");
        Assert.Contains("640, 270  canvas (from 320, 180 to 960, 360)", Last(h));
    }

    [Fact]
    public async Task A_missing_vision_model_never_sends_the_picture_elsewhere()
    {
        var desktop = new FakeDesktop();
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Look, VisionModel = "lm-studio/gone" }, FauxApi.Model()); // This conversation's model takes pictures.
        h.Model.Call("screen", []).Reply("ok");
        await h.AskAsync("look");
        Assert.True(Results(h).Single().IsError);
        Assert.Contains("lm-studio/gone is not available", Last(h));
        Assert.Empty(desktop.Log);
    }

    [Fact]
    public async Task Without_a_vision_model_the_conversation_gets_the_picture()
    {
        await using var h = await Start(new FakeDesktop(), new() { Mode = ComputerUseMode.Look }, FauxApi.Model());
        h.Model.Call("screen", []).Reply("ok");
        await h.AskAsync("look");
        using var picture = SkiaSharp.SKBitmap.Decode(Convert.FromBase64String(Results(h).Single().Content.OfType<ImageContent>().Single().Data));
        Assert.Equal((1280, 720), (picture.Width, picture.Height));
    }

    [Fact]
    public async Task Uses_mouse_and_keyboard()
    {
        var desktop = new FakeDesktop();
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Control, VisionModel = LocalModel });
        h.Model.Call("computer", new() { ["action"] = "double_click", ["x"] = 640, ["y"] = 360, ["hold"] = "ctrl" })
            .Call("computer", new() { ["action"] = "click", ["target"] = "the red square" }).ReplyWithRed().ReplyWithRed()
            .Call("computer", new() { ["action"] = "type", ["text"] = "Hello, this is a longer text" })
            .Call("computer", new() { ["action"] = "key", ["text"] = "ctrl+s" })
            .Call("computer", new() { ["action"] = "scroll", ["direction"] = "up", ["amount"] = 2 })
            .Reply("done");
        await h.AskAsync("go");
        Assert.All(Results(h), r => Assert.False(r.IsError, r.Content.PlainText()));
        Assert.Equal(["move 1281,721", "c down", "Left down", "Left up", "Left down", "Left up", "c up", "capture 0,0 2560x1440"], desktop.Log.Take(8));
        var click = desktop.Log[8][5..].Split(',').Select(int.Parse).ToArray();
        Assert.InRange(click[0], 1546, 1554); Assert.InRange(click[1], 346, 354);
        Assert.Equal(["Left down", "Left up", "type Hello, this is a lon", "type ger text", "c down", "s down", "s up", "c up", "scroll 0,-2"], desktop.Log.Skip(9));
        Assert.Null(desktop.Stop); // The stop key is free again after the run.
    }

    [Fact]
    public async Task Does_nothing_when_the_target_is_not_found()
    {
        var desktop = new FakeDesktop();
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Control, VisionModel = LocalModel });
        h.Model.Call("computer", new() { ["action"] = "click", ["target"] = "a unicorn" }).Reply("""{"found": false}""").Reply("""{"found": false}""").Reply("ok");
        await h.AskAsync("go");
        Assert.Contains("was not found", Last(h));
        Assert.Equal(["capture 0,0 2560x1440"], desktop.Log);
    }

    [Fact]
    public async Task Looks_at_the_whole_picture_when_the_reduced_one_does_not_show_the_target()
    {
        var desktop = new FakeDesktop();
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Control, VisionModel = LocalModel });
        h.Model.Call("computer", new() { ["action"] = "click", ["target"] = "the red square" }).Reply("""{"found": false}""").ReplyWithRed().ReplyWithRed().Reply("ok");
        await h.AskAsync("go");
        Assert.False(Results(h).Single().IsError, Last(h));
        Assert.Equal([(1024, 576), (1600, 900), (640, 400)], h.Model.Requests.ToArray()[1..4].Select(Pictures.SizeOf));
    }

    [Fact]
    public async Task Watches_a_window_and_shows_it_to_the_user()
    {
        var desktop = new FakeDesktop { Windows = { new(7, "Report - Editor", new(1400, 200, 400, 300)), new(8, "Mail", new(0, 0, 900, 900)) } };
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Control, VisionModel = LocalModel });
        List<string> shown = [];
        h.Model.Call("screen", new() { ["window"] = "report", ["question"] = "What is red?" })
            .Reply((request, _) => { shown.Add(desktop.Shown); return FauxApi.Message(new TextContent("A square. " + Pictures.FindRed(request))); })
            .Call("computer", new() { ["action"] = "click", ["target"] = "the red square" })
            .Reply((request, _) => { shown.Add(desktop.Shown); return FauxApi.Message(new TextContent(Pictures.FindRed(request))); })
            // Not in the window, so the whole display is next.
            .Call("computer", new() { ["action"] = "move", ["target"] = "the recycle bin" }).Reply("""{"found": false}""").Reply("""{"found": false}""").Reply("""{"found": false}""")
            .Call("screen", new() { ["window"] = "nothing" }).Reply("ok");
        await h.AskAsync("go");
        Assert.Equal(["Report - Editor, no mouse: TauSharp is looking at this window", "Report - Editor, mouse: TauSharp is using this window  ·  Ctrl+Alt+Esc stops"], shown);
        Assert.Equal(["capture 1400,200 400x300", "capture 1400,200 400x300"], desktop.Log.Take(2));
        Assert.Equal(["capture 1400,200 400x300", "capture 0,0 2560x1440"], desktop.Log.TakeLast(2));
        var click = desktop.Log[2][5..].Split(',').Select(int.Parse).ToArray();
        Assert.InRange(click[0], 1546, 1554); Assert.InRange(click[1], 346, 354);
        Assert.Contains("There are: Report - Editor; Mail", Last(h));
        Assert.Equal("", desktop.Shown); // Gone after the run
    }

    [Fact]
    public async Task Converts_positions_on_a_second_display_and_in_a_part()
    {
        var desktop = new FakeDesktop(new(new(0, 0, 1920, 1080), true), new(new(-2560, 100, 2560, 1440), false));
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Control, VisionModel = LocalModel });
        h.Model.Call("screen", new() { ["display"] = 2, ["x"] = 320, ["y"] = 180, ["width"] = 640, ["height"] = 360 }).Reply("""Zoomed. {"bbox_2d": [500, 500, 500, 500], "label": "middle"}""")
            .Call("computer", new() { ["action"] = "move", ["x"] = 640, ["y"] = 360 }).Reply("ok");
        await h.AskAsync("go");
        Assert.Equal(["capture -1920,460 1280x720", "move -1279,821"], desktop.Log);
        Assert.Contains("display 2 of 2", Results(h)[0].Content.PlainText()); Assert.Contains("640, 360  middle", Results(h)[0].Content.PlainText());
    }

    [Fact]
    public async Task The_stop_key_ends_the_run_and_releases_the_mouse()
    {
        var desktop = new FakeDesktop();
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Control, VisionModel = LocalModel });
        h.Model.Call("computer", new() { ["action"] = "type", ["text"] = new string('x', 100_000) }).Reply("never");
        var run = h.Session.PromptAsync("go");
        for (var i = 0; desktop.Stop is null && i < 500; i++) await Task.Delay(10);
        desktop.Stop!();
        await run.WaitAsync(TimeSpan.FromSeconds(10)); await h.Session.WaitForIdleAsync();
        Assert.NotEqual("never", h.Session.LastAssistantText);
        Assert.Null(desktop.Stop);
        Assert.True(desktop.Log.Count < 2000);
    }

    [Fact]
    public async Task Only_one_conversation_uses_the_mouse()
    {
        FakeDesktop one = new(), two = new();
        await using var a = await Start(one, new() { Mode = ComputerUseMode.Control, VisionModel = LocalModel });
        await using var b = await Start(two, new() { Mode = ComputerUseMode.Control, VisionModel = LocalModel });
        var other = "";
        a.Model.Call("computer", new() { ["action"] = "move", ["x"] = 1, ["y"] = 1 }).Reply((_, _) =>
        {
            b.Model.Call("computer", new() { ["action"] = "move", ["x"] = 1, ["y"] = 1 }).Reply("ok");
            b.AskAsync("go").GetAwaiter().GetResult();
            other = Last(b);
            return FauxApi.Message(new TextContent("done"));
        });
        await a.AskAsync("go");
        Assert.Contains("Another conversation", other); Assert.Empty(two.Log);
        b.Model.Call("computer", new() { ["action"] = "move", ["x"] = 1, ["y"] = 1 }).Reply("ok");
        await b.AskAsync("again");
        Assert.Equal(["move 3,3"], two.Log);
    }

    [Theory]
    [InlineData(CoordinateStyle.Normalized)] [InlineData(CoordinateStyle.NormalizedYx)] [InlineData(CoordinateStyle.Pixels)]
    public async Task Choosing_a_model_finds_out_how_it_states_positions(CoordinateStyle style)
    {
        await using var h = await Start(new FakeDesktop(), new());
        h.Model.Reply(style switch
        {
            CoordinateStyle.Normalized => """{"bbox_2d": [695, 256, 745, 344], "label": "red square"}""",
            CoordinateStyle.NormalizedYx => """{"bbox_2d": [256, 695, 344, 745], "label": "red square"}""",
            _ => """{"bbox_2d": [1112, 233, 1192, 313], "label": "red square"}""",
        });
        await h.Session.PromptAsync($"/computer model {LocalModel}");
        Assert.Equal((LocalModel, style), (ComputerUseConfig.Load(h.AgentDir).VisionModel, ComputerUseConfig.Load(h.AgentDir).Coordinates));
    }

    [Fact]
    public void A_curve_is_soft_but_keeps_the_points_and_corners()
    {
        (int X, int Y)[] circle = [(200, 100), (171, 171), (100, 200), (29, 171), (0, 100), (29, 29), (100, 0), (171, 29), (200, 100)];
        var curve = Computer.Curve(circle);
        Assert.All(circle, p => Assert.Contains(p, curve));
        Assert.Equal(curve[0], curve[^1]);
        Assert.All(curve, p => Assert.InRange(Math.Sqrt(Math.Pow(p.X - 100, 2) + Math.Pow(p.Y - 100, 2)), 96, 104));
        // Between two corners there is a straight line.
        var ear = Computer.Curve([(0, 100), (50, 0), (50, 0), (100, 100)]);
        Assert.All(ear, p => Assert.InRange(Math.Abs(p.X - 50) * 2 - p.Y, -2, 2));
        Assert.Equal([(5, 5)], Computer.Curve([(5, 5)]));
        Assert.Equal([(5, 5)], Computer.Curve([(5, 5), (5, 5)]));
    }

    [Fact]
    public void The_inside_of_an_outline_is_covered_and_nothing_else()
    {
        // The letter M: two legs below, and a notch above that splits the first lines.
        (int X, int Y)[] outline = [(0, 0), (50, 60), (100, 0), (100, 150), (70, 150), (70, 90), (30, 90), (30, 150), (0, 150), (0, 0)];
        var lines = Computer.Inside(outline, 4);
        Assert.Equal(5, lines.Count); // Both tips, the middle and both legs
        var covered = lines.SelectMany(line => line.Zip(line.Skip(1), (a, b) => Enumerable.Range(0, 21).Select(i => (X: a.X + (b.X - a.X) * i / 20.0, Y: a.Y + (b.Y - a.Y) * i / 20.0))).SelectMany(p => p)).ToList();
        Assert.DoesNotContain(covered, p => p.X is > 34 and < 66 && p.Y > 94);
        Assert.DoesNotContain(covered, p => p.Y < 40 && Math.Abs(p.X - 50) < 10);
        foreach (var (x, y) in ((int, int)[])[(5, 20), (95, 20), (50, 75), (15, 140), (85, 140)]) Assert.Contains(covered, p => Math.Abs(p.X - x) < 6 && Math.Abs(p.Y - y) < 4);
        // An outline that crosses itself has no holes.
        Assert.Contains(Computer.Inside([(0, 0), (100, 0), (100, 100), (0, 100), (0, 0), (100, 0), (100, 100), (0, 100)], 10).SelectMany(l => l), p => p.X == 100);
    }

    [Fact]
    public async Task A_colored_area_takes_one_step()
    {
        var desktop = new FakeDesktop();
        desktop.Controls.AddRange([new("button", "Orange", new(10, 10, 20, 20)), new("button", "Black", new(50, 10, 20, 20)), new("button", "Black", new(90, 10, 20, 20))]); // One that the user has added
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Control, VisionModel = LocalModel });
        h.Model.Call("computer", (JsonObject)JsonNode.Parse("""{"steps":[{"action":"draw","fill":"Orange","outline":"Black","path":[[100,100],[200,100],[200,150],[100,150]]}]}""")!).Reply("ok");
        await h.AskAsync("go");
        Assert.False(Results(h).Single().IsError, Last(h));
        Assert.Contains("""Drew an area of 5 points in "Orange".""", Last(h));
        int orange = desktop.Log.IndexOf("move 20,20"), black = desktop.Log.IndexOf("move 60,20");
        Assert.InRange(orange, 0, black);
        // The outline and at least one line inside in the first color, then only the outline.
        Assert.True(desktop.Log.Skip(orange + 3).Take(black - orange - 3).Count(l => l == "Left down") >= 2);
        Assert.Single(desktop.Log.Skip(black + 3), l => l == "Left down");
    }

    [Theory]
    [InlineData("""{"action":"drag","path":[[100,100],[200,150]]}""")]
    [InlineData("""{"action":"drag","path":"[[100,100],[200,150]]"}""")]
    [InlineData("""{"action":"drag","path":[100,100,200,150]}""")]
    [InlineData("""{"action":"drag","path":[{"x":100,"y":100},{"x":"200","y":"150"}]}""")]
    [InlineData("""{"action":"drag","x":100,"y":100,"to_x":200,"to_y":150}""")]
    [InlineData("""{"action":"drag","from":[100,100],"to":[200,150]}""")]
    public async Task A_drag_works_in_every_clear_form(string step)
    {
        var desktop = new FakeDesktop();
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Control, VisionModel = LocalModel });
        h.Model.Call("computer", new() { ["steps"] = new JsonArray(JsonNode.Parse(step)) }).Reply("ok");
        await h.AskAsync("go");
        Assert.Contains("Dragged from 100, 100 to 200, 150", Last(h));
        Assert.Contains("Left down", desktop.Log);
    }

    [Fact]
    public async Task A_wrong_drag_is_found_before_the_first_step_and_shown_correctly()
    {
        var desktop = new FakeDesktop();
        await using var h = await Start(desktop, new() { Mode = ComputerUseMode.Control, VisionModel = LocalModel });
        h.Model.Call("computer", (JsonObject)JsonNode.Parse("""{"steps":[{"action":"click","x":5,"y":5},{"action":"drag","to_x_form":654}]}""")!).Reply("ok");
        await h.AskAsync("go");
        Assert.True(Results(h).Single().IsError);
        Assert.Contains("Nothing was done. Step 2 of 2 is wrong", Last(h)); Assert.Contains("[[200, 150], [340, 260]]", Last(h)); Assert.Contains("to_x_form", Last(h));
        Assert.DoesNotContain("Left down", desktop.Log);
    }
}
