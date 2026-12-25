using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Tui;

namespace TauSharp.Cli.Interactive;

/// <summary>Shows all branches of the session, to continue at any entry.</summary>
sealed class TreePicker : IFocusable, IMouseComponent
{
    sealed record Node(SessionEntry Entry, string Prefix, bool Active, bool HasChildren, int Segment);

    readonly Look _look; readonly SessionStore _store; readonly PickList<Node> _list; readonly Panel _panel; readonly Func<string, string?, Task<string?>> _ask;
    readonly HashSet<string> _folded = [];
    readonly Dictionary<string, (string Name, System.Text.Json.Nodes.JsonObject Args)> _calls;
    static readonly string[] Filters = ["default", "no-tools", "user-only", "labeled-only", "all"];
    int _filter; bool _times;

    /// <param name="ask">Asks for a line of text.</param>
    /// <param name="copy">Copies the text of the selected entry.</param>
    public TreePicker(Look look, AgentSession session, int rows, Func<string, string?, Task<string?>> ask, Action<string> copy, string? selected, Action<SessionEntry?> done)
    {
        (_look, _store, _ask) = (look, session.Store, ask);
        _filter = Math.Max(0, Array.IndexOf(Filters, session.Settings.Str("treeFilterMode", "default")));
        _calls = _store.Entries.Select(e => e.Message).OfType<AssistantMessage>().SelectMany(m => m.ToolCalls).DistinctBy(c => c.Id).ToDictionary(c => c.Id, c => (c.Name, c.Arguments));
        _list = new(look, Items, n => Plain(n.Entry) + " " + _store.LabelOf(n.Entry.Id), Row)
        {
            MaxVisible = Math.Clamp(rows - 14, 5, 30), OnSelect = n => done(n.Entry), OnCancel = () => done(null), Empty = "No entries",
            Keys = (k, n) => HandleKeys(k, n, copy),
        };
        _panel = new(look, () => look.Accent(look.Bold("Session tree")) + look.Muted($"  filter: {Filters[_filter]}"), _list, () => string.Join("  ",
            look.Hint("app.tree.foldOrUp", "fold"), look.Hint("app.tree.unfoldOrDown", "unfold"), look.Hint("app.tree.editLabel", "label"), look.Hint("app.message.copy", "copy"), look.Hint("app.tree.filter.cycleForward", "filter"), Dialogs.Keys(look, "continue here")));
        var at = selected ?? _store.LeafId;
        // The current position may be an entry that the filter leaves out; then its closest visible parent is selected.
        for (var id = at; id is not null; id = _store.Find(id)?.ParentId) if (_list.Visible.FirstOrDefault(n => n.Entry.Id == id) is { } hit) { _list.Select(hit); break; }
    }

    bool Shows(SessionEntry e)
    {
        if (Filters[_filter] == "all") return e.Message is not SystemMessage;
        if (Filters[_filter] == "labeled-only") return _store.LabelOf(e.Id) is not null;
        if (e.Message is UserMessage) return true;
        if (Filters[_filter] == "user-only") return false;
        if (e.Message is SystemMessage || e.Message is ToolResultMessage && Filters[_filter] == "no-tools") return false;
        if (e.Message is AssistantMessage a) return a.Text.Trim().Length > 0 || a.StopReason is StopReason.Error or StopReason.Aborted;
        return e.Message is not null || e.Type is "compaction" or "branch_summary";
    }

    IReadOnlyList<Node> Items()
    {
        var active = _store.Branch().Select(e => e.Id).ToHashSet(); var r = new List<Node>(); var segment = 0;
        // Children of hidden entries move up to the closest visible one.
        static IEnumerable<SessionTreeNode> Reach(SessionTreeNode n, Func<SessionEntry, bool> shows)
        {
            var stack = new Stack<SessionTreeNode>(n.Children.AsEnumerable().Reverse());
            while (stack.TryPop(out var c)) if (shows(c.Entry)) yield return c; else foreach (var x in c.Children.AsEnumerable().Reverse()) stack.Push(x);
        }
        var root = new SessionTreeNode(new([])); root.Children.AddRange(_store.Tree());
        // Without recursion: a long conversation is one deep path.
        var work = new Stack<(SessionTreeNode Node, string Own, string Below)>();
        void Push(SessionTreeNode of, string below, bool top)
        {
            var kids = Reach(of, Shows).OrderByDescending(c => active.Contains(c.Entry.Id)).ToList();
            for (var i = kids.Count - 1; i >= 0; i--)
                if (kids.Count == 1) work.Push((kids[i], below, below));
                else { var last = i == kids.Count - 1; work.Push((kids[i], below + (top ? "" : last ? "└─ " : "├─ "), below + (top ? "" : last ? "   " : "│  "))); }
        }
        Push(root, "", true);
        string? previous = null;
        while (work.TryPop(out var w))
        {
            if (w.Own != w.Below || previous != w.Below) segment++;
            previous = w.Below;
            var id = w.Node.Entry.Id; var kids = Reach(w.Node, Shows).Any();
            r.Add(new(w.Node.Entry, w.Own, active.Contains(id), kids, segment));
            if (!_folded.Contains(id)) Push(w.Node, w.Below, false);
        }
        return r;
    }

    string Plain(SessionEntry e) => e.Message?.PreviewText() ?? e.Type;

