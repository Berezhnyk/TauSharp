namespace TauSharp.Ai;

/// <summary>Helpers that replay the system messages of a transcript into the current prompt and tools.</summary>
public static class Transcript
{
    /// <summary>The current prompt state as one complete system message, or null when the transcript has none.</summary>
    public static SystemMessage? Current(IEnumerable<Message> messages)
    {
        SystemMessage? state = null;
        var tools = new OrderedDictionary<string, Tool>();
        foreach (var m in messages.OfType<SystemMessage>())
        {
            state ??= new SystemMessage { Sections = [], Timestamp = m.Timestamp };
            state.Content.AddRange(m.Content);
            foreach (var (k, v) in m.Sections ?? [])
                if (v is null) state.Sections!.Remove(k); else state.Sections![k] = v;
            foreach (var r in m.ToolsRemoved ?? []) tools.Remove(r.Name);
            foreach (var t in m.ToolsAdded ?? []) tools[t.Name] = t;
        }
        if (state is not null) state.ToolsAdded = tools.Values.ToList();
        return state;
    }

    public static List<Tool> CurrentTools(IEnumerable<Message> messages) => Current(messages)?.ToolsAdded ?? [];

    /// <summary>Tool changes between two loadouts, or null when they declare the same tools.</summary>
    public static (List<Tool> Added, List<ToolReference> Removed)? Diff(IReadOnlyList<Tool> previous, IReadOnlyList<Tool> current)
    {
        var prev = previous.ToDictionary(t => t.Name, t => t.Fingerprint);
        var cur = current.ToDictionary(t => t.Name, t => t.Fingerprint);
        var added = current.Where(t => prev.GetValueOrDefault(t.Name) != t.Fingerprint).Select(t => t.Declaration()).ToList();
        var removed = previous.Where(t => cur.GetValueOrDefault(t.Name) != t.Fingerprint).Select(t => new ToolReference { Name = t.Name }).ToList();
        return added.Count + removed.Count == 0 ? null : (added, removed);
    }

    /// <summary>
    /// Folds the transcript for a request. With <paramref name="keepUpdates"/> later instruction changes stay in place as
    /// system messages (which keeps the cached prefix valid); tools are always the current set.
    /// </summary>
    public static (string System, List<Tool> Tools, List<Message> Messages) Resolve(IReadOnlyList<Message> messages, bool keepUpdates = false)
    {
        var current = Current(messages);
        if (!keepUpdates || messages.FirstOrDefault() is not SystemMessage first)
            return (current?.Text ?? "", current?.ToolsAdded ?? [], messages.Where(m => m is not SystemMessage).ToList());
        var rest = messages.Skip(1).Where(m => m is not SystemMessage s || RenderUpdate(s).Length > 0).ToList();
        return (first.Text, current?.ToolsAdded ?? [], rest);
    }

    public static string RenderUpdate(SystemMessage m)
    {
        var parts = new List<string>();
        if (m.Content.PlainText() is { Length: > 0 } text) parts.Add(text);
        foreach (var (name, value) in m.Sections ?? [])
            parts.Add(value is null
                ? $"The <{name}> section of the system prompt no longer applies."
                : $"The <{name}> section of the system prompt was replaced:\n{value}");
        return string.Join("\n\n", parts);
    }

    public static List<Message> Of(string systemPrompt, IEnumerable<Tool>? tools, params Message[] messages) =>
        [new SystemMessage { Content = [new TextContent(systemPrompt)], ToolsAdded = tools?.ToList() }, .. messages];
}

/// <summary>Makes a transcript valid for the target model: drops foreign reasoning, repairs tool calls, downgrades images.</summary>
public static class MessageTransform
{
    public static List<Message> Apply(IReadOnlyList<Message> messages, Model model, Func<string, string>? normalizeId = null)
    {
        var ids = new Dictionary<string, string>();
        var step = messages.Select(m => One(m, model, normalizeId, ids)).ToList();

        var result = new List<Message>();
        var pending = new List<ToolCall>();
        var answered = new HashSet<string>();
        var held = new List<Message>();
        void Close()
        {
            foreach (var tc in pending.Where(tc => !answered.Contains(tc.Id)))
                result.Add(new ToolResultMessage { ToolCallId = tc.Id, ToolName = tc.Name, IsError = true, Content = [new TextContent("No result provided")] });
            pending.Clear(); answered.Clear();
            result.AddRange(held); held.Clear();
        }
        foreach (var m in step)
        {
            switch (m)
            {
                case AssistantMessage a:
                    Close();
                    // Incomplete turns are not replayed; providers reject partial reasoning and tool calls.
                    if (a.StopReason is StopReason.Error or StopReason.Aborted) continue;
                    pending.AddRange(a.ToolCalls);
                    result.Add(a);
                    break;
                case ToolResultMessage t:
                    answered.Add(t.ToolCallId); result.Add(t); break;
                case SystemMessage when pending.Count > 0:
                    held.Add(m); break;
                case UserMessage:
                    Close(); result.Add(m); break;
                default:
                    result.Add(m); break;
            }
        }
        Close();
        return result;
    }

