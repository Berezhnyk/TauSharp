using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TauSharp.Ai;

namespace TauSharp.CodingAgent;

/// <summary>Writes the current branch of a session as Markdown, including what a compaction has since replaced for the model.</summary>
public static partial class MarkdownExport
{
    static readonly JsonSerializerOptions Readable = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [GeneratedRegex("`{3,}")] private static partial Regex Fences();

    public static string Render(SessionStore store)
    {
        var branch = store.Branch();
        var results = new Dictionary<string, ToolResultMessage>();
        foreach (var r in branch.Select(e => e.Message).OfType<ToolResultMessage>()) results[r.ToolCallId] = r;
        var title = store.Name ?? branch.Select(e => e.Message).OfType<UserMessage>().Select(u => u.Content.PlainText()).FirstOrDefault(t => t.Trim().Length > 0) ?? "Conversation";

        var o = new StringBuilder($"# {Short(title)}\n\n");
        o.Append($"Folder: `{store.Cwd}`  \n");
        if (DateTimeOffset.TryParse(store.HeaderRecord["timestamp"].Str(), out var start)) o.Append($"Started: {Time(start)}  \n");
        var models = branch.Select(e => e.Message).OfType<AssistantMessage>().Select(a => a.Model).Where(m => m.Length > 0).Distinct().ToList();
        if (models.Count > 0) o.Append($"Model: {string.Join(", ", models)}\n");

        string? speaker = null;
        void Say(string who, DateTimeOffset at) { if (speaker != who) o.Append($"\n## {who}, {Time(at)}\n"); speaker = who; }
        void Add(string text) { if (text.Trim().Length > 0) o.Append('\n').Append(text.Trim('\r', '\n')).Append('\n'); }

        foreach (var e in branch)
            switch (e.Message)
            {
                case UserMessage u:
                    speaker = null; // Two messages in a row stay apart.
                    Say("You", e.Time);
                    foreach (var b in u.Content) Add(Block(b));
                    break;
                case AssistantMessage a:
                    Say("Assistant", e.Time);
                    foreach (var b in a.Content) Add(b is ToolCall c ? Tool(c, results.GetValueOrDefault(c.Id)) : Block(b));
                    if (a.StopReason == StopReason.Aborted) Add("*Stopped*");
                    else if (a.ErrorMessage is { Length: > 0 } error) Add($"**Error:** {error}");
                    break;
                case BashExecutionMessage b:
                    speaker = null;
                    Say("You", e.Time);
                    Add(Fence("sh", b.Command));
                    Add(Fence("text", b.Output));
                    if (b.Cancelled) Add("*Stopped*"); else if (b.ExitCode is not (null or 0)) Add($"*Exit code {b.ExitCode}*");
                    break;
                case CustomMessage { Display: true } c:
                    Say(c.CustomType, e.Time);
                    foreach (var b in c.Content) Add(Block(b));
                    break;
                case CompactionSummaryMessage s: Add(Details("The messages above were summarized for the model", Prose(s.Summary))); break;
                case BranchSummaryMessage s: Add(Details("Summary of another branch of this conversation", Prose(s.Summary))); break;
            }
        return o.ToString();
    }

    static string Block(ContentBlock b) => b switch
    {
        TextContent t => t.Text,
        ThinkingContent { Redacted: not true } t when t.Thinking.Trim().Length > 0 => Details("Thought", Prose(t.Thinking)),
        ImageContent i => $"*[Picture, {i.MimeType}]*",
        _ => "",
    };

    static string Tool(ToolCall call, ToolResultMessage? result)
    {
        var parts = new List<string>();
        var patch = result?.Details.Get("patch").Str();
        if (call.Name is "bash" or "powershell" && call.Arguments["command"].Str() is { } command) parts.Add(Fence(call.Name, command));
        else if (patch is not null) parts.Add(Fence("diff", patch));
        else if (call.Arguments.Count > 0) parts.Add(Fence("json", call.Arguments.ToJsonString(Readable)));
        // The answer to an edit only says that it worked, which the changed lines show already.
        if (result is not null && (patch is null || result.IsError))
        {
            parts.Add(Fence("text", result.Content.PlainText()));
            parts.AddRange(result.Content.OfType<ImageContent>().Select(Block));
        }
        var target = call.Arguments.Select(a => a.Value.Str()).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        var state = result is null ? " (no result)" : result.IsError ? " (failed)" : "";
        return Details(call.Name + (target is null ? "" : ": " + Short(target)) + state, string.Join("\n\n", parts.Where(p => p.Length > 0)));
    }

    /// <summary>Text in a folded part, which it must not be able to close.</summary>
    static string Prose(string text) => text.Replace("</details", "&lt;/details", StringComparison.OrdinalIgnoreCase);

    /// <summary>A part that viewers show folded.</summary>
    static string Details(string summary, string body) =>
        $"<details>\n<summary>{WebUtility.HtmlEncode(summary)}</summary>\n\n{body.Trim('\r', '\n')}\n\n</details>";

    static string Fence(string language, string text)
    {
        text = OutputBuffer.Clean(text).Trim('\r', '\n');
        if (text.Trim().Length == 0) return "";
        // Longer than any fence inside, so that the text cannot end the block.
        var fence = new string('`', Math.Max(3, Fences().Matches(text).Select(m => m.Length + 1).DefaultIfEmpty().Max()));
        return $"{fence}{language}\n{text}\n{fence}";
    }

    static string Short(string text)
    {
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length > 100 ? text[..(char.IsHighSurrogate(text[99]) ? 99 : 100)] + "…" : text;
    }

    static string Time(DateTimeOffset t) => t.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
