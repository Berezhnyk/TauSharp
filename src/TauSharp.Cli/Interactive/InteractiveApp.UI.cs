using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Extensibility;
using TauSharp.Tui;

namespace TauSharp.Cli.Interactive;

// Dialogs, and what extensions can show. Extensions call this from any thread.
sealed partial class InteractiveApp : IExtensionUI
{
    readonly Dictionary<string, string> _statuses = [];
    readonly Dictionary<(string Key, WidgetPlacement Place), IComponent> _widgets = [];
    readonly List<IFocusable> _open = [];
    int _overlays;

    // ---- Dialogs ----

    /// <summary>Shows what is on top: the last dialog, or the editor.</summary>
    void ShowTop()
    {
        _slot.Clear();
        IFocusable top = _open.Count > 0 ? _open[^1] : _editor;
        _slot.AddChild(top);
        if (_overlays == 0) _tui.SetFocus(top);
        _tui.RequestRender();
    }

    /// <summary>Shows a component in place of the editor until it calls its function. Dialogs stack.</summary>
    async Task<T?> ShowAsync<T>(Func<Action<T?>, IFocusable> create, CancellationToken ct = default, OverlayOptions? overlay = null, Action<OverlayHandle>? opened = null)
    {
        var result = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var c = create(v => result.TrySetResult(v));
        using var cancelled = ct.Register(() => result.TrySetCanceled(ct));
        if (overlay is not null)
        {
            var handle = _tui.ShowOverlay(c, overlay);
            if (!overlay.NonCapturing) _overlays++;
            opened?.Invoke(handle);
            try { return await result.Task; } finally { if (!overlay.NonCapturing) _overlays--; handle.Hide(); ShowTop(); (c as IDisposable)?.Dispose(); }
        }
        _open.Add(c); ShowTop();
        try { return await result.Task; }
        finally { _open.Remove(c); (c as IDisposable)?.Dispose(); ShowTop(); }
    }

    Task<Choice?> PickAsync(string title, IReadOnlyList<Choice> choices, string? selected = null, bool? search = null, Action<Choice>? preview = null, CancellationToken ct = default) => ShowAsync<Choice>(done => Dialogs.Pick(_look, title, choices, done, selected, search, preview), ct);
    Task<string?> AskAsync(string title, string? value = null, string? placeholder = null, bool secret = false, CancellationToken ct = default) => ShowAsync<string>(done => Dialogs.Text(_look, title, value, placeholder, secret, done), ct);

