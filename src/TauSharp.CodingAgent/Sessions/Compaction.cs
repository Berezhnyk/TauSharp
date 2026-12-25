using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TauSharp.Ai;

namespace TauSharp.CodingAgent;

public sealed class FileActivity
{
    readonly SortedSet<string> _read = new(StringComparer.Ordinal), _changed = new(StringComparer.Ordinal);
    void Add(string tool, JsonNode? args) { if (args.Get("path").Str() is { } p) if (tool == "read") _read.Add(p); else if (tool is "write" or "edit") _changed.Add(p); }
    public void Add(Message m)
    {
        if (m is AssistantMessage a) foreach (var c in a.ToolCalls) Add(c.Name, c.Arguments);
        if (m is ToolResultMessage { NestedCalls: { } n }) foreach (var c in n.Calls) Add(c.Name, c.Arguments);
    }
    public void AddDetails(JsonNode? d)
    {
        foreach (var p in d.Get("readFiles") as JsonArray ?? []) if (p.Str() is { } s) _read.Add(s);
        foreach (var p in d.Get("modifiedFiles") as JsonArray ?? []) if (p.Str() is { } s) _changed.Add(s);
    }
    IEnumerable<string> ReadOnly => _read.Where(p => !_changed.Contains(p));
    public JsonObject Details => new() { ["readFiles"] = new JsonArray([.. ReadOnly.Select(x => JsonValue.Create(x))]), ["modifiedFiles"] = new JsonArray([.. _changed.Select(x => JsonValue.Create(x))]) };
    public override string ToString() => (ReadOnly.Any() ? $"\n\n<read-files>\n{string.Join('\n', ReadOnly)}\n</read-files>" : "") + (_changed.Count > 0 ? $"\n\n<modified-files>\n{string.Join('\n', _changed)}\n</modified-files>" : "");
}

/// <param name="TurnPrefix">Start of a turn that is too long to keep whole; summarized separately.</param>
public sealed record CompactionPlan(string FirstKeptId, List<Message> Summarize, List<Message> TurnPrefix, long TokensBefore, string? PreviousSummary, FileActivity Files);

/// <summary>Sends one prompt to the summary model, with retries. Throws on failure.</summary>
public delegate Task<(string Text, Usage Usage)> Summarizer(string system, string prompt, CancellationToken ct);

/// <summary>Replaces old messages by a summary, and summarizes branches that the user leaves.</summary>
public static class Compaction
{
    static bool StartsTurn(Message m) => m is not (AssistantMessage or ToolResultMessage or SystemMessage);

    /// <summary>Decides what to summarize and what to keep. Null when there is nothing to do.</summary>
    public static CompactionPlan? Plan(SessionStore session, long keepRecent)
    {
        if (session.Branch() is [.., { Type: "compaction" }]) return null;
        var p = session.Project();
        var prev = p.FindIndex(e => e.Source.Type == "compaction");
        var start = prev + 1;
        bool Compacts(int i) => p[i].Messages.Any(m => m is not (ToolResultMessage or SystemMessage));
        bool Turn(int i) => p[i].Messages.Any(StartsTurn);
        var cuts = Enumerable.Range(start, p.Count - start).Where(Compacts).ToList();
        if (cuts.Count == 0) return null;
        var cut = cuts[0]; long size = 0;
        for (var i = p.Count - 1; i >= start; i--)
        {
            size += p[i].Messages.Where(m => m is not SystemMessage).Sum(m => (long)TokenEstimate.Of(m));
            if (size < keepRecent) continue;
            cut = cuts.FirstOrDefault(c => c >= i, cuts[^1]);
            break;
        }
        // Keep entries without messages, such as model changes, together with what follows them.
        while (cut > start && p[cut - 1].Messages.Count == 0) cut--;
        var first = cut; while (first < p.Count && p[first].Messages.Count == 0) first++;
        var turn = -1;
        if (first < p.Count && !Turn(first)) for (var i = first; i >= start; i--) if (Turn(i)) { turn = i; break; }
        List<Message> Take(int a, int b) => p.Skip(a).Take(b - a).SelectMany(e => e.Messages).Where(m => m is not SystemMessage).ToList();
        var history = Take(start, turn >= 0 ? turn : cut);
        var prefix = turn >= 0 ? Take(turn, cut) : [];
        if (history.Count + prefix.Count == 0) return null;
        var files = new FileActivity();
        if (prev >= 0 && p[prev].Source.Raw["fromHook"].Bool() != true) files.AddDetails(p[prev].Source.Raw["details"]);
        foreach (var m in history.Concat(prefix)) files.Add(m);
        return new(p[cut].Source.Id, history, prefix, session.EstimateTokens(), prev >= 0 ? p[prev].Source["summary"] : null, files);
    }

