using System.Text.Json;
using System.Text.Json.Nodes;

namespace TauSharp.Tui.Tests;

/// <summary>
/// Sends random keys and clicks to components and compares every state and frame with what pi's components did.
/// Golden/generate-sessions.mjs records the sessions. TAUSHARP_SESSIONS can name another file.
/// </summary>
[Collection("Static state")] // Capabilities and key bindings are static, so these run one after the other
public sealed class SessionTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("tausharp-tui-").FullName;
    private readonly ManualDispatcher _dispatcher = new();
    private static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public SessionTests()
    {
        foreach (var file in (string[])["src/main.ts", "src/util/a.ts", "docs/read me.md", "README.md", "package.json", ".hidden"])
        {
            var path = Path.Combine(_directory, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "");
        }
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static JsonArray Sessions()
    {
        using var stream = Environment.GetEnvironmentVariable("TAUSHARP_SESSIONS") is { Length: > 0 } path
            ? File.OpenRead(path)
            : typeof(SessionTests).Assembly.GetManifestResourceStream("sessions.json")!;
        return JsonNode.Parse(stream)!.AsArray();
    }

    private static Func<string, string> Sgr(int open, int close) => text => $"\x1b[{open}m{text}\x1b[{close}m";

    private static readonly SelectListTheme ListTheme = new() { SelectedText = Sgr(1, 22), Description = Sgr(2, 22), ScrollInfo = Sgr(3, 23), NoMatch = Sgr(4, 24) };

    private static readonly IReadOnlyList<SlashCommand> Commands =
    [
        new("model", "Select model"), new("compact", "Compact the session", "<text>"), new("settings", "Open settings"), new("session"), new("new", "New session"),
        new("mode-line", "Long description that will not fit into a small width at all"),
    ];

    private sealed record Subject(IComponent Component, Action<JsonArray> Apply, Func<object?[]> State, List<object?[]> Log);

    private static T Get<T>(JsonNode? node) => node!.GetValue<T>();
    private static string? Text(JsonNode? node) => node?.GetValue<string>();

    private static MouseEvent Mouse(JsonArray step, int width, int height) => new()
    {
        Type = Enum.Parse<MouseEventType>(Get<string>(step[1]), ignoreCase: true), Button = Enum.Parse<MouseButton>(Get<string>(step[2]), ignoreCase: true),
        X = Get<int>(step[3]), Y = Get<int>(step[4]), ScreenX = Get<int>(step[3]), ScreenY = Get<int>(step[4]), Width = width, Height = height,
        WheelDelta = Get<string>(step[1]) == "wheel" ? Get<int>(step[5]) == 2 ? 1 : -1 : 0, ClickCount = Get<string>(step[1]) == "click" ? Get<int>(step[5]) : 0,
    };

    private static void Press(IFocusable component, string data)
    {
        if (data.StartsWith("\x1b[200~", StringComparison.Ordinal)) component.HandleKey(KeyEvent.Paste(data[6..^6]));
        else if (Keys.Decode(data) is { } key) component.HandleKey(key);
    }

    private Subject Create(string kind, JsonObject options, Func<int> width)
    {
        var log = new List<object?[]>();
        switch (kind)
        {
            case "editor":
                var tui = new MainScreenTui(new VirtualTerminal(80, Get<int>(options["rows"])), _dispatcher);
                var editor = new Editor(tui, new EditorTheme { Border = Sgr(2, 22), SelectList = ListTheme }, new() { PaddingX = Get<int>(options["px"]) })
                {
                    OnSubmit = text => log.Add(["submit", text]), OnChange = text => log.Add(["change", text]), Focused = true,
                };
                if (Get<bool>(options["auto"]))
                    editor.AutocompleteProvider = new CombinedAutocompleteProvider(Commands, _directory, (_, _) => Task.FromResult<IReadOnlyList<FoundFile>>([]));
                return new(editor, step =>
                {
                    switch (Get<string>(step[0]))
                    {
                        case "k": Press(editor, Get<string>(step[1])); break;
                        case "h": editor.AddToHistory(Get<string>(step[1])); break;
                        case "t": editor.SetText(Get<string>(step[1])); break;
                        case "i": editor.InsertText(Get<string>(step[1])); break;
                        case "m": editor.HandleMouse(Mouse(step, width(), 6)); break;
                    }
                }, () => [editor.GetText(), editor.Text.Line, editor.Text.Column, editor.IsShowingAutocomplete], log);
            case "input":
                var input = new Input(new() { Prompt = Get<string>(options["prompt"]), Placeholder = Get<string>(options["placeholder"]), PlaceholderStyle = Sgr(2, 22) })
                {
                    OnSubmit = text => log.Add(["submit", text]), OnEscape = () => log.Add(["escape"]), Focused = true,
                };
                return new(input, step =>
                {
                    if (Get<string>(step[0]) == "k") Press(input, Get<string>(step[1]));
                    else input.HandleMouse(Mouse(step, width(), 1));
                }, () => [input.Value], log);
            case "select":
                var items = options["items"]!.AsArray().Select(item => new SelectItem(Get<string>(item!["value"]), Get<string>(item["label"]), Text(item["description"]))).ToArray();
                var list = new SelectList(items, Get<int>(options["max"]), ListTheme)
                {
                    OnSelect = item => log.Add(["select", item.Value]), OnCancel = () => log.Add(["cancel"]), OnSelectionChange = item => log.Add(["change", item.Value]),
                };
                return new(list, step =>
                {
                    switch (Get<string>(step[0]))
                    {
                        case "k": Press(list, Get<string>(step[1])); break;
                        case "f": list.SetFilter(Get<string>(step[1])); break;
                        case "m": list.HandleMouse(Mouse(step, width(), 8)); break;
                    }
                }, () => [list.SelectedItem?.Value], log);
            case "settings":
                var settings = options["items"]!.AsArray().Select(item => new SettingItem(Get<string>(item!["id"]), Get<string>(item["label"]), Get<string>(item["currentValue"]))
                {
                    Description = Text(item["description"]), Values = item["values"]?.AsArray().Select(Get<string>).ToArray(),
                }).ToArray();
                var theme = new SettingsListTheme
                {
                    Label = (text, selected) => selected ? Sgr(1, 22)(text) : text, Value = (text, selected) => selected ? Sgr(4, 24)(text) : Sgr(2, 22)(text),
                    Description = Sgr(3, 23), Cursor = "> ", Hint = Sgr(9, 29),
                };
                var settingsList = new SettingsList(settings, Get<int>(options["max"]), theme, (id, value) => log.Add(["change", id, value]), () => log.Add(["cancel"]), Get<bool>(options["search"]));
                return new(settingsList, step =>
                {
                    if (Get<string>(step[0]) == "k") Press(settingsList, Get<string>(step[1]));
                    else settingsList.HandleMouse(Mouse(step, width(), 10));
                }, () => [], log);
            default:
                throw new NotSupportedException(kind);
        }
    }

    /// <summary>The log without repeated changes: pi's editor also reports a change when a key changed nothing.</summary>
    private static string Changes(IEnumerable<string> log)
    {
        var last = """["change",""]""";
        var result = new List<string>();
        foreach (var entry in log)
        {
            if (entry.StartsWith("[\"change\"", StringComparison.Ordinal))
            {
                if (entry == last) continue;
                last = entry;
            }
            result.Add(entry);
        }
        return string.Join(' ', result);
    }

    [Theory]
    [InlineData("editor"), InlineData("input"), InlineData("select"), InlineData("settings")]
    public void Component_reacts_like_pi(string kind)
    {
        var failures = new List<string>();
        var count = 0;
        foreach (var session in Sessions().Select(node => node!.AsArray()).Where(session => Get<string>(session[0]) == kind))
        {
            count++;
            var options = session[1]!.AsObject();
            var width = Get<int>(options["width"]);
            var subject = Create(kind, options, () => width);
            subject.Component.Render(width);
            var steps = session[2]!.AsArray();
            string? failure = null;
            for (var i = 0; i < steps.Count && failure is null; i++)
            {
                var step = steps[i]!.AsArray();
                string actual;
                try
                {
                    if (Get<string>(step[0]) == "w") width = Get<int>(step[1]);
                    else subject.Apply(step);
                    _dispatcher.RunPending();
                    if (options["auto"]?.GetValue<bool>() == true) _dispatcher.Advance(TimeSpan.FromMilliseconds(35));
                    actual = JsonSerializer.Serialize(new object[] { subject.State(), subject.Component.Render(width) }, Json);
                }
                catch (Exception e)
                {
                    actual = e.ToString();
                }
                var expected = JsonSerializer.Serialize(session[3]![i], Json);
                if (expected != actual)
                    failure = $"width {width} {(kind is "editor" or "input" ? options.ToJsonString(Json) : "")} step {i}: {string.Join(' ', steps.Take(i + 1).TakeLast(12).Select(node => node!.ToJsonString(Json)))}\n  was:  {(i > 0 ? session[3]![i - 1]!.ToJsonString(Json) : "")}\n  pi:   {expected}\n  here: {actual}";
            }
            if (failure is null && Changes(session[4]!.AsArray().Select(entry => entry!.ToJsonString(Json))) is var expectedLog
                && Changes(subject.Log.Select(entry => JsonSerializer.Serialize(entry, Json))) is var actualLog && expectedLog != actualLog)
                failure = $"log of {JsonSerializer.Serialize(steps, Json)}\n  pi:   {expectedLog}\n  here: {actualLog}";
            if (failure is not null) failures.Add(failure);
        }
        Assert.NotEqual(0, count);
        Assert.True(failures.Count == 0, $"{failures.Count} of {count} differ\n{string.Join('\n', failures.OrderBy(failure => failure.Length).Take(int.Parse(Environment.GetEnvironmentVariable("TAUSHARP_GOLDEN_SHOW") ?? "10")))}");
    }
}
