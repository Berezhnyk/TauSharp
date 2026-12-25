using System.Text.Json;
using System.Text.Json.Nodes;

namespace TauSharp.Tui.Tests;

/// <summary>
/// Changes the content, resizes, opens overlays, types and uses the mouse at random. What pi's renderers wrote then goes to one terminal
/// and what these renderers write to another. Both must show the same after each step, and have the same scrollback.
/// Golden/generate-renders.mjs records the sessions. TAUSHARP_RENDERS can name another file.
/// </summary>
[Collection("Static state")] // Capabilities and key bindings are static, so these run one after the other
public sealed class RenderTests
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static T Get<T>(JsonNode? node) => node!.GetValue<T>();
    private static string[] Strings(JsonNode? node) => [.. node!.AsArray().Select(Get<string>)];
    private static Func<string, string> Sgr(int open, int close) => text => $"\x1b[{open}m{text}\x1b[{close}m";

    private static readonly SelectListTheme ListTheme = new() { SelectedText = Sgr(1, 22), Description = Sgr(2, 22), ScrollInfo = Sgr(3, 23), NoMatch = Sgr(4, 24) };

    /// <summary>Lines that are cut, not wrapped.</summary>
    private sealed class CutLines(bool isPrompt, string[] lines) : IComponent
    {
        private (int Width, string[] Lines)? _cache;
        private string[] _lines = lines;

        public void Set(string[] lines) => (_lines, _cache) = (lines, null);
        public void Invalidate() => _cache = null;

        public IReadOnlyList<string> Render(int width)
        {
            if (_cache is { } cache && cache.Width == width) return cache.Lines;
            var result = _lines.Select((line, i) => (isPrompt && i == 0 ? LineComposer.PromptStart : "") + AnsiText.Truncate(line, width, "")).ToArray();
            _cache = (width, result);
            return result;
        }
    }

    private static IComponent Item(JsonNode? node) => Get<string>(node![0]) == "img"
        ? new Image("AAAA", "image/png", text => text, new() { ImageId = Get<int>(node[2]), MaxWidthCells = Get<int>(node[3]), MaxHeightCells = Get<int>(node[4]) }, new(Get<int>(node[5]), Get<int>(node[6])))
        : Get<string>(node[0]) == "text" ? new Text(string.Join('\n', Strings(node[1])), 1, 0) : new CutLines(Get<string>(node[0]) == "prompt", Strings(node[1]));

    private static SizeValue? Size(JsonNode? node) => node is null ? null : node.GetValueKind() == JsonValueKind.String ? Get<string>(node) : Get<int>(node);

    private static OverlayOptions Options(JsonObject options)
    {
        var margin = options["margin"];
        return new()
        {
            Width = Size(options["width"]), MinWidth = options["minWidth"]?.GetValue<int>(), MaxHeight = Size(options["maxHeight"]),
            Anchor = options["anchor"] is { } anchor ? Enum.Parse<OverlayAnchor>(Get<string>(anchor).Replace("-", ""), ignoreCase: true) : OverlayAnchor.Center,
            OffsetX = options["offsetX"]?.GetValue<int>() ?? 0, OffsetY = options["offsetY"]?.GetValue<int>() ?? 0, Row = Size(options["row"]), Column = Size(options["col"]),
            Margin = margin is JsonObject sides
                ? new OverlayMargin { Top = sides["top"]?.GetValue<int>() ?? 0, Left = sides["left"]?.GetValue<int>() ?? 0, Bottom = sides["bottom"]?.GetValue<int>() ?? 0, Right = sides["right"]?.GetValue<int>() ?? 0 }
                : margin?.GetValue<int>() ?? 0,
            NonCapturing = options["nonCapturing"]?.GetValue<bool>() ?? false,
        };
    }

    private sealed class Session
    {
        private readonly ManualDispatcher _dispatcher = new();
        private readonly VirtualTerminal _terminal, _expected;
        private readonly TuiBase _tui;
        private readonly Container _document;
        private readonly Input _input = new(new() { Prompt = "> " });
        private readonly List<(IComponent Component, OverlayHandle Handle)> _overlays = [];
        public List<string> Log { get; } = [];
        public string Written { get; private set; } = "";

        public Session(string kind, JsonNode options)
        {
            TerminalCapabilities.Current = new(Get<bool>(options["kitty"]) ? ImageProtocol.Kitty : ImageProtocol.None, true, true);
            int columns = Get<int>(options["cols"]), rows = Get<int>(options["rows"]);
            (_terminal, _expected) = (new(columns, rows), new(columns, rows));
            _expected.Start(_ => { }, () => { });
            _input.OnSubmit = value => Log.Add($"submit {value}");
            _document = new(options["items"]!.AsArray().Select(Item));
            var hardwareCursor = Get<bool>(options["hw"]);
            if (kind == "main") _tui = new MainScreenTui(_terminal, _dispatcher, hardwareCursor);
            else
            {
                var tui = new AltScreenTui(_terminal, _dispatcher, new()
                {
                    WheelScrollLines = Get<int>(options["wheel"]), ScrollToEndIndicator = Get<bool>(options["indicator"]) ? () => Sgr(7, 27)(" End ") : null,
                    OpenUrl = url => Log.Add($"url {url}"), CopySelection = text => { Log.Add($"copy {text}"); return Task.FromResult<string?>(null); },
                }, hardwareCursor);
                _tui = tui;
                if (Get<int>(options["layout"]) is > 0 and var layout)
                {
                    var main = new VStack(
                    [
                        new(new ScrollView(_document, new() { FollowEnd = true, Primary = true, Scrollbar = Enum.Parse<ScrollbarMode>(Get<string>(options["scrollbar"]), ignoreCase: true) }), Basis: 0, Grow: 1),
                        new(_input, Shrink: 0),
                    ], 0);
                    var side = new Text(string.Join('\n', Enumerable.Range(0, 30).Select(i => $"side {i}")), 0, 0);
                    tui.LayoutRoot = layout == 1 ? main : new HStack(
                        [new(main, Basis: 0, Grow: 1), new(new ScrollView(side, new() { Scrollbar = ScrollbarMode.Always, ContainOverscroll = Get<bool>(options["contain"]) }), Basis: 12)], 1);
                }
            }
            _tui.AddChild(_document);
            _tui.AddChild(_input);
            _tui.SetFocus(_input);
            _tui.Start();
            Wait(160);
        }

        private void Wait(int milliseconds)
        {
            for (var i = 0; i < milliseconds; i += 5) _dispatcher.Advance(TimeSpan.FromMilliseconds(5));
        }

        public void Apply(JsonArray step)
        {
            var kind = Get<string>(step[0]);
            switch (kind)
            {
                case "add": _document.InsertChild(Get<int>(step[1]), Item(step[2])); break;
                case "set" when _document.Children[Get<int>(step[1])] is Text text: text.SetText(string.Join('\n', Strings(step[2]))); break;
                case "set": (_document.Children[Get<int>(step[1])] as CutLines)?.Set(Strings(step[2])); break;
                case "del": _document.RemoveChild(_document.Children[Get<int>(step[1])]); break;
                case "size":
                    _expected.Resize(Get<int>(step[1]), Get<int>(step[2]));
                    _terminal.Resize(Get<int>(step[1]), Get<int>(step[2]));
                    break;
                case "ov":
                    var lines = Strings(step[2]);
                    var id = _overlays.Count;
                    IComponent component;
                    if (Get<string>(step[1]) == "text")
                    {
                        component = new Box(1, 0, Sgr(44, 49));
                        ((Box)component).AddChild(new Text(string.Join('\n', lines), 0, 0));
                    }
                    else component = Get<string>(step[1]) == "input" ? new Input(new() { Prompt = "? " })
                        : new SelectList([.. lines.Select((_, i) => new SelectItem($"v{i}", $"Item {i}"))], 4, ListTheme) { OnSelect = item => Log.Add($"select {id} {item.Value}") };
                    _overlays.Add((component, _tui.ShowOverlay(component, Options(step[3]!.AsObject()))));
                    break;
                case "ovh":
                    var handle = _overlays[Get<int>(step[1])].Handle;
                    switch (Get<string>(step[2]))
                    {
                        case "hide": handle.Hide(); break;
                        case "hidden": handle.SetHidden(true); break;
                        case "shown": handle.SetHidden(false); break;
                        case "focus": handle.Focus(); break;
                        case "unfocus": handle.Unfocus(); break;
                        case "unfocusInput": handle.Unfocus(_input); break;
                        case "unfocusNone": handle.Unfocus(null); break;
                    }
                    break;
                case "focus": _tui.SetFocus(Get<string>(step[1]) == "input" ? _input : null); break;
                case "cos": _tui.ClearOnShrink = Get<bool>(step[1]); break;
                case "hw": _tui.ShowHardwareCursor = Get<bool>(step[1]); break;
                case "full": _tui.RequestFullRender(); break;
                case "hideov": _tui.HideOverlay(); break;
                case "flash": ((AltScreenTui)_tui).Flash(Get<string>(step[1])); break;
                case "k":
                    var focused = _tui.FocusedComponent;
                    _terminal.Send(Get<string>(step[1]));
                    // pi draws no frame when a key gives the focus to a component that takes no keys. Here it always does.
                    if (_tui.FocusedComponent != focused) _tui.RequestRender();
                    break;
            }
            if (kind != "k") _tui.RequestRender();
            Wait(kind == "wait" ? Get<int>(step[1]) : 160);
        }

        public void Stop() => _tui.Stop();

        /// <summary>Compares with a recorded frame. Returns what differs.</summary>
        public string? Compare(JsonNode frame)
        {
            Written = _terminal.TakeOutput();
            _expected.Write(Get<string>(frame[0]));
            var expected = Describe(_expected, frame[1]?.ToJsonString() ?? "null", frame[2]!.ToJsonString(), frame[3]?.ToJsonString());
            var focus = _tui.FocusedComponent is not { } focused ? "null" : focused == _input ? "\"input\"" : _overlays.FindIndex(overlay => overlay.Component == focused).ToString();
            var bounds = JsonSerializer.Serialize(_overlays.Select(overlay => overlay.Handle.Bounds is { } box ? new[] { box.Row, box.Column, box.Width, box.Height } : null));
            var actual = Describe(_terminal, focus, bounds, _tui is AltScreenTui alt ? JsonSerializer.Serialize(new object[] { alt.ViewportTop, alt.IsFollowingEnd }) : null);
            return expected == actual ? null : $"pi:\n{expected}\nhere:\n{actual}\nwrote {JsonSerializer.Serialize(Written, Json)}\npi    {frame[0]!.ToJsonString(Json)}";
        }

        private static string Describe(VirtualTerminal terminal, string focus, string bounds, string? view) => string.Join('\n',
        [
            .. terminal.Scrollback.Select(line => $"  ^{line}"), .. terminal.StyledScreen.Select(line => $"  |{line}"), .. terminal.Images.Select(image => $"  {image}"),
            $"  cursor {(terminal.CursorVisible || focus == "\"input\"" ? $"{terminal.CursorRow} {terminal.CursorColumn} {terminal.CursorVisible}" : "hidden")}, focus {focus}, overlays {bounds}, view {view}, alt {terminal.IsAltScreen}",
        ]);
    }

    [Theory]
    [InlineData("main"), InlineData("alt")]
    public void Screen_shows_the_same_as_pi(string kind)
    {
        using var stream = Environment.GetEnvironmentVariable("TAUSHARP_RENDERS") is { Length: > 0 } path ? File.OpenRead(path) : typeof(RenderTests).Assembly.GetManifestResourceStream("renders.json")!;
        var failures = new List<(int Steps, string Text)>();
        var count = 0;
        foreach (var recorded in JsonNode.Parse(stream)!.AsArray().Where(session => Get<string>(session![0]) == kind))
        {
            count++;
            var (steps, frames) = (recorded![2]!.AsArray(), recorded[3]!.AsArray());
            var index = -1;
            string? failure;
            try
            {
                var session = new Session(kind, recorded[1]!);
                failure = session.Compare(frames[0]!);
                for (index = 0; index <= steps.Count && failure is null; index++)
                {
                    if (index < steps.Count) session.Apply(steps[index]!.AsArray());
                    else session.Stop();
                    failure = session.Compare(frames[index + 1]!);
                }
                if (failure is null && !Strings(recorded[4]).SequenceEqual(session.Log)) failure = $"log\npi:   {recorded[4]!.ToJsonString(Json)}\nhere: {JsonSerializer.Serialize(session.Log, Json)}";
            }
            catch (Exception e) when (e is not Xunit.Sdk.XunitException)
            {
                failure = e.ToString();
            }
            if (failure is not null)
                failures.Add((index, $"#{count} {recorded[1]!.ToJsonString(Json)}\nafter {index}: {string.Join(' ', steps.Take(index).TakeLast(8).Select(step => step!.ToJsonString(Json)))}\n{failure}\n"));
        }
        TerminalCapabilities.Reset();
        Assert.NotEqual(0, count);
        Assert.True(failures.Count == 0, $"{failures.Count} of {count} differ\n{string.Join('\n', failures.OrderBy(failure => failure.Steps).Take(int.Parse(Environment.GetEnvironmentVariable("TAUSHARP_GOLDEN_SHOW") ?? "3")).Select(failure => failure.Text))}");
    }
}