    public static async Task<(string Summary, Usage Usage, JsonObject Details)> RunAsync(CompactionPlan plan, string? instructions, Summarizer summarize, CancellationToken ct)
    {
        var focus = string.IsNullOrWhiteSpace(instructions) ? "" : "\n\nAdditional focus: " + instructions;
        var usage = new Usage(); string summary;
        async Task<string> History()
        {
            var prompt = $"<conversation>\n{Serialize(plan.Summarize)}\n</conversation>\n\n" + (plan.PreviousSummary is { } prev ? $"<previous-summary>\n{prev}\n</previous-summary>\n\n{UpdatePrompt}" : Prompt) + focus;
            var (t, u) = await summarize(System, prompt, ct); usage.Add(u); return t;
        }
        if (plan.TurnPrefix.Count > 0)
        {
            var history = plan.Summarize.Count > 0 ? await History() : plan.PreviousSummary ?? "No prior history.";
            var (t, u) = await summarize(System, $"# Conversation\n{Serialize(plan.TurnPrefix)}\n\n# Instructions\n{PrefixPrompt}{focus}", ct);
            usage.Add(u);
            summary = $"{history}\n\n---\n\n**Turn Context (split turn):**\n\n{t}";
        }
        else summary = await History();
        return (summary + plan.Files, usage, plan.Files.Details);
    }

    /// <summary>Summarizes the entries between an old leaf and the point where the new branch starts. Null when they hold no messages.</summary>
    public static async Task<(string Summary, Usage Usage, JsonObject Details)?> SummarizeBranchAsync(IReadOnlyList<SessionEntry> entries, long budget, string? instructions, Summarizer summarize, CancellationToken ct)
    {
        var files = new FileActivity();
        foreach (var e in entries) if (e.Type == "branch_summary" && e.Raw["fromHook"].Bool() != true) files.AddDetails(e.Raw["details"]);
        var omitted = entries.Where(e => e.Type == "context_edit" && e.Raw["replacement"] is null).Select(e => e["targetId"]).ToHashSet();
        var messages = new List<Message>(); long total = 0;
        foreach (var e in entries.Reverse())
        {
            if (e.Message is not { } m || m is ToolResultMessage or SystemMessage || omitted.Contains(e.Id)) continue;
            files.Add(m);
            var t = TokenEstimate.Of(m);
            if (budget > 0 && total + t > budget) break;
            messages.Insert(0, m); total += t;
        }
        if (messages.Count == 0) return null;
        var (text, usage) = await summarize(System, $"<conversation>\n{Serialize(messages)}\n</conversation>\n\n{BranchPrompt}" + (string.IsNullOrWhiteSpace(instructions) ? "" : "\n\nAdditional focus: " + instructions), ct);
        return ("The user explored a different conversation branch before returning here.\nSummary of that exploration:\n\n" + text + files, usage, files.Details);
    }

