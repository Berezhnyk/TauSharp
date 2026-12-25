namespace TauSharp.Tui;

public sealed record InputOptions
{
    public string Prompt { get; init; } = "> ";
    /// <summary>Shown while the input is empty.</summary>
    public string Placeholder { get; init; } = "";
    public Func<string, string> PlaceholderStyle { get; init; } = text => text;
}

/// <summary>A text field of one line that scrolls sideways.</summary>
public sealed class Input(InputOptions? options = null) : IFocusable, IMouseComponent
{
    private enum Edit { None, Kill, Yank, Type }

    private readonly InputOptions _options = options ?? new();
    private readonly KillRing _killRing = new();
    private sealed record State(string Value, int Cursor);
    private readonly UndoStack<State> _undo = new();
    private string _value = "";
    private int _cursor;
    private int _startColumn; // The first column that shows
    private Edit _lastEdit;

    public Action<string>? OnSubmit { get; set; }
    public Action? OnEscape { get; set; }
    public bool Focused { get; set; }

    /// <summary>The text. Setting it puts the cursor at the end and can be undone.</summary>
    public string Value
    {
        get => _value;
        set
        {
            _lastEdit = Edit.None;
            if (value != _value) PushUndo();
            _value = value;
            _cursor = value.Length;
        }
    }

    public bool HandleKey(KeyEvent key)
    {
        if (key.IsPaste)
        {
            _lastEdit = Edit.None;
            PushUndo();
            Insert((key.Text ?? "").Replace("\r", "").Replace("\n", "").Replace("\t", "    "));
            return true;
        }
        var keys = Keybindings.Current;
        bool Is(string binding) => keys.Matches(key, binding);

        if (Is(TuiKeybindings.SelectCancel)) OnEscape?.Invoke();
        else if (Is(TuiKeybindings.EditorUndo)) Undo();
        else if (Is(TuiKeybindings.InputSubmit)) OnSubmit?.Invoke(_value);
        else if (Is(TuiKeybindings.EditorDeleteCharBackward)) Delete(_cursor - Previous());
        else if (Is(TuiKeybindings.EditorDeleteCharForward)) Delete(Next() - _cursor, forward: true);
        else if (Is(TuiKeybindings.EditorDeleteWordBackward)) Kill(WordNavigation.FindBackward(_value, _cursor), _cursor);
        else if (Is(TuiKeybindings.EditorDeleteWordForward)) Kill(_cursor, WordNavigation.FindForward(_value, _cursor));
        else if (Is(TuiKeybindings.EditorDeleteToLineStart)) Kill(0, _cursor);
        else if (Is(TuiKeybindings.EditorDeleteToLineEnd)) Kill(_cursor, _value.Length);
        else if (Is(TuiKeybindings.EditorYank)) Yank();
        else if (Is(TuiKeybindings.EditorYankPop)) YankPop();
        else if (Is(TuiKeybindings.EditorCursorLeft)) MoveTo(Previous());
        else if (Is(TuiKeybindings.EditorCursorRight)) MoveTo(Next());
        else if (Is(TuiKeybindings.EditorCursorLineStart)) MoveTo(0);
        else if (Is(TuiKeybindings.EditorCursorLineEnd)) MoveTo(_value.Length);
        else if (Is(TuiKeybindings.EditorCursorWordLeft)) MoveWord(WordNavigation.FindBackward(_value, _cursor));
        else if (Is(TuiKeybindings.EditorCursorWordRight)) MoveWord(WordNavigation.FindForward(_value, _cursor));
        else if (key.Text is { Length: > 0 } text && !text.Any(char.IsControl))
        {
            // Typing a word is one step to undo.
            if (_lastEdit != Edit.Type || text.Any(char.IsWhiteSpace)) PushUndo();
            _lastEdit = Edit.Type;
            Insert(text);
        }
        else return false;
        return true;
    }