    static Message One(Message m, Model model, Func<string, string>? normalizeId, Dictionary<string, string> ids)
    {
        switch (m)
        {
            case UserMessage u when !model.SupportsImages && u.Content.Any(c => c is ImageContent):
                return new UserMessage { Timestamp = u.Timestamp, Content = NoImages(u.Content, "(image omitted: model does not support images)") };
            case ToolResultMessage t:
                var content = model.SupportsImages ? t.Content : NoImages(t.Content, "(tool image omitted: model does not support images)");
                return new ToolResultMessage
                {
                    Timestamp = t.Timestamp, ToolCallId = ids.GetValueOrDefault(t.ToolCallId, t.ToolCallId), ToolName = t.ToolName,
                    Content = content, IsError = t.IsError,
                };
            case AssistantMessage a:
                var same = a.Provider == model.Provider && a.Api == model.Api && a.Model == model.Id;
                var blocks = new List<ContentBlock>();
                foreach (var b in a.Content)
                {
                    switch (b)
                    {
                        case ThinkingContent th:
                            if (same && (th.Redacted == true || !string.IsNullOrEmpty(th.ThinkingSignature) || !string.IsNullOrWhiteSpace(th.Thinking))) blocks.Add(th);
                            break;
                        case TextContent tx: blocks.Add(same ? tx : new TextContent(tx.Text)); break;
                        case ToolCall tc when !same:
                            var id = normalizeId?.Invoke(tc.Id) ?? tc.Id;
                            if (id != tc.Id) ids[tc.Id] = id;
                            blocks.Add(new ToolCall { Id = id, Name = tc.Name, Arguments = tc.Arguments });
                            break;
                        default: blocks.Add(b); break;
                    }
                }
                return new AssistantMessage
                {
                    Api = a.Api, Provider = a.Provider, Model = a.Model, Content = blocks, StopReason = a.StopReason,
                    Timestamp = a.Timestamp, ResponseId = a.ResponseId, Usage = a.Usage,
                };
            default: return m;
        }
    }

    static List<ContentBlock> NoImages(List<ContentBlock> content, string placeholder)
    {
        var r = new List<ContentBlock>();
        var last = false;
        foreach (var b in content)
        {
            if (b is ImageContent) { if (!last) r.Add(new TextContent(placeholder)); last = true; }
            else { r.Add(b); last = false; }
        }
        return r;
    }
}

public static class TokenEstimate
{
    const int ImageChars = 4800;
    public static int Chars(IEnumerable<ContentBlock> content) => content.Sum(b => b switch
    {
        TextContent t => t.Text.Length, ImageContent => ImageChars, ThinkingContent t => t.Thinking.Length,
        ToolCall c => c.Name.Length + c.Arguments.ToJsonString().Length, _ => 0,
    });

    /// <summary>Characters divided by four; deliberately on the high side.</summary>
    public static int Of(Message m) => (Extra?.Invoke(m) ?? m switch
    {
        SystemMessage s => s.Text.Length + (s.ToolsAdded?.Sum(t => t.Fingerprint.Length) ?? 0),
        UserMessage u => Chars(u.Content),
        AssistantMessage a => Chars(a.Content),
        ToolResultMessage t => Chars(t.Content),
        _ => 0,
    } + 3) / 4;

    /// <summary>Lets the application estimate its own message types; returns null for the ones it does not know.</summary>
    public static Func<Message, int?>? Extra { get; set; }

    /// <summary>Context size: the last reported usage plus an estimate of everything after it.</summary>
    public static (long Tokens, int? LastUsage) Context(IReadOnlyList<Message> messages, int trustFrom = 0)
    {
        for (var i = messages.Count - 1; i >= trustFrom; i--)
            if (messages[i] is AssistantMessage { StopReason: not (StopReason.Error or StopReason.Aborted) } a && a.Usage.ContextTokens > 0)
                return (a.Usage.ContextTokens + messages.Skip(i + 1).Sum(m => (long)Of(m)), i);
        var system = Transcript.Current(messages);
        return ((system is null ? 0 : Of(system)) + messages.Where(m => m is not SystemMessage).Sum(m => (long)Of(m)), null);
    }
}