    static string Serialize(IEnumerable<Message> messages)
    {
        var parts = new List<string>();
        foreach (var m in AppMessages.ToProvider(messages))
            switch (m)
            {
                case UserMessage u when u.Content.PlainText("") is { Length: > 0 } t: parts.Add("[User]: " + t); break;
                case AssistantMessage a:
                    if (a.Text.Length > 0) parts.Add("[Assistant]: " + a.Text);
                    if (a.ToolCalls.Any()) parts.Add("[Assistant tool calls]: " + string.Join("; ", a.ToolCalls.Select(c => $"{c.Name}({string.Join(", ", c.Arguments.Select(x => $"{x.Key}={x.Value?.ToJsonString(Json.Options) ?? "null"}"))})")));
                    break;
                case ToolResultMessage r when r.Content.PlainText("") is { Length: > 0 } t:
                    parts.Add("[Tool result]: " + (t.Length <= 2000 ? t : $"{t[..2000]}\n\n[... {t.Length - 2000} more characters truncated]")); break;
            }
        return string.Join("\n\n", parts);
    }

    const string System = "You are a context summarization assistant. Your task is to read a conversation between a user and an AI assistant, then produce a structured summary following the exact format specified.\n\nDo NOT continue the conversation. Do NOT respond to any questions in the conversation. ONLY output the structured summary.";

    const string Prompt = """
        The messages above are a conversation to summarize. Create a structured context checkpoint summary that another LLM will use to continue the work.

        Use this EXACT format:

        ## Goal
        [What is the user trying to accomplish? Can be multiple items if the session covers different tasks.]

        ## Constraints & Preferences
        - [Any constraints, preferences, or requirements mentioned by user]
        - [Or "(none)" if none were mentioned]

        ## Progress
        ### Done
        - [x] [Completed tasks/changes]

        ### In Progress
        - [ ] [Current work]

        ### Blocked
        - [Issues preventing progress, if any]

        ## Key Decisions
        - **[Decision]**: [Brief rationale]

        ## Next Steps
        1. [Ordered list of what should happen next]

        ## Critical Context
        - [Any data, examples, or references needed to continue]
        - [Or "(none)" if not applicable]

        Keep each section concise. Preserve exact file paths, function names, and error messages.
        """;

    const string UpdatePrompt = """
        The messages above are NEW conversation messages to incorporate into the existing summary provided in <previous-summary> tags.

        Update the existing structured summary with new information. RULES:
        - PRESERVE all existing information from the previous summary
        - ADD new progress, decisions, and context from the new messages
        - UPDATE the Progress section: move items from "In Progress" to "Done" when completed
        - UPDATE "Next Steps" based on what was accomplished
        - PRESERVE exact file paths, function names, and error messages
        - If something is no longer relevant, you may remove it

        Use the same section headings and list styles as the previous summary: Goal, Constraints & Preferences, Progress (Done, In Progress, Blocked), Key Decisions, Next Steps, Critical Context.

        Keep each section concise. Preserve exact file paths, function names, and error messages.
        """;

    const string PrefixPrompt = """
        The messages above are earlier context from an ongoing conversation. Later messages are stored separately and do not need to be reconstructed.

        Create a concise checkpoint of the user's request and the progress shown above. This checkpoint will be placed before the later messages so the conversation can continue with the necessary context.

        ## Original Request
        [What did the user ask for?]

        ## Progress So Far
        - [Key decisions and work completed in these messages]

        ## Context Needed to Continue
        - [Information from these messages needed to understand the later work]

        Only summarize information explicitly present above. Do not infer or recreate later messages.
        """;

    const string BranchPrompt = """
        Create a structured summary of this conversation branch for context when returning later.

        Use this EXACT format:

        ## Goal
        [What was the user trying to accomplish in this branch?]

        ## Constraints & Preferences
        - [Any constraints, preferences, or requirements mentioned]
        - [Or "(none)" if none were mentioned]

        ## Progress
        ### Done
        - [x] [Completed tasks/changes]

        ### In Progress
        - [ ] [Work that was started but not finished]

        ### Blocked
        - [Issues preventing progress, if any]

        ## Key Decisions
        - **[Decision]**: [Brief rationale]

        ## Next Steps
        1. [What should happen next to continue this work]

        Keep each section concise. Preserve exact file paths, function names, and error messages.
        """;
}

