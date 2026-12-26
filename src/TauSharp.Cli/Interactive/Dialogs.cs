using System.Text;
using TauSharp.CodingAgent;
using TauSharp.Tui;

namespace TauSharp.Cli.Interactive;

/// <summary>A framed component that stands in place of the editor and passes keys to its content.</summary>
sealed class Panel(Look look, Func<string>? title, IFocusable content, Func<string>? hint = null) : IFocusable, IMouseComponent
{
    readonly Container _all = new(new IComponent?[]
    {
        new Border(look.Fg("border")), title is null ? null : new Note(look, title, 1, 0), title is null ? null : new Spacer(1), content,
        hint is null ? null : new Spacer(1), hint is null ? null : new Note(look, hint, 1, 0), new Border(look.Fg("border")),
    }.OfType<IComponent>());

    public Func<KeyEvent, bool>? Keys { get; init; }
    public bool Focused { get => content.Focused; set => content.Focused = value; }
    public bool HandleKey(KeyEvent key) => Keys?.Invoke(key) == true || content.HandleKey(key);
    public IReadOnlyList<string> Render(int width) => _all.Render(width);
    public void Invalidate() => _all.Invalidate();
    public MouseResult? HandleMouse(MouseEvent e) => _all.HandleMouse(e);
}

/// <summary>A list with a search field. All pickers use it.</summary>
/// <param name="items">Called again by <see cref="Refresh"/>.</param>
/// <param name="search">The text that the search looks at.</param>
/// <param name="row">Draws an item without its cursor. Gets whether it is selected and the width.</param>
sealed class PickList<T>(Look look, Func<IReadOnlyList<T>> items, Func<T, string> search, Func<T, bool, int, string> row) : IFocusable, IMouseComponent where T : class
{
    readonly Input _input = new();
    IReadOnlyList<T>? _all, _shown;
    int _selected, _top;

    public int MaxVisible { get; init; } = 10;
    public bool Searchable { get; init; } = true;
    public string Empty { get; init; } = "Nothing found";
    public Action<T>? OnSelect { get; set; }
    public Action? OnCancel { get; set; }
    /// <summary>Handles keys before the list does.</summary>
    public Func<KeyEvent, T?, bool>? Keys { get; init; }
    /// <summary>Lines about the selected item, below the list.</summary>
    public Func<T, string?>? Detail { get; init; }
    public Action<T>? OnMove { get; init; }

    public string Query { get => _input.Value; set { _input.Value = value; Filter(null); } }
    public T? Selected => Shown.ElementAtOrDefault(_selected);
    IReadOnlyList<T> Shown => _shown ?? Filter(null);
    public IReadOnlyList<T> Visible => Shown;
    public bool Focused { get => _input.Focused; set => _input.Focused = value && Searchable; }

    IReadOnlyList<T> Filter(T? keep)
    {
        _all ??= items();
        _shown = _input.Value.Trim() is { Length: > 0 } q ? FuzzyMatcher.Filter(_all, q, search) : _all;
        var i = keep is null ? -1 : _shown.ToList().IndexOf(keep);
        _selected = i >= 0 ? i : keep is null ? 0 : Math.Clamp(_selected, 0, Math.Max(0, _shown.Count - 1));
        return _shown;
    }
    public void Refresh(T? keep = null) { keep ??= Selected; _all = null; Filter(keep); }
    public void Select(T? item) { var i = item is null ? -1 : Shown.ToList().IndexOf(item); if (i >= 0) _selected = i; }

    void Move(int to) { var n = Shown.Count; if (n == 0) return; _selected = to < 0 ? n - 1 : to >= n ? 0 : to; OnMove?.Invoke(Shown[_selected]); }
    void Page(int by) { if (Shown.Count == 0) return; _selected = Math.Clamp(_selected + by, 0, Shown.Count - 1); OnMove?.Invoke(Shown[_selected]); }

    public bool HandleKey(KeyEvent k)
    {
        if (Keys?.Invoke(k, Selected) == true) return true;
        if (k.Is(TuiKeybindings.SelectUp)) Move(_selected - 1);
        else if (k.Is(TuiKeybindings.SelectDown)) Move(_selected + 1);
        else if (k.Is(TuiKeybindings.SelectPageUp)) Page(-MaxVisible);
        else if (k.Is(TuiKeybindings.SelectPageDown)) Page(MaxVisible);
        else if (k.Is(TuiKeybindings.SelectConfirm)) { if (Selected is { } s) OnSelect?.Invoke(s); }
        else if (k.Is(TuiKeybindings.SelectCancel)) OnCancel?.Invoke();
        else if (!Searchable) return false;
        else { var before = _input.Value; var used = _input.HandleKey(k); if (_input.Value != before) Filter(null); return used; }
        return true;
    }