    public MouseResult? HandleMouse(MouseEvent e)
    {
        if (e is not { Type: MouseEventType.Press, Button: MouseButton.Left, Y: 0 }) return null;
        var target = _startColumn + Math.Max(0, e.X - AnsiText.VisibleWidth(_options.Prompt));
        int column = 0, cursor = 0;
        foreach (var grapheme in Graphemes.Enumerate(_value))
        {
            column += AnsiText.VisibleWidth(grapheme);
            if (target < column) break;
            cursor += grapheme.Length;
        }
        MoveTo(cursor);
        return new(Focus: true);
    }

    private int Previous() => _cursor == 0 ? 0 : _cursor - Graphemes.LastLength(_value.AsSpan(0, _cursor));
    private int Next() => _cursor == _value.Length ? _cursor : _cursor + Graphemes.NextLength(_value.AsSpan(_cursor));

    private void MoveTo(int cursor)
    {
        _lastEdit = Edit.None;
        _cursor = cursor;
    }

    private void MoveWord(int cursor)
    {
        if (cursor != _cursor) MoveTo(cursor);
    }

    private void Insert(string text)
    {
        _value = _value.Insert(_cursor, text);
        _cursor += text.Length;
    }

    private void Delete(int length, bool forward = false)
    {
        _lastEdit = Edit.None;
        if (length <= 0) return;
        PushUndo();
        if (!forward) _cursor -= length;
        _value = _value.Remove(_cursor, length);
    }

    /// <summary>Deletes a range for <see cref="Yank"/>. Deletions in a row become one entry.</summary>
    private void Kill(int start, int end)
    {
        if (start == end) return;
        PushUndo();
        _killRing.Push(_value[start..end], prepend: start < _cursor, accumulate: _lastEdit == Edit.Kill);
        _lastEdit = Edit.Kill;
        _value = _value.Remove(start, end - start);
        _cursor = start;
    }

    private void Yank()
    {
        if (_killRing.Peek() is not { Length: > 0 } text) return;
        PushUndo();
        Insert(text);
        _lastEdit = Edit.Yank;
    }

    /// <summary>Replaces the text that was just yanked with the entry before it.</summary>
    private void YankPop()
    {
        if (_lastEdit != Edit.Yank || _killRing.Count <= 1) return;
        PushUndo();
        var length = _killRing.Peek()!.Length;
        _cursor -= length;
        _value = _value.Remove(_cursor, length);
        _killRing.Rotate();
        Insert(_killRing.Peek()!);
    }

    private void PushUndo() => _undo.Push(new(_value, _cursor));

    private void Undo()
    {
        if (_undo.Pop() is not { } state) return;
        (_value, _cursor) = state;
        _lastEdit = Edit.None;
    }

    public IReadOnlyList<string> Render(int width)
    {
        var available = width - AnsiText.VisibleWidth(_options.Prompt);
        if (available <= 0) return [AnsiText.Truncate(_options.Prompt, width, "")];

        var text = _value;
        var cursor = _cursor;
        Func<string, string> style = text => text;
        _startColumn = 0;
        if (text.Length == 0 && _options.Placeholder.Length > 0)
        {
            text = AnsiText.Truncate(_options.Placeholder, available, "");
            style = _options.PlaceholderStyle;
        }
        else if (AnsiText.VisibleWidth(text) is var total && total >= available)
        {
            // Keep the cursor near the middle, and room for it after the last character.
            var visible = cursor == text.Length ? available - 1 : available;
            var column = AnsiText.VisibleWidth(text[..cursor]);
            var half = visible / 2;
            _startColumn = column < half ? 0 : column > total - half ? Math.Max(0, total - visible) : column - half;
            cursor = AnsiText.Slice(text, _startColumn, Math.Max(0, column - _startColumn), strict: true).Length;
            text = AnsiText.Slice(text, _startColumn, visible, strict: true);
            cursor = Math.Min(cursor, text.Length);
        }

        var length = cursor < text.Length ? Graphemes.NextLength(text.AsSpan(cursor)) : 0;
        var line = text[..cursor] + (Focused ? LineComposer.CursorMarker : "") + LineComposer.FakeCursor(style(length > 0 ? text.Substring(cursor, length) : " "))
            + (cursor + length < text.Length ? style(text[(cursor + length)..]) : "");
        return [_options.Prompt + line + new string(' ', Math.Max(0, available - AnsiText.VisibleWidth(line)))];
    }
}
