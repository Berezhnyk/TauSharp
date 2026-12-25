using System.Text;
using System.Text.RegularExpressions;

namespace TauSharp.Tui;

public sealed record EditorTheme
{
    public Func<string, string> Border { get; init; } = text => text;
    public SelectListTheme SelectList { get; init; } = new();
}

public sealed record EditorOptions
{
    public int PaddingX { get; init; }
    public int AutocompleteMaxVisible { get; init; } = 5;
}

/// <summary>What an application needs from a prompt editor, so that extensions can bring their own.</summary>
public interface IEditor : IFocusable
{
    string GetText();
    void SetText(string text);
    Action<string>? OnSubmit { get; set; }
    Action<string>? OnChange { get; set; }

    void AddToHistory(string text) { }
    void InsertText(string text) => SetText(GetText() + text);
    /// <summary>The text with everything that the editor shows shortened.</summary>
    string GetExpandedText() => GetText();
    IAutocompleteProvider? AutocompleteProvider { get => null; set { } }
    Func<string, string>? BorderColor { get => null; set { } }
    int PaddingX { get => 0; set { } }
    int AutocompleteMaxVisible { get => 0; set { } }
}

/// <summary>An editor for prompts of several lines, with history, undo, a kill ring and autocomplete.</summary>
public partial class Editor : IEditor, IMouseComponent, IFocusOptions
{
    private const int MaxHistory = 100;

    private enum Edit { None, Kill, Yank, Type }

    private sealed record State(EditorText Text, PasteMarkers Pastes);

    private readonly TuiBase _tui;
    private readonly EditorTheme _theme;
    private readonly KillRing _killRing = new();
    private readonly UndoStack<State> _undo = new();
    private readonly List<string> _history = []; // The latest is first
    private int _historyIndex = -1;
    private EditorText? _historyDraft;
    private EditorText _text = EditorText.Empty;
    private PasteMarkers _pastes = PasteMarkers.Empty;
    private Edit _lastEdit;
    private int _jump; // 1 or -1 while waiting for the character to jump to

    public Editor(TuiBase tui, EditorTheme theme, EditorOptions? options = null)
    {
        (_tui, _theme, BorderColor) = (tui, theme, theme.Border);
        PaddingX = options?.PaddingX ?? 0;
        AutocompleteMaxVisible = options?.AutocompleteMaxVisible ?? 5;
    }

    public Action<string>? OnSubmit { get; set; }
    public Action<string>? OnChange { get; set; }
    public bool DisableSubmit { get; set; }
    public bool Focused { get; set; }

    public Func<string, string> BorderColor { get; set { field = value; _tui.RequestRender(); } }
    Func<string, string>? IEditor.BorderColor { get => BorderColor; set => BorderColor = value ?? _theme.Border; }
    public int PaddingX { get; set { field = Math.Max(0, value); _tui.RequestRender(); } }
    public int AutocompleteMaxVisible { get; set { field = Math.Clamp(value, 3, 20); _tui.RequestRender(); } }

    /// <summary>The lines and the cursor.</summary>
    public EditorText Text => _text;
    public string GetText() => string.Join('\n', _text.Lines);
    public string GetExpandedText() => _pastes.Expand(GetText());

    /// <summary>Replaces the text and puts the cursor at its end. Can be undone.</summary>
    public void SetText(string text)
    {
        CancelAutocomplete();
        _lastEdit = Edit.None;
        LeaveHistory();
        text = Normalize(text);
        if (text != GetText()) PushUndo();
        _pastes = PasteMarkers.Empty;
        ReplaceText(text);
    }

    /// <summary>Inserts text at the cursor, as one step to undo.</summary>
    public void InsertText(string text)
    {
        if (text.Length == 0) return;
        CancelAutocomplete();
        PushUndo();
        _lastEdit = Edit.None;
        LeaveHistory();
        Insert(Normalize(text));
    }

    public void AddToHistory(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        _history.Remove(text);
        _history.Insert(0, text);
        if (_history.Count > MaxHistory) _history.RemoveAt(MaxHistory);
    }

    private static string Normalize(string text) => text.ReplaceLineEndingsSimple().Replace("\t", "    ");

    // ---- Changing the text ----

    private void RaiseChange()
    {
        OnChange?.Invoke(GetText());
        _tui.RequestRender();
    }

