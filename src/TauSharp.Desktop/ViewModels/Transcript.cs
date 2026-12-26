using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.Agent;
using TauSharp.Ai;
using TauSharp.Ui;
using TauSharp.Desktop.Hosting;
using TauSharp.Extensibility;

namespace TauSharp.Desktop.ViewModels;

public abstract class TranscriptItem : ObservableObject
{
    /// <summary>The row that stands for this step while single steps are hidden.</summary>
    internal WorkItem? Work { get; set; }
    /// <summary>A step on the way to an answer, which the noise-free view hides.</summary>
    public bool IsStep => this is ThinkingItem or ToolItem { ByUser: false };
    /// <summary>The user, or a message from another conversation, asks for something new here.</summary>
    public bool StartsTurn => this is UserItem or NoticeItem { FromOutside: true };
}

/// <summary>All steps of one turn in one row: how many tools were called and how many threads started.</summary>
public sealed partial class WorkItem(Action changed) : TranscriptItem
{
    private readonly List<TranscriptItem> _steps = [];
    public IReadOnlyList<TranscriptItem> Steps => _steps;
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    /// <summary>The agent is still at it. The line at the end of the conversation shows this row's content meanwhile.</summary>
    [ObservableProperty] public partial bool IsLive { get; set; }

    public string Label
    {
        get
        {
            var tools = _steps.OfType<ToolItem>().ToList();
            var (started, failed) = (tools.Count(t => t.HasStartedThread), tools.Count(t => t.IsFailed));
            if (tools.Count == 0) return "Thought";
            var label = Count(tools.Count, "tool call");
            if (started > 0) label += $", {Count(started, "thread")} started";
            return failed > 0 ? $"{label}, {failed} failed" : label;
        }
    }

    /// <summary>What happens now, or null between two steps.</summary>
    public string? Doing => _steps is [.., ThinkingItem { IsRunning: true }] ? "Thinking"
        : _steps.AsEnumerable().Reverse().TakeWhile(s => s is ToolItem).Any(s => ((ToolItem)s).IsRunning) ? "Calling tools" : null;

    /// <summary>The steps as text, one per line, for a phone.</summary>
    public string Listing => string.Join('\n', _steps.Select(s => s switch
    {
        ToolItem t => $"{t.Verb} {t.ThreadText} {t.Target}".Replace("  ", " ").TrimEnd() + (t.IsRunning ? " (running)" : t.Summary is { } summary ? $" ({summary})" : ""),
        ThinkingItem t => t.Gist.Length > 0 ? $"{t.Label}: {t.Gist}" : t.Label,
        _ => "",
    }));

    internal void Add(TranscriptItem step) { step.Work = this; _steps.Add(step); Refresh(); }
    internal void Refresh() { OnPropertyChanged(nameof(Label)); changed(); }
    internal static string Count(int n, string one) => $"{n:N0} {one}{(n == 1 ? "" : "s")}";
}

public sealed class UserItem(string text, IReadOnlyList<ResultFile> images, bool isCommand = false) : TranscriptItem
{
    public string Text => text;
    public IReadOnlyList<ResultFile> Images => images;
    public bool IsCommand => isCommand;
}

public sealed partial class TextItem(string text) : TranscriptItem
{
    [ObservableProperty] public partial string Text { get; set; } = text;
}

public sealed partial class ThinkingItem(string text, bool isRunning) : TranscriptItem
{
    [ObservableProperty] public partial string Text { get; set; } = text;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Label), nameof(Gist))] public partial bool IsRunning { get; set; } = isRunning;
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    public string Label => IsRunning ? "Thinking" : "Thought";
    /// <summary>The first sentence, so that several of these rows can be told apart.</summary>
    public string Gist => IsRunning ? "" : ToolText.FirstSentence(Text);
    partial void OnIsRunningChanged(bool value) => Work?.Refresh();
}

public sealed class NoticeItem(NotifyLevel level, string text, string? detail = null) : TranscriptItem
{
    public string Text => text;
    public string? Detail => detail;
    public bool IsError => level == NotifyLevel.Error;
    /// <summary>A message from another conversation, which a coordinator's transcript shows too.</summary>
    public bool FromOutside { get; init; }
    public string Icon => FromOutside ? "message-square" : level == NotifyLevel.Info ? "info" : "triangle-alert";
}

public enum ToolState { Waiting, Running, Done, Failed }

public sealed partial class ToolItem : TranscriptItem
{
    private readonly string _cwd;
    private JsonObject _args = [];

    public ToolItem(string id, string name, JsonObject args, string cwd)
    {
        (Id, Name, _cwd) = (id, name, cwd);
        SetArguments(args);
    }

