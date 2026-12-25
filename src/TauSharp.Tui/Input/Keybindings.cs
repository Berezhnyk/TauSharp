namespace TauSharp.Tui;

/// <param name="DefaultKeys">Key ids such as <c>ctrl+shift+p</c>. Empty when the action has no key by default.</param>
public sealed record KeybindingDefinition(IReadOnlyList<string> DefaultKeys, string? Description = null);

/// <summary>A key that the user gave to several actions.</summary>
public sealed record KeybindingConflict(string Key, IReadOnlyList<string> Keybindings);

/// <summary>Ids and default keys of the actions that this library's components know.</summary>
public static class TuiKeybindings
{
    public const string EditorCursorUp = "tui.editor.cursorUp";
    public const string EditorCursorDown = "tui.editor.cursorDown";
    public const string EditorHistoryPrevious = "tui.editor.historyPrevious";
    public const string EditorHistoryNext = "tui.editor.historyNext";
    public const string EditorCursorLeft = "tui.editor.cursorLeft";
    public const string EditorCursorRight = "tui.editor.cursorRight";
    public const string EditorCursorWordLeft = "tui.editor.cursorWordLeft";
    public const string EditorCursorWordRight = "tui.editor.cursorWordRight";
    public const string EditorCursorLineStart = "tui.editor.cursorLineStart";
    public const string EditorCursorLineEnd = "tui.editor.cursorLineEnd";
    public const string EditorJumpForward = "tui.editor.jumpForward";
    public const string EditorJumpBackward = "tui.editor.jumpBackward";
    public const string EditorPageUp = "tui.editor.pageUp";
    public const string EditorPageDown = "tui.editor.pageDown";
    public const string EditorDeleteCharBackward = "tui.editor.deleteCharBackward";
    public const string EditorDeleteCharForward = "tui.editor.deleteCharForward";
    public const string EditorDeleteWordBackward = "tui.editor.deleteWordBackward";
    public const string EditorDeleteWordForward = "tui.editor.deleteWordForward";
    public const string EditorDeleteToLineStart = "tui.editor.deleteToLineStart";
    public const string EditorDeleteToLineEnd = "tui.editor.deleteToLineEnd";
    public const string EditorYank = "tui.editor.yank";
    public const string EditorYankPop = "tui.editor.yankPop";
    public const string EditorUndo = "tui.editor.undo";
    public const string InputNewLine = "tui.input.newLine";
    public const string InputSubmit = "tui.input.submit";
    public const string InputTab = "tui.input.tab";
    public const string InputCopy = "tui.input.copy";
    public const string SelectUp = "tui.select.up";
    public const string SelectDown = "tui.select.down";
    public const string SelectPageUp = "tui.select.pageUp";
    public const string SelectPageDown = "tui.select.pageDown";
    public const string SelectConfirm = "tui.select.confirm";
    public const string SelectCancel = "tui.select.cancel";
    public const string AltScreenPageUp = "tui.altScreen.pageUp";
    public const string AltScreenPageDown = "tui.altScreen.pageDown";
    public const string AltScreenHalfPageUp = "tui.altScreen.halfPageUp";
    public const string AltScreenHalfPageDown = "tui.altScreen.halfPageDown";
    public const string AltScreenLineUp = "tui.altScreen.lineUp";
    public const string AltScreenLineDown = "tui.altScreen.lineDown";
    public const string AltScreenPreviousPrompt = "tui.altScreen.previousPrompt";
    public const string AltScreenNextPrompt = "tui.altScreen.nextPrompt";
    public const string AltScreenSearch = "tui.altScreen.search";
    public const string AltScreenSearchNext = "tui.altScreen.searchNext";
    public const string AltScreenSearchPrevious = "tui.altScreen.searchPrevious";
    public const string AltScreenSearchClose = "tui.altScreen.searchClose";
    public const string AltScreenTop = "tui.altScreen.top";
    public const string AltScreenBottom = "tui.altScreen.bottom";