    private void SetCursor(int line, int column)
    {
        _text = _text with { Line = line, Column = column };
        ForgetVerticalColumn();
    }

    private void ReplaceText(string text, bool cursorAtStart = false)
    {
        _removedTrigger = null;
        var lines = text.Split('\n');
        _text = cursorAtStart ? new(lines, 0, 0) : new(lines, lines.Length - 1, lines[^1].Length);
        ForgetVerticalColumn();
        _scrollTop = 0;
        RaiseChange();
    }

    /// <summary>Replaces the text between a place and the cursor. The cursor goes behind the new text.</summary>
    private void Replace(int line, int column, string text, bool raise = true)
    {
        var (startLine, startColumn, endLine, endColumn) = (line, column).CompareTo((_text.Line, _text.Column)) <= 0
            ? (line, column, _text.Line, _text.Column) : (_text.Line, _text.Column, line, column);
        var lines = _text.Lines;
        var inserted = text.Split('\n');
        var lastLength = inserted[^1].Length + (inserted.Length == 1 ? startColumn : 0);
        inserted[0] = lines[startLine][..startColumn] + inserted[0];
        inserted[^1] += lines[endLine][endColumn..];
        _text = new([.. lines.Take(startLine), .. inserted, .. lines.Skip(endLine + 1)], startLine + inserted.Length - 1, lastLength);
        ForgetVerticalColumn();
        if (raise) RaiseChange();
    }

    private void Insert(string text) => Replace(_text.Line, _text.Column, text);

    private string TextToCursor(int line, int column)
    {
        var forward = (line, column).CompareTo((_text.Line, _text.Column)) > 0;
        var (from, to) = forward ? ((_text.Line, _text.Column), (line, column)) : ((line, column), (_text.Line, _text.Column));
        if (from.Item1 == to.Item1) return _text.Lines[from.Item1][from.Item2..to.Item2];
        var text = new StringBuilder(_text.Lines[from.Item1][from.Item2..]);
        for (var i = from.Item1 + 1; i < to.Item1; i++) text.Append('\n').Append(_text.Lines[i]);
        return text.Append('\n').Append(_text.Lines[to.Item1], 0, to.Item2).ToString();
    }

    /// <summary>Deletes from the cursor to a place. Deletions in a row become one entry of the kill ring.</summary>
    private void Kill((int Line, int Column) target)
    {
        LeaveHistory();
        if (target == (_text.Line, _text.Column)) return;
        PushUndo();
        _killRing.Push(TextToCursor(target.Line, target.Column), prepend: target.CompareTo((_text.Line, _text.Column)) < 0, accumulate: _lastEdit == Edit.Kill);
        _lastEdit = Edit.Kill;
        Replace(target.Line, target.Column, "");
    }

    private void Delete((int Line, int Column) target)
    {
        LeaveHistory();
        _lastEdit = Edit.None;
        if (target != (_text.Line, _text.Column))
        {
            PushUndo();
            var deleted = TextToCursor(target.Line, target.Column);
            Replace(target.Line, target.Column, "", raise: false);
            if (_pastes.IsMarker(deleted))
            {
                (_pastes, var renumber) = _pastes.Remove(deleted);
                _text = new([.. _text.Lines.Select(renumber)], _text.Line, renumber(_text.BeforeCursor).Length);
            }
            RaiseChange();
        }
        if (IsShowingAutocomplete) UpdateAutocomplete();
        else if (IsInSlashCommand(_text.BeforeCursor) || IsInTriggerContext) RequestAutocomplete(force: false, isTab: false);
    }

    private void Yank()
    {
        if (_killRing.Peek() is not { } text) return;
        LeaveHistory();
        PushUndo();
        Insert(text);
        _lastEdit = Edit.Yank;
    }

    /// <summary>Replaces the text that was just yanked with the entry before it.</summary>
    private void YankPop()
    {
        if (_lastEdit != Edit.Yank || _killRing.Count <= 1) return;
        PushUndo();
        var old = _killRing.Peek()!.Split('\n');
        var line = _text.Line - (old.Length - 1);
        var column = old.Length == 1 ? _text.Column - old[0].Length : _text.Lines[line].Length - old[0].Length;
        _killRing.Rotate();
        Replace(line, column, _killRing.Peek()!);
    }

    private void PushUndo() => _undo.Push(new(_text, _pastes));