    public string Id { get; }
    public string Name { get; }
    /// <summary>A command that the user typed, so its output is an answer and not a step.</summary>
    public bool ByUser { get; init; }
    [ObservableProperty] public partial string Icon { get; private set; } = "wrench";
    [ObservableProperty] public partial string Verb { get; private set; } = "";
    [ObservableProperty] public partial string Target { get; private set; } = "";
    /// <summary>The thread that this call is about, and the part of the row that opens it.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasThread))] public partial int? Thread { get; private set; }
    [ObservableProperty] public partial string? ThreadText { get; private set; }
    public bool HasThread => Thread is not null;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsRunning), nameof(IsFailed))] public partial ToolState State { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasOutput), nameof(CanExpand))] public partial string Output { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPatch), nameof(CanExpand))] public partial string? Patch { get; set; }
    [ObservableProperty] public partial string? Summary { get; set; }
    [ObservableProperty] public partial int Added { get; set; }
    [ObservableProperty] public partial int Removed { get; set; }
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    public bool IsRunning => State is ToolState.Running or ToolState.Waiting;
    public bool IsFailed => State == ToolState.Failed;
    partial void OnStateChanged(ToolState value) => Work?.Refresh();
    /// <summary>A thread that is only suggested has not started.</summary>
    public bool HasStartedThread => Name == "project_start_thread" && State == ToolState.Done && Output.StartsWith("Started ", StringComparison.Ordinal);
    public bool HasPatch => Patch is not null;
    public bool HasOutput => Output.Length > 0 && Patch is null;
    /// <summary>Pictures that the tool returned.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanExpand))] public partial IReadOnlyList<ResultFile> Images { get; private set; } = [];
    public bool CanExpand => HasPatch || HasOutput || Images.Count > 0;
    /// <summary>Full path of the file that this call changed.</summary>
    public string? ChangedFile { get; private set; }

    [RelayCommand] private void Toggle() => IsExpanded = !IsExpanded;

    public void SetArguments(JsonObject args)
    {
        _args = args;
        (Icon, Verb, Target) = ToolText.Describe(Name, args, _cwd);
        if (ToolText.ThreadOf(Name, args) is not { } id) return;
        (Thread, ThreadText) = (id, $"#{id}");
        if (Target.StartsWith(ThreadText)) Target = Target[ThreadText.Length..].TrimStart();
    }

    public void SetResult(IReadOnlyList<ContentBlock> content, JsonNode? details, bool isError, long? ms)
    {
        Output = Clean(content.PlainText());
        State = isError ? ToolState.Failed : ToolState.Done;
        Images = ResultFile.From(content.OfType<ImageContent>(), Name == "read" && _args["path"].Str() is { } read ? Path.GetFileName(read) : "Image");
        // A new thread gets its number from the result, so its title becomes the link.
        if (!isError && Name == "project_start_thread" && ToolText.StartedThread(Output) is { } id && Target.Length > 0) (Thread, ThreadText, Target) = (id, Target, "");
        var patch = isError ? null : details.Get("patch").Str() ?? (Name == "write" ? ToolText.NewFilePatch(_args) : null);
        if (patch is not null)
        {
            Patch = patch;
            (Added, Removed) = UnifiedDiff.Count(patch);
            if (_args["path"].Str() is { } path) ChangedFile = Path.GetFullPath(path, _cwd);
        }
        Summary = isError ? "Failed" : ms is >= 1000 ? Duration(ms.Value) : ToolText.Summary(Name, Output);
    }

    public void SetPartial(ToolResult partial) => Output = Clean(partial.Content.PlainText());

    public static string Duration(long ms) => ms < 60_000 ? $"{ms / 1000.0:0.0} s" : $"{ms / 60_000} min {ms / 1000 % 60} s";

    private static string Clean(string text)
    {
        text = DesktopUI.AnsiPattern().Replace(text, "").TrimEnd();
        // The full output is in the session; a text block with megabytes of text would block the window.
        return text.Length > 60_000 ? text[..30_000] + "\n\n[… middle left out …]\n\n" + text[^30_000..] : text;
    }
}