/// <summary>Recognizes provider errors by their text: worth a retry, or a full context.</summary>
public static partial class ModelFailures
{
    [GeneratedRegex("""GoUsageLimitError|FreeUsageLimitError|usage limit reached|available balance|insufficient_quota|out of budget|quota exceeded|billing|usage_limit_exceeded|"code"\s*:\s*"?1308(?![0-9])|reached (?:your monthly|today's) .*?(?:allowance|limit)""", RegexOptions.IgnoreCase)]
    private static partial Regex Limit { get; }

    [GeneratedRegex("""overloaded|server_busy|servers are currently busy|experiencing high demand|model is at capacity|admission ceiling|rate.?limit|too many requests|^throttling error:|rate increased too quickly|(?<![a-z0-9])(?:429|500|502|503|504|520|524|525)(?![a-z0-9])|service.?(?:is.?)?(?:temporarily.?)?unavailable|provider.?(?:is.?)?temporarily.?unavailable|server.?error|internal.?error|provider.?returned.?(?:an.?)?error|"type"\s*:\s*"api_error"|exceeded request buffer limit|unable to forward upstream|upstream.?request.?failed|upstream_stream_read_error|stream was interrupted|http/?2 stream failed|upstream.?sse.?stream.?failed|network.?error|connection.?(?:error|refused|lost|closed|reset)|actively refused|other side closed|response ended prematurely|unexpected EOF|copying content to a stream|error occurred while sending the request|name or service not known|no such host|temporary failure in name resolution|upstream.?connect|reset before headers|socket hang up|timed? out|timeout|terminated|schema_enforcement_failed|ended without|ended before|did not get a response|finish_reason: error|provider stopped with: (?:error|malformed_response)|returned an empty response|stopped before completing the response|stream disconnected before completion|cut short after the reply|ended the response before it was complete|connection to the provider was reset|failure while generating the response|retry delay|you can retry your request|try your request again|please retry your request|repeat the request later|ResourceExhausted|usage_unavailable|user_unavailable""", RegexOptions.IgnoreCase)]
    private static partial Regex Transient { get; }

    [GeneratedRegex("""prompt (?:is )?too long|prompt exceeds max length|(?<![a-z0-9_])request_too_large(?![a-z0-9_])|decoded body exceeds \d+ bytes|input is too long for requested model|exceeds the context window|exceeds (?:the )?(?:model'?s )?maximum context length(?: of [\d,]+ tokens?|\s*\([\d,]+\))|context window exceeded|input token count.*exceeds the maximum|maximum prompt length is \d+|reduce the length of the messages|maximum context length is \d+ tokens|exceeds (?:the )?maximum allowed input length|is longer than the model'?s context length|exceeds the limit of \d+|exceeds the available context size|greater than the context length|context window exceeds limit|exceeded model token limit|too large for model with \d+ maximum context length|but the configured context size is|model_context_window_exceeded|range of input length should be|context[_ ]length[_ ]exceeded|too many tokens|token limit exceeded|^(?:[\w -]+ API error \(413\):|413(?:\s|:|$))|^4(?:00|13)\s*(?:status code)?\s*\(no body\)""", RegexOptions.IgnoreCase)]
    private static partial Regex Overflow { get; }

    [GeneratedRegex("^(?:Throttling error|Service unavailable):|rate limit|too many requests", RegexOptions.IgnoreCase)]
    private static partial Regex NotOverflow { get; }

    public static bool IsRetryable(AssistantMessage m) => m is { StopReason: StopReason.Error, ErrorMessage: { } e } && !Limit.IsMatch(e) && Transient.IsMatch(e);

    public static bool IsOverflow(AssistantMessage m, int contextWindow)
    {
        if (m is { StopReason: StopReason.Error, ErrorMessage: { } e }) return !NotOverflow.IsMatch(e) && Overflow.IsMatch(e);
        if (contextWindow <= 0) return false;
        var input = m.Usage.Input + m.Usage.CacheRead + m.Usage.CacheWrite;
        // Some servers cut the input silently instead of failing.
        return m.StopReason == StopReason.Stop && input > contextWindow || m.StopReason == StopReason.Length && m.Usage.Output == 0 && input >= contextWindow * 0.99;
    }
}