    /// <summary>The definitions, to be extended with the application's own.</summary>
    public static IReadOnlyDictionary<string, KeybindingDefinition> Definitions { get; } = new Dictionary<string, KeybindingDefinition>
    {
        [EditorCursorUp] = new(["up"], "Move cursor up"),
        [EditorCursorDown] = new(["down"], "Move cursor down"),
        [EditorHistoryPrevious] = new([], "Select previous prompt history entry"),
        [EditorHistoryNext] = new([], "Select next prompt history entry"),
        [EditorCursorLeft] = new(["left", "ctrl+b"], "Move cursor left"),
        [EditorCursorRight] = new(["right", "ctrl+f"], "Move cursor right"),
        [EditorCursorWordLeft] = new(["alt+left", "ctrl+left", "alt+b"], "Move cursor word left"),
        [EditorCursorWordRight] = new(["alt+right", "ctrl+right", "alt+f"], "Move cursor word right"),
        [EditorCursorLineStart] = new(["home", "ctrl+a"], "Move to line start"),
        [EditorCursorLineEnd] = new(["end", "ctrl+e"], "Move to line end"),
        [EditorJumpForward] = new(["ctrl+]"], "Jump forward to character"),
        [EditorJumpBackward] = new(["ctrl+alt+]"], "Jump backward to character"),
        [EditorPageUp] = new(["pageUp", "ctrl+pageUp"], "Page up"),
        [EditorPageDown] = new(["pageDown", "ctrl+pageDown"], "Page down"),
        [EditorDeleteCharBackward] = new(["backspace", "shift+backspace"], "Delete character backward"),
        [EditorDeleteCharForward] = new(["delete", "shift+delete", "ctrl+d"], "Delete character forward"),
        [EditorDeleteWordBackward] = new(["ctrl+w", "alt+backspace"], "Delete word backward"),
        [EditorDeleteWordForward] = new(["alt+d", "alt+delete"], "Delete word forward"),
        [EditorDeleteToLineStart] = new(["ctrl+u"], "Delete to line start"),
        [EditorDeleteToLineEnd] = new(["ctrl+k"], "Delete to line end"),
        [EditorYank] = new(["ctrl+y"], "Yank"),
        [EditorYankPop] = new(["alt+y"], "Yank pop"),
        [EditorUndo] = new(["ctrl+-"], "Undo"),
        [InputNewLine] = new(["shift+enter", "ctrl+j"], "Insert newline"),
        [InputSubmit] = new(["enter"], "Submit input"),
        [InputTab] = new(["tab"], "Tab / autocomplete"),
        [InputCopy] = new(["ctrl+c"], "Copy selection"),
        [SelectUp] = new(["up"], "Move selection up"),
        [SelectDown] = new(["down"], "Move selection down"),
        [SelectPageUp] = new(["pageUp"], "Selection page up"),
        [SelectPageDown] = new(["pageDown"], "Selection page down"),
        [SelectConfirm] = new(["enter"], "Confirm selection"),
        [SelectCancel] = new(["escape", "ctrl+c"], "Cancel selection"),
        [AltScreenPageUp] = new(["pageUp"], "Scroll viewport up one page"),
        [AltScreenPageDown] = new(["pageDown"], "Scroll viewport down one page"),
        [AltScreenHalfPageUp] = new([], "Scroll viewport up half a page"),
        [AltScreenHalfPageDown] = new([], "Scroll viewport down half a page"),
        [AltScreenLineUp] = new([], "Scroll viewport up one line"),
        [AltScreenLineDown] = new([], "Scroll viewport down one line"),
        [AltScreenPreviousPrompt] = new(["ctrl+shift+up", "ctrl+up"], "Jump to previous semantic prompt"),
        [AltScreenNextPrompt] = new(["ctrl+shift+down", "ctrl+down"], "Jump to next semantic prompt"),
        [AltScreenSearch] = new(["ctrl+shift+f"], "Search the primary scroll view"),
        [AltScreenSearchNext] = new(["enter", "ctrl+g"], "Select the next search match"),
        [AltScreenSearchPrevious] = new(["shift+enter", "ctrl+shift+g"], "Select the previous search match"),
        [AltScreenSearchClose] = new(["escape"], "Close transcript search"),
        [AltScreenTop] = new(["ctrl+home"], "Scroll viewport to top"),
        [AltScreenBottom] = new(["ctrl+end"], "Scroll viewport to bottom"),
    };
}

