using TauSharp.CodingAgent;
using TauSharp.Tui;

namespace TauSharp.Cli.Interactive;

/// <summary>Finds a session of this directory or of all, and renames or deletes sessions.</summary>
sealed class SessionPicker : IFocusable, IMouseComponent
{
    readonly Panel _panel; readonly PickList<SessionSummary> _list; readonly Look _look; readonly IUiDispatcher _ui;
    readonly Func<bool, List<SessionSummary>> _load; readonly string? _current; readonly Action _render;
    readonly List<SessionSummary>?[] _loaded = new List<SessionSummary>?[2];
    bool _all, _path, _named; int _sort; string? _message; SessionSummary? _deleting; Input? _rename;
    static readonly string[] Sorts = ["recent", "threaded"];

    /// <param name="load">Lists the sessions of the directory (false) or all (true). Runs in the background.</param>
    public SessionPicker(Look look, IUiDispatcher ui, Action render, Func<bool, List<SessionSummary>> load, string? current, int rows, Action<SessionSummary?> done)
    {
        (_look, _ui, _render, _load, _current) = (look, ui, render, load, current);
        _list = new(look, Items, s => $"{s.Name} {s.FirstMessage} {s.SearchText} {s.Cwd} {s.Id}", Row) { MaxVisible = Math.Clamp(rows - 14, 5, 25), Keys = HandleKeys, OnSelect = s => done(s), OnCancel = () => done(null), Empty = "No sessions" };
        _panel = new(look, Title, _list, Hint);
        Load();
    }

    string Title()
    {
        string Tab(string t, bool on) => on ? _look.Accent(_look.Bold(t)) : _look.Muted(t);
        return _look.Bold("Resume session") + "  " + Tab("This directory", !_all) + _look.Dim(" | ") + Tab("All", _all) + _look.Muted($"   sort: {Sorts[_sort]}" + (_named ? ", named only" : ""));
    }
    string Hint() => _rename is not null ? _look.Accent("New name: ") + _rename.Render(60)[0]
        : _deleting is not null ? _look.Fg("error", $"Delete this session? ") + Dialogs.Keys(_look, "delete")
        : _message is not null ? _look.Fg("warning", _message)
        : string.Join("  ", _look.Key("tab", "scope"), _look.Hint("app.session.toggleSort", "sort"), _look.Hint("app.session.toggleNamedFilter", "named"), _look.Hint("app.session.togglePath", "path"), _look.Hint("app.session.rename", "rename"), _look.Hint("app.session.delete", "delete"), Dialogs.Keys(_look, "open"));

    void Load()
    {
        var i = _all ? 1 : 0;
        if (_loaded[i] is not null) { _list.Refresh(); return; }
        _message = "Loading sessions..."; var all = _all;
        Task.Run(() => _load(all)).ContinueWith(t => _ui.Post(() => { _loaded[i] = t.IsCompletedSuccessfully ? t.Result : []; _message = t.Exception?.InnerException?.Message; _list.Refresh(); _panel.Invalidate(); _render(); }), TaskScheduler.Default);
    }

    readonly Dictionary<string, int> _depth = [];
    IReadOnlyList<SessionSummary> Items()
    {
        _depth.Clear();
        IEnumerable<SessionSummary> s = _loaded[_all ? 1 : 0] ?? [];
        if (_named) s = s.Where(x => x.Name is not null);
        var sorted = s.OrderByDescending(x => x.Modified).ToList();
        if (_sort != 1) return sorted;
        // Forks stand below the session they came from.
        var paths = sorted.Select(x => x.Path).ToHashSet(); var children = sorted.Where(x => x.ParentSession is { } p && paths.Contains(p) && p != x.Path).ToLookup(x => x.ParentSession!); var r = new List<SessionSummary>();
        void Add(SessionSummary x, int d) { if (!_depth.TryAdd(x.Path, d)) return; r.Add(x); foreach (var c in children[x.Path]) Add(c, d + 1); }
        foreach (var x in sorted.Where(x => x.ParentSession is not { } p || !paths.Contains(p))) Add(x, 0);
        foreach (var x in sorted) Add(x, 0);
        return r;
    }

    string Row(SessionSummary s, bool selected, int width)
    {
        var right = $"{s.MessageCount}  {Look.Age(s.Modified),4}" + (_all || _path ? "  " + AppPaths.Display(_path ? s.Path : s.Cwd) : "");
        var tree = _depth.GetValueOrDefault(s.Path) is > 0 and var d ? new string(' ', (d - 1) * 2) + "└ " : "";
        var text = (s.Name ?? s.FirstMessage).ReplaceLineEndings(" ").Trim(); if (text.Length == 0) text = "(empty)";
        var shown = AnsiText.Truncate(AnsiText.ReplaceControlCharacters(text), Math.Max(10, width - AnsiText.VisibleWidth(right) - tree.Length - 2), "…", true);
        shown = s == _deleting ? _look.Fg("error", shown) : s.Path == _current ? _look.Accent(shown) : s.Name is not null ? _look.Fg("warning", shown) : shown;
        return _look.Dim(tree) + (selected ? _look.Bold(shown) : shown) + "  " + _look.Dim(right);
    }

    bool HandleKeys(KeyEvent k, SessionSummary? s)
    {
        if (_rename is not null)
        {
            if (k.Is(TuiKeybindings.SelectCancel)) _rename = null; else _rename.HandleKey(k);
            return Changed();
        }
        if (_deleting is { } d)
        {
            if (k.Is(TuiKeybindings.SelectConfirm)) { try { File.Delete(d.Path); foreach (var l in _loaded) l?.RemoveAll(x => x.Path == d.Path); _deleting = null; _list.Refresh(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _message = e.Message; } }
            _deleting = null; return Changed();
        }
        _message = _loaded[_all ? 1 : 0] is null ? _message : null;
        if (k.Is(TuiKeybindings.InputTab)) { _all = !_all; Load(); }
        else if (k.Is("app.session.toggleSort")) { _sort = (_sort + 1) % 2; _list.Refresh(); }
        else if (k.Is("app.session.toggleNamedFilter")) { _named = !_named; _list.Refresh(); }
        else if (k.Is("app.session.togglePath")) _path = !_path;
        else if (s is not null && (k.Is("app.session.delete") || _list.Query.Length == 0 && k.Is("app.session.deleteNoninvasive")))
        { if (s.Path == _current) _message = "The open session cannot be deleted"; else _deleting = s; }
        else if (s is not null && k.Is("app.session.rename"))
        {
            _rename = new(new() { Prompt = "" }) { Value = s.Name ?? "", Focused = true };
            _rename.OnSubmit = name =>
            {
                _rename = null;
                try { SessionStore.Open(s.Path).SetName(name); foreach (var l in _loaded) { var i = l?.IndexOf(s) ?? -1; if (i >= 0) l![i] = s with { Name = name.Trim() is { Length: > 0 } n ? n : null }; } _list.Refresh(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { _message = e.Message; }
            };
        }
        else { _panel.Invalidate(); return false; }
        return Changed();
        bool Changed() { _panel.Invalidate(); return true; }
    }

    public bool Focused { get => _panel.Focused; set => _panel.Focused = value; }
    public bool HandleKey(KeyEvent key) => _panel.HandleKey(key);
    public IReadOnlyList<string> Render(int width) => _panel.Render(width);
    public void Invalidate() => _panel.Invalidate();
    public MouseResult? HandleMouse(MouseEvent e) => _panel.HandleMouse(e);
}