public static partial class ToolText
{
    /// <summary>The thread that a project tool was called for.</summary>
    public static int? ThreadOf(string name, JsonObject args) => name is "project_read_thread" or "project_message_thread" or "project_manage_thread" ? args["thread"].Int() : null;
    /// <summary>Reads the number from the answer of the tool that starts threads, such as "Started #8 Add a release workflow."</summary>
    public static int? StartedThread(string output) => StartedPattern().Match(output) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var id) ? id : null;
    [System.Text.RegularExpressions.GeneratedRegex(@"^(?:Started |Suggested )?#(\d+) ")] private static partial System.Text.RegularExpressions.Regex StartedPattern();

    public static (string Icon, string Verb, string Target) Describe(string name, JsonObject args, string cwd)
    {
        string Path_() => args["path"].Str() is { Length: > 0 } p ? Shorten(p, cwd) : "";
        return name switch
        {
            "read" => ("file-text", "Read", Path_() + Lines(args)),
            "edit" => ("file-pen", "Edit", Path_()),
            "write" => ("file-plus", "Write", Path_()),
            "bash" or "powershell" => ("terminal", "Run", OneLine(args["command"].Str() ?? "")),
            "grep" => ("search", "Search", $"{args["pattern"].Str()}{In(Path_())}"),
            "find" => ("search", "Find", $"{args["pattern"].Str()}{In(Path_())}"),
            "ls" => ("folder", "List", Path_() is { Length: > 0 } p ? p : "."),
            _ when Known.TryGetValue(name, out var k) => (k.Icon, k.Verb, OneLine(string.Join(" ", k.Arguments.Select(Value).Where(v => v.Length > 0)))),
            _ when name.Split("__") is ["mcp", var server, .. { Length: > 0 } tool] => ("plug", Sentence(server), OneLine($"{string.Join(' ', tool).Replace('_', ' ')} {First()}")),
            _ => ("wrench", Sentence(name), First()),
        };
        string First() => OneLine(args.Select(a => a.Value.Str()).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "");
        string Value(string key) => key == "thread" || key == "to_thread" ? args[key].Int() is { } id ? $"#{id}" : "" : key == "to" && Guid.TryParse(args[key].Str(), out _) ? "" : args[key].Str() ?? "";
        static string In(string path) => path.Length > 0 ? $" in {path}" : "";
        static string Lines(JsonObject a) => a["offset"].Int() is { } from ? a["limit"].Int() is { } n ? $", lines {from} to {from + n - 1}" : $", from line {from}" : "";
    }

    /// <summary>Tools of the built-in extensions: the icon, what happens in plain words, and the arguments worth showing.</summary>
    private static readonly Dictionary<string, (string Icon, string Verb, string[] Arguments)> Known = new()
    {
        ["project_start_thread"] = ("layers", "Start thread", ["title"]),
        ["project_threads"] = ("layers", "Check the threads", []),
        ["project_read_thread"] = ("layers", "Read thread", ["thread"]),
        ["project_message_thread"] = ("message-square", "Write to thread", ["thread", "text"]),
        ["project_manage_thread"] = ("layers", "Manage thread", ["thread", "action"]),
        ["project_schedule"] = ("calendar-clock", "Schedule", ["action", "title"]),
        ["project_update"] = ("pencil", "Update the project", ["goal"]),
        ["projects_look"] = ("layers", "Look into projects", ["project", "thread", "memory", "search"]),
        ["conversation_message"] = ("message-square", "Write to", ["to", "text"]),
        ["project_memory"] = ("archive", "Project memory", ["action", "path"]),
        ["project_files"] = ("folder", "Project files", ["action", "path"]),
        ["thread_ask"] = ("circle-question-mark", "Ask you", ["question"]),
        ["thread_report"] = ("check", "Report", ["summary"]),
        ["thread_steps"] = ("list-checks", "Update the steps", []),
        ["thread_message"] = ("message-square", "Write to thread", ["to_thread", "text"]),
        ["codemode"] = ("terminal", "Run a script", ["code"]),
        ["tool_search"] = ("search", "Look for tools", ["query"]),
        ["list_mcp_resources"] = ("plug", "List MCP resources", ["server"]),
        ["list_mcp_resource_templates"] = ("plug", "List MCP resource templates", ["server"]),
        ["read_mcp_resource"] = ("plug", "Read MCP resource", ["uri"]),
    };

    /// <summary>The icon and the words for a tool, without its arguments.</summary>
    public static (string Icon, string Verb) Label(string tool)
    {
        var (icon, verb, target) = Describe(tool, [], "");
        return (icon, tool.StartsWith("mcp__") ? $"{verb} {target}".TrimEnd() : verb);
    }

    private static string Sentence(string name) => name.Replace('_', ' ').Replace('-', ' ').Trim() is { Length: > 0 } s ? char.ToUpperInvariant(s[0]) + s[1..] : name;

    public static string FirstSentence(string text)
    {
        var line = text.Split('\n').Select(l => l.Trim(' ', '#', '*', '-', '>', '\r')).FirstOrDefault(l => l.Length > 0) ?? "";
        var end = line.IndexOf(". ", StringComparison.Ordinal);
        return OneLine((end > 0 ? line[..end] : line).Replace("**", "").Replace("`", ""));
    }

    public static string? Summary(string name, string output) => name switch
    {
        "read" => Count(output, "line"),
        "grep" => output.StartsWith("No matches") ? "No matches" : Count(output, "match", "matches"),
        "find" or "ls" => Count(output, "entry", "entries"),
        _ => null,
    };

    private static string Count(string output, string one, string? many = null)
    {
        var n = output.Length == 0 ? 0 : output.Split('\n').Length;
        return $"{n:N0} {(n == 1 ? one : many ?? one + "s")}";
    }

    public static string? NewFilePatch(JsonObject args)
    {
        if (args["content"].Str() is not { } content) return null;
        var lines = content.TrimEnd('\n').Split('\n');
        return $"@@ -0,0 +1,{lines.Length} @@\n" + string.Join('\n', lines.Select(l => "+" + l));
    }

    public static string OneLine(string s)
    {
        var line = string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length > 300 ? line[..300] + "…" : line;
    }

    public static string Shorten(string path, string cwd)
    {
        try
        {
            var rel = Path.GetRelativePath(cwd, Path.GetFullPath(path, cwd));
            return rel.StartsWith("..") ? path : rel;
        }
        catch (ArgumentException) { return path; }
    }
}