/// <summary>Maps keys to actions: the defaults of the definitions, replaced action by action by what the user configured.</summary>
public sealed class Keybindings
{
    private readonly Dictionary<string, KeybindingDefinition> _definitions;
    private Dictionary<string, IReadOnlyList<string>> _user = [];
    private Dictionary<string, (IReadOnlyList<string> Keys, string[] Normalized)> _keys = [];

    /// <summary>The bindings used by all components. The application replaces them at startup.</summary>
    public static Keybindings Current { get; set; } = new(TuiKeybindings.Definitions);

    public Keybindings(IEnumerable<KeyValuePair<string, KeybindingDefinition>> definitions, IReadOnlyDictionary<string, IReadOnlyList<string>>? userBindings = null)
    {
        _definitions = new(definitions);
        SetUserBindings(userBindings ?? new Dictionary<string, IReadOnlyList<string>>());
    }

    public IReadOnlyDictionary<string, KeybindingDefinition> Definitions => _definitions;
    public IReadOnlyDictionary<string, IReadOnlyList<string>> UserBindings => _user;
    public IReadOnlyList<KeybindingConflict> Conflicts { get; private set; } = [];

    /// <summary>Adds an action, for example of an extension.</summary>
    public void Define(string keybinding, KeybindingDefinition definition)
    {
        _definitions[keybinding] = definition;
        SetUserBindings(_user);
    }

    /// <summary>Replaces the user's keys. An empty list switches an action's keys off.</summary>
    public void SetUserBindings(IReadOnlyDictionary<string, IReadOnlyList<string>> userBindings)
    {
        _user = new(userBindings);
        var keys = new Dictionary<string, (IReadOnlyList<string>, string[])>();
        foreach (var (id, definition) in _definitions)
        {
            var list = _user.GetValueOrDefault(id, definition.DefaultKeys).DistinctBy(global::TauSharp.Tui.Keys.Normalize).ToArray();
            keys[id] = (list, [.. list.Select(global::TauSharp.Tui.Keys.Normalize)]);
        }
        _keys = keys;
        Conflicts = [.. _user.Where(binding => _definitions.ContainsKey(binding.Key))
            .SelectMany(binding => _keys[binding.Key].Normalized.Select(key => (Key: key, Id: binding.Key)))
            .GroupBy(claim => claim.Key, claim => claim.Id)
            .Where(group => group.Count() > 1)
            .Select(group => new KeybindingConflict(group.Key, [.. group]))];
    }

    public bool Matches(KeyEvent key, string keybinding)
    {
        if (!_keys.TryGetValue(keybinding, out var keys)) return false;
        foreach (var candidate in keys.Normalized)
            if (global::TauSharp.Tui.Keys.MatchesNormalized(key, candidate)) return true;
        return false;
    }

    /// <summary>The keys of an action, for display.</summary>
    public IReadOnlyList<string> GetKeys(string keybinding) => _keys.TryGetValue(keybinding, out var keys) ? keys.Keys : [];

    /// <summary>The index after a page key in a list, or null when the key is not one.</summary>
    internal int? SelectPageIndex(KeyEvent key, int selected, int count, int pageSize)
    {
        var direction = Matches(key, TuiKeybindings.SelectPageUp) ? -1 : Matches(key, TuiKeybindings.SelectPageDown) ? 1 : 0;
        return direction == 0 ? null : Math.Max(0, Math.Min(count - 1, selected + direction * pageSize));
    }
}