    // Runs a dialog for an extension. A timeout and a cancelled dialog give the default.
    async Task<T?> DialogAsync<T>(string title, DialogOptions? o, Func<string, CancellationToken, Task<T?>> show)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(o?.Cancel ?? default);
        if (o?.Timeout is { } t) { stop.CancelAfter(t); title += $" ({t.TotalSeconds:0}s)"; }
        try
        {
            return await await _ui.InvokeAsync(async () =>
            {
                SetProgram(ProgramState.Blocked);
                try { return await show(title, stop.Token); } finally { SetProgram(Session.IsStreaming ? ProgramState.Working : ProgramState.Idle); }
            });
        }
        catch (OperationCanceledException) { return default; }
    }

    async Task<string?> IExtensionUI.SelectAsync(string title, IReadOnlyList<string> options, DialogOptions? dialog) =>
        (await DialogAsync(title, dialog, (t, ct) => PickAsync(t, [.. options.Select(x => new Choice(x, x))], ct: ct)))?.Id;
    async Task<bool> IExtensionUI.ConfirmAsync(string title, string message, DialogOptions? dialog) =>
        (await DialogAsync(message.Length > 0 ? title + "\n" + message : title, dialog, (t, ct) => PickAsync(t, [new("yes", "Yes"), new("no", "No")], ct: ct)))?.Id == "yes";
    Task<string?> IExtensionUI.InputAsync(string title, string? placeholder, DialogOptions? dialog, bool secret) => DialogAsync(title, dialog, (t, ct) => AskAsync(t, null, placeholder, secret, ct));
    Task<string?> IExtensionUI.EditorAsync(string title, string? prefill, DialogOptions? dialog) =>
        DialogAsync(title, dialog, (t, ct) => ShowAsync<string>(done => Dialogs.Editor(_look, _tui, t, prefill, EditExternallyAsync, done), ct));
    async Task<T?> IExtensionUI.CustomAsync<T>(Func<ITheme, Action<T?>, IFocusable> factory, bool overlay) where T : default =>
        await await _ui.InvokeAsync(() => ShowAsync<T>(done => factory(_look.Theme, v => done(v)), overlay: overlay ? new() { Width = "80%", MaxHeight = "80%" } : null));

    // ---- Lasting parts ----

    void IExtensionUI.Notify(string message, NotifyLevel level) => _ui.Run(() => { if (level == NotifyLevel.Error) Error(message); else if (level == NotifyLevel.Warning) Warn(message); else Status(message); });
    void IExtensionUI.SetStatus(string key, string? text) => _ui.Run(() => { if (text is null) _statuses.Remove(key); else _statuses[key] = text; _tui.RequestRender(); });

    void IExtensionUI.SetWidget(string key, IReadOnlyList<string>? lines, WidgetPlacement placement) => SetWidget(key, placement, lines is null ? null : () => new Text(string.Join('\n', lines.Take(20)), 1, 0));
    void IExtensionUI.SetWidget(string key, Func<ITheme, IComponent> factory, WidgetPlacement placement) => SetWidget(key, placement, () => factory(_look.Theme));
    void SetWidget(string key, WidgetPlacement place, Func<IComponent>? create) => _ui.Run(() =>
    {
        foreach (var p in Enum.GetValues<WidgetPlacement>()) if (_widgets.Remove((key, p), out var old)) (old as IDisposable)?.Dispose();
        if (create is not null) _widgets[(key, place)] = create();
        ShowWidgets();
    });
    void ShowWidgets()
    {
        _above.Clear(); _below.Clear();
        foreach (var ((_, p), c) in _widgets.OrderBy(w => w.Key.Key, StringComparer.Ordinal)) (p == WidgetPlacement.AboveEditor ? _above : _below).AddChild(c);
        _tui.RequestRender();
    }
    void ClearWidgets()
    {
        foreach (var w in _widgets.Values) (w as IDisposable)?.Dispose();
        _widgets.Clear(); ShowWidgets();
        SetPart(_footerSlot, null, () => _footerSlot.AddChild(_footer));
    }
    void SetPart(Container slot, Func<ITheme, IComponent>? factory, Action standard)
    {
        foreach (var c in slot.Children.OfType<IDisposable>()) c.Dispose();
        slot.Clear();
        if (factory is null) standard(); else slot.AddChild(factory(_look.Theme));
        _tui.RequestRender();
    }
    void IExtensionUI.SetFooter(Func<ITheme, IComponent>? factory) => _ui.Run(() => SetPart(_footerSlot, factory, () => _footerSlot.AddChild(_footer)));
    void IExtensionUI.SetHeader(Func<ITheme, IComponent>? factory) => _ui.Run(() => SetPart(_header, factory, BuildHeader));
    void IExtensionUI.SetTitle(string title) => _ui.Run(() => _terminal.SetTitle(title));
    void IExtensionUI.SetWorkingMessage(string? message) => _ui.Run(() => { _workingMessage = message; _loader?.SetMessage(message ?? "Working..."); });

    string IExtensionUI.EditorText
    {
        get => _ui.CheckAccess() ? _editor.GetExpandedText() : _ui.InvokeAsync(_editor.GetExpandedText).GetAwaiter().GetResult();
        set => _ui.Run(() => _editor.SetText(value));
    }
    public bool OpenUrl(string url) => Browser.Open(url);
    ITheme IExtensionUI.Theme => _look.Theme;
    void IExtensionUI.RequestRender() => _tui.RequestRender();
}

/// <summary>Shows a login in the application.</summary>
sealed class AppLogin(Func<LoginPrompt, CancellationToken, Task<string?>> ask, Action<string> show, Action<string> status) : ILoginInteraction
{
    public async Task<string> PromptAsync(LoginPrompt prompt, CancellationToken ct) => await ask(prompt, ct) ?? throw new OperationCanceledException();
    public void ShowUrl(string url, string? instructions)
    {
        show((instructions ?? "Open this page to sign in:") + "\n" + Link(url));
        Browser.Open(url);
    }
    public void ShowDeviceCode(string code, string uri, string? complete)
    {
        show($"Open {Link(uri)} and enter the code {code}");
        Browser.Open(complete ?? uri);
    }
    public void Progress(string message) => status(message);
    static string Link(string url) => TerminalCapabilities.Current.Hyperlinks ? TerminalCapabilities.Hyperlink(url, url) : url;
}