    string Row(Node n, bool selected, int width)
    {
        var e = n.Entry; var l = _look;
        static string One(string s) => AnsiText.ReplaceControlCharacters(s.Trim().ReplaceLineEndings(" "));
        var text = e.Message switch
        {
            UserMessage u => l.Accent("user: ") + One(u.PreviewText()),
            AssistantMessage a => l.Fg("success", "assistant: ") + (a.Text.Trim().Length > 0 ? One(a.Text) : a.StopReason is StopReason.Aborted ? l.Muted("(aborted)") : a.ErrorMessage is { } err ? l.Fg("error", One(err)) : l.Muted("(tool calls)")),
            ToolResultMessage t => l.Muted("[" + (_calls.TryGetValue(t.ToolCallId, out var c) ? One(AnsiText.Strip(ToolText.Call(l, c.Name, c.Args, _store.Cwd, false) ?? ToolText.Fallback(l, c.Name, c.Args, false)).Split('\n')[0]) : t.ToolName) + "]"),
            BashExecutionMessage b => l.Fg("bashMode", "[bash]: ") + One(b.Command),
            CompactionSummaryMessage s => l.Fg("borderAccent", $"[compaction: {s.TokensBefore / 1000}k tokens]"),
            BranchSummaryMessage s => l.Fg("warning", "[branch summary]: ") + One(s.Summary),
            CustomMessage m => l.Fg("customMessageLabel", $"[{m.CustomType}]: ") + One(m.PreviewText()),
            _ => l.Dim("[" + e.Type switch { "model_change" => $"model: {e["modelId"]}", "thinking_level_change" => $"thinking: {e["thinkingLevel"]}", "session_info" => $"title: {e["name"]}", "custom" => $"custom: {e["customType"]}", "label" => $"label: {e["label"]}", var t => t } + "]"),
        };
        var label = _store.LabelOf(e.Id) is { } name ? l.Fg("warning", $"[{name}] ") : "";
        var time = _times && label.Length > 0 ? l.Dim(e.Time.ToLocalTime().ToString("MM-dd HH:mm ")) : "";
        return l.Dim(n.Prefix) + (_folded.Contains(e.Id) ? l.Accent("⊞ ") : "") + (n.Active ? l.Accent("• ") : "") + label + time + (selected ? l.Bold(text) : text) + (e.Id == _store.LeafId ? l.Accent(" ← active") : "");
    }

    bool HandleKeys(KeyEvent k, Node? n, Action<string> copy)
    {
        void Filter(int f) { _filter = _filter == f ? 0 : f; _list.Refresh(); _panel.Invalidate(); }
        if (k.Is("app.tree.filter.default")) { _filter = 0; Filter(0); }
        else if (k.Is("app.tree.filter.noTools")) Filter(1);
        else if (k.Is("app.tree.filter.userOnly")) Filter(2);
        else if (k.Is("app.tree.filter.labeledOnly")) Filter(3);
        else if (k.Is("app.tree.filter.all")) Filter(4);
        else if (k.Is("app.tree.filter.cycleForward")) { _filter = (_filter + 1) % Filters.Length; _list.Refresh(); _panel.Invalidate(); }
        else if (k.Is("app.tree.filter.cycleBackward")) { _filter = (_filter + Filters.Length - 1) % Filters.Length; _list.Refresh(); _panel.Invalidate(); }
        else if (n is null) return false;
        else if (k.Is("app.tree.foldOrUp"))
        {
            // Folds at the start of a segment, otherwise goes there.
            var start = _list.Visible.First(x => x.Segment == n.Segment);
            if (start != n || !n.HasChildren || !_folded.Add(n.Entry.Id)) { if (start != n) _list.Select(start); else if (_list.Visible.LastOrDefault(x => x.Segment == n.Segment - 1) is { } up) _list.Select(up); }
            else Again(n);
        }
        else if (k.Is("app.tree.unfoldOrDown")) { if (_folded.Remove(n.Entry.Id)) Again(n); else _list.Select(_list.Visible.FirstOrDefault(x => x.Segment == n.Segment + 1) ?? _list.Visible.Last(x => x.Segment == n.Segment)); }
        else if (_list.Query.Length == 0 && (k.Is("app.tree.editLabel") || k.Text == "L")) _ = Label(n);
        else if (_list.Query.Length == 0 && (k.Is("app.tree.toggleLabelTimestamp") || k.Text == "T")) _times = !_times;
        else if (k.Is("app.message.copy")) copy(Plain(n.Entry));
        else return false;
        return true;
        void Again(Node at) { _list.Refresh(); _list.Select(_list.Visible.FirstOrDefault(x => x.Entry.Id == at.Entry.Id)); }
        async Task Label(Node at) { if (await _ask("Label (empty removes it)", _store.LabelOf(at.Entry.Id)) is { } name) { _store.SetLabel(at.Entry.Id, name.Trim() is { Length: > 0 } t ? t : null); Again(at); } }
    }

    public bool Focused { get => _panel.Focused; set => _panel.Focused = value; }
    public bool HandleKey(KeyEvent key) => _panel.HandleKey(key);
    public IReadOnlyList<string> Render(int width) => _panel.Render(width);
    public void Invalidate() => _panel.Invalidate();
    public MouseResult? HandleMouse(MouseEvent e) => _panel.HandleMouse(e);
}