    public void Invalidate() { }
    public IReadOnlyList<string> Render(int width)
    {
        var r = new List<string>();
        if (Searchable) { r.AddRange(_input.Render(width)); r.Add(""); }
        _top = r.Count;
        var n = Shown.Count;
        if (n == 0) r.Add(look.Muted("  " + Empty));
        var start = Start(n);
        for (var i = start; i < Math.Min(n, start + MaxVisible); i++)
        {
            var sel = i == _selected;
            r.Add(AnsiText.Truncate((sel ? look.Accent("→ ") : "  ") + row(Shown[i], sel, width - 2), width, "…"));
        }
        if (n > MaxVisible) r.Add(look.Muted($"  ({_selected + 1}/{n})"));
        if (Selected is { } s && Detail?.Invoke(s) is { Length: > 0 } d) { r.Add(""); r.AddRange(new Text(d, 2, 0).Render(width)); }
        return r;
    }
    int Start(int n) => Math.Max(0, Math.Min(_selected - MaxVisible / 2, n - MaxVisible));

    public MouseResult? HandleMouse(MouseEvent e)
    {
        if (e.Type == MouseEventType.Wheel) return null;
        var i = Start(Shown.Count) + e.Y - _top;
        if (e.Button != MouseButton.Left || e.Y < _top || i >= Shown.Count || i >= Start(Shown.Count) + MaxVisible) return null;
        if (e.Type == MouseEventType.Press) { _selected = i; return MouseResult.Handled; }
        if (e.Type == MouseEventType.Click) { OnSelect?.Invoke(Shown[i]); return MouseResult.Handled; }
        return null;
    }
}

sealed record Choice(string Id, string Label, string? Description = null);

/// <summary>A text field whose content shows as dots.</summary>
sealed class SecretInput(Action<string> submit, Action cancel) : IFocusable
{
    readonly StringBuilder _text = new();
    public bool Focused { get; set; }
    public bool HandleKey(KeyEvent k)
    {
        if (k.Is(TuiKeybindings.SelectCancel)) cancel();
        else if (k.Is(TuiKeybindings.InputSubmit)) submit(_text.ToString());
        else if (k.Is(TuiKeybindings.EditorDeleteToLineStart)) _text.Clear();
        else if (k.Is(TuiKeybindings.EditorDeleteCharBackward)) { if (_text.Length > 0) _text.Length--; }
        else if (k.Text is { Length: > 0 } t) _text.Append(new string([.. t.Where(c => !char.IsControl(c))]));
        else return false;
        return true;
    }
    public IReadOnlyList<string> Render(int width) { var n = Math.Min(_text.Length, Math.Max(1, width - 4)); return ["> " + new string('•', n) + "\x1b[7m \x1b[27m"]; }
}

/// <summary>Builds the usual dialogs. Each gets the function that ends it.</summary>
static class Dialogs
{
    public static string Keys(Look l, string confirm = "select") => l.Hint(TuiKeybindings.SelectConfirm, confirm) + "  " + l.Hint(TuiKeybindings.SelectCancel, "cancel");

    public static IFocusable Pick(Look l, string title, IReadOnlyList<Choice> choices, Action<Choice?> done, string? selected = null, bool? search = null, Action<Choice>? preview = null, bool check = true)
    {
        var width = choices.Count == 0 ? 0 : Math.Min(40, choices.Max(c => AnsiText.VisibleWidth(c.Label)));
        var list = new PickList<Choice>(l, () => choices, c => c.Label + " " + c.Id, (c, sel, _) =>
        {
            var label = c.Description is null ? c.Label : c.Label + new string(' ', Math.Max(0, width - AnsiText.VisibleWidth(c.Label)));
            return (sel ? l.Accent(label) : label) + (check && c.Id == selected ? l.Fg("success", " ✓") : "") + (c.Description is { } d ? "  " + l.Muted(d) : "");
        }) { Searchable = search ?? choices.Count > 10, OnSelect = c => done(c), OnCancel = () => done(null), OnMove = preview };
        if (selected is not null) list.Select(choices.FirstOrDefault(c => c.Id == selected));
        return new Panel(l, () => l.Accent(l.Bold(title)), list, () => l.Hint("tui.select.up", "") + l.Hint("tui.select.down", "navigate") + "  " + Keys(l));
    }

    public static IFocusable Text(Look l, string title, string? value, string? placeholder, bool secret, Action<string?> done)
    {
        IFocusable field;
        if (secret) field = new SecretInput(done, () => done(null));
        else field = new Input(new() { Placeholder = placeholder ?? "", PlaceholderStyle = l.Fg("dim") }) { Value = value ?? "", OnSubmit = done, OnEscape = () => done(null) };
        return new Panel(l, () => l.Accent(title), field, () => Keys(l, "submit")) { Keys = k => { if (secret || !k.Is(TuiKeybindings.SelectCancel)) return false; done(null); return true; } };
    }

    public static IFocusable Editor(Look l, TuiBase tui, string title, string? value, Func<string, Task<string?>> external, Action<string?> done)
    {
        var editor = new Editor(tui, new() { Border = l.Fg("borderMuted"), SelectList = l.SelectList }) { OnSubmit = done };
        editor.SetText(value ?? "");
        return new Panel(l, () => l.Accent(title), editor, () => Keys(l, "submit") + "  " + l.Hint(TuiKeybindings.InputNewLine, "newline") + "  " + l.Hint("app.editor.external", "external editor"))
        {
            Keys = k =>
            {
                if (k.Is(TuiKeybindings.SelectCancel)) done(null);
                else if (k.Is("app.editor.external")) _ = Open(); else return false;
                return true;
                async Task Open() { if (await external(editor.GetExpandedText()) is { } t) editor.SetText(t); }
            },
        };
    }
}
