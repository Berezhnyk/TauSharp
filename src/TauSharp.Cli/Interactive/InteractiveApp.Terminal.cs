using TauSharp.CodingAgent;
using TauSharp.Extensibility;
using TauSharp.Tui;

namespace TauSharp.Cli.Interactive;

// Deeper changes that extensions can make to the application.
sealed partial class InteractiveApp : ITerminalUI
{
    readonly List<Func<KeyEvent, bool>> _keyHandlers = [];
    readonly List<Func<IAutocompleteProvider, IAutocompleteProvider>> _autocomplete = [];
    Func<PromptEditorContext, PromptEditor>? _editorFactory;
    LoaderIndicator? _indicator;
    bool _workingVisible = true;

    /// <summary>Takes back what the extensions of the previous session changed.</summary>
    void ResetTerminalUI()
    {
        _keyHandlers.Clear(); _autocomplete.Clear();
        (_indicator, _workingVisible, _look.ThinkingLabel) = (null, true, new Look().ThinkingLabel);
        if (_editorFactory is null) return;
        _editorFactory = null; BuildEditor(_editor.GetExpandedText()); ShowTop();
    }

    public ITerminalUI Terminal => this;
    TuiBase ITerminalUI.Tui => _tui;

    IDisposable ITerminalUI.OnKey(Func<KeyEvent, bool> handler)
    {
        bool Safe(KeyEvent k) { try { return handler(k); } catch (Exception e) { _keyHandlers.Remove(Safe); Error("An extension's key handler failed: " + e.Message); return false; } }
        _ui.Run(() => _keyHandlers.Add(Safe));
        return new Removal(() => _ui.Run(() => _keyHandlers.Remove(Safe)));
    }
    sealed class Removal(Action remove) : IDisposable { public void Dispose() => remove(); }

    async Task<T?> ITerminalUI.OverlayAsync<T>(Func<ITheme, Action<T?>, IFocusable> factory, OverlayOptions options, Action<OverlayHandle>? opened) where T : default =>
        await await _ui.InvokeAsync(() => ShowAsync<T>(done => factory(_look.Theme, v => done(v)), overlay: options, opened: opened));

    void ITerminalUI.AddAutocompleteProvider(Func<IAutocompleteProvider, IAutocompleteProvider> wrap) => _ui.Run(() => { _autocomplete.Add(wrap); RefreshCommands(); });

    Func<PromptEditorContext, PromptEditor>? ITerminalUI.EditorFactory
    {
        get => _editorFactory;
        set => _ui.Run(() => { _editorFactory = value; BuildEditor(_editor.GetExpandedText()); RefreshCommands(); UpdateBorder(); ShowTop(); });
    }
    void ITerminalUI.PasteToEditor(string text) => _ui.Run(() => { _editor.HandleKey(new KeyEvent("", text, true)); _tui.RequestRender(); });
    void ITerminalUI.SetWorkingIndicator(LoaderIndicator? indicator) => _ui.Run(() => { _indicator = indicator; _loader?.SetIndicator(indicator); });
    void ITerminalUI.SetWorkingVisible(bool visible) => _ui.Run(() =>
    {
        _workingVisible = visible;
        if (_loader is null) return;
        _status.Clear(); if (visible) _status.AddChild(_loader);
        _tui.RequestRender();
    });
    void ITerminalUI.SetHiddenThinkingLabel(string? label) => _ui.Run(() => { _look.ThinkingLabel = label ?? new Look().ThinkingLabel; Everything(); });

    IReadOnlyList<string> ITerminalUI.Themes => [.. Session.Resources.Themes.Select(t => t.Name)];
    bool ITerminalUI.SetTheme(string name)
    {
        if (name != "system" && Session.Resources.Themes.All(t => t.Name != name)) return false;
        _ui.Run(() => SetTheme(name));
        return true;
    }
    bool ITerminalUI.ToolsExpanded { get => _look.Expanded; set => _ui.Run(() => { _look.Expanded = value; Everything(); }); }
}