    private void Undo()
    {
        LeaveHistory();
        if (_undo.Pop() is not { } state) return;
        _removedTrigger = null;
        (_text, _pastes) = state;
        _lastEdit = Edit.None;
        ForgetVerticalColumn();
        RaiseChange();
    }

    private void Type(string text)
    {
        LeaveHistory();
        // Undo removes a word with the space before it.
        if (_lastEdit != Edit.Type || text.Any(char.IsWhiteSpace)) PushUndo();
        _lastEdit = Edit.Type;
        Insert(text);
        if (IsShowingAutocomplete) UpdateAutocomplete();
        else if (text == "/" ? _text.Line == 0 && _text.BeforeCursor.Trim() == "/"
            : _triggers.Contains(text) ? IsInTriggerContext
            : (text is [var c] && (char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') || AnsiText.IsCjkBreak(text)) && (IsInSlashCommand(_text.BeforeCursor) || IsInTriggerContext))
            RequestAutocomplete(force: false, isTab: false);
    }

    [GeneratedRegex(@"\x1b\[(\d+);5u")]
    private static partial Regex EncodedControl { get; }

    private void Paste(string text)
    {
        CancelAutocomplete();
        LeaveHistory();
        _lastEdit = Edit.None;
        PushUndo();
        // tmux can encode line breaks in pasted text as Ctrl+J.
        text = EncodedControl.Replace(text, match => int.TryParse(match.Groups[1].ValueSpan, out var code) && code < 128 && char.IsAsciiLetter((char)code) ? ((char)(code & 31)).ToString() : match.Value);
        text = string.Concat(Normalize(text).Where(c => c == '\n' || c >= ' '));
        if (text.Length > 0 && text[0] is '/' or '~' or '.' && _text.BeforeCursor is [.., var last] && (char.IsAsciiLetterOrDigit(last) || last == '_')) text = " " + text;
        if (_pastes.Add(text) is { } added) (_pastes, text) = added;
        Insert(text);
    }

    private void AddNewLine()
    {
        CancelAutocomplete();
        LeaveHistory();
        _lastEdit = Edit.None;
        PushUndo();
        Insert("\n");
    }

    private void Submit()
    {
        CancelAutocomplete();
        _removedTrigger = null;
        var text = GetExpandedText().Trim();
        _text = EditorText.Empty;
        _pastes = PasteMarkers.Empty;
        _layout = null;
        LeaveHistory();
        ForgetVerticalColumn();
        _scrollTop = 0;
        _undo.Clear();
        _lastEdit = Edit.None;
        RaiseChange();
        OnSubmit?.Invoke(text);
    }

    // ---- History ----

    private void LeaveHistory()
    {
        _historyIndex = -1;
        _historyDraft = null;
    }

    private void BrowseHistory(int step)
    {
        _lastEdit = Edit.None;
        var index = _historyIndex + step;
        if (index < -1 || index >= _history.Count) return;
        if (_historyIndex == -1)
        {
            PushUndo();
            _historyDraft = _text;
        }
        _historyIndex = index;
        if (index >= 0)
        {
            ReplaceText(_history[index], cursorAtStart: step > 0);
            return;
        }
        _text = _historyDraft!;
        _historyDraft = null;
        ForgetVerticalColumn();
        _scrollTop = 0;
        RaiseChange();
    }

    // ---- Keys ----

    bool IFocusOptions.CapturesViewportInput => IsShowingAutocomplete;

    private static bool EndsInBackslash(EditorText text) => text.BeforeCursor.EndsWith('\\');

    public virtual bool HandleKey(KeyEvent key)
    {
        var keys = Keybindings.Current;
        bool Is(string binding) => keys.Matches(key, binding);

        if (key.IsPaste) _jump = 0;
        if (_jump != 0)
        {
            var direction = _jump;
            _jump = 0;
            if (Is(TuiKeybindings.EditorJumpForward) || Is(TuiKeybindings.EditorJumpBackward)) return true;
            if (key.Text is { Length: > 0 } target && target[0] >= ' ') { JumpTo(target, direction); return true; }
        }
        if (key.IsPaste)
        {
            if (key.Text is { Length: > 0 } pasted) Paste(pasted);
            return true;
        }
        if (Is(TuiKeybindings.InputCopy)) return false; // For the application, to clear or exit
        if (Is(TuiKeybindings.EditorUndo)) { Undo(); return true; }

        if (_list is not null)
        {
            if (Is(TuiKeybindings.SelectCancel)) { CancelAutocomplete(); return true; }
            if (Is(TuiKeybindings.SelectUp) || Is(TuiKeybindings.SelectDown) || Is(TuiKeybindings.SelectPageUp) || Is(TuiKeybindings.SelectPageDown)) return _list.HandleKey(key);
            if (Is(TuiKeybindings.InputTab)) { ApplySelectedCompletion(); return true; }
            if (Is(TuiKeybindings.SelectConfirm))
            {
                // Enter runs a command that was chosen from the list of commands. Read this before the text changes.
                var runs = _prefix.StartsWith('/') && IsInSlashCommandName(CompletionView().Text.BeforeCursor);
                var applied = ApplySelectedCompletion(continues: runs);
                if (applied == Applied.Stale || applied == Applied.Yes && !runs) return true;
            }
        }
        if (Is(TuiKeybindings.InputTab)) CompleteWithTab();
        else if (Is(TuiKeybindings.EditorDeleteToLineEnd)) Kill(_text.Column < _text.CurrentLine.Length ? (_text.Line, _text.CurrentLine.Length) : NextPlace());
        else if (Is(TuiKeybindings.EditorDeleteToLineStart)) Kill(_text.Column > 0 ? (_text.Line, 0) : PreviousPlace());
        else if (Is(TuiKeybindings.EditorDeleteWordBackward)) Kill(PreviousWord());
        else if (Is(TuiKeybindings.EditorDeleteWordForward)) Kill(NextWord());
        else if (Is(TuiKeybindings.EditorDeleteCharBackward)) Delete(PreviousPlace());
        else if (Is(TuiKeybindings.EditorDeleteCharForward)) Delete(NextPlace());
        else if (Is(TuiKeybindings.EditorYank)) Yank();
        else if (Is(TuiKeybindings.EditorYankPop)) YankPop();
        else if (Is(TuiKeybindings.EditorHistoryPrevious)) { CancelAutocomplete(); BrowseHistory(1); }
        else if (Is(TuiKeybindings.EditorHistoryNext)) { CancelAutocomplete(); BrowseHistory(-1); }
        else if (Is(TuiKeybindings.EditorCursorLineStart)) MoveTo((_text.Line, 0));
        else if (Is(TuiKeybindings.EditorCursorLineEnd)) MoveTo((_text.Line, _text.CurrentLine.Length));
        else if (Is(TuiKeybindings.EditorCursorWordLeft)) MoveTo(PreviousWord());
        else if (Is(TuiKeybindings.EditorCursorWordRight)) MoveTo(NextWord());
        else if (Is(TuiKeybindings.InputNewLine) || !Is(TuiKeybindings.InputSubmit) && (key.Matches("alt+enter") || key.Matches("shift+enter")))
        {
            // With Enter and Shift+Enter exchanged, a backslash turns the new line into a submit.
            if (!DisableSubmit && key.Matches("enter") && keys.GetKeys(TuiKeybindings.InputSubmit).Contains("shift+enter") && EndsInBackslash(_text))
            {
                Delete(PreviousPlace());
                Submit();
            }
            else AddNewLine();
        }
        else if (Is(TuiKeybindings.InputSubmit))
        {
            if (DisableSubmit) return true;
            // For terminals that cannot send Shift+Enter
            if (EndsInBackslash(_text))
            {
                Delete(PreviousPlace());
                AddNewLine();
            }
            else Submit();
        }
        else if (Is(TuiKeybindings.EditorCursorUp)) MoveUp();
        else if (Is(TuiKeybindings.EditorCursorDown)) MoveDown();
        else if (Is(TuiKeybindings.EditorCursorRight)) MoveRight();
        else if (Is(TuiKeybindings.EditorCursorLeft)) MoveTo(PreviousPlace(), updateList: true);
        else if (Is(TuiKeybindings.EditorPageUp)) MovePage(-1);
        else if (Is(TuiKeybindings.EditorPageDown)) MovePage(1);
        else if (Is(TuiKeybindings.EditorJumpForward)) _jump = 1;
        else if (Is(TuiKeybindings.EditorJumpBackward)) _jump = -1;
        else if (key.Text is { Length: > 0 } text && text[0] >= ' ') Type(text);
        else return false;
        return true;
    }
}
