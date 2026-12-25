using System.Collections.Concurrent;
using TauSharp.Extensibility;
using TauSharp.Projects;
using TauSharp.Tui;

namespace TauSharp.Extensions.Projects;

/// <summary>
/// The user interface of a thread's session. Dialogs from tools inside the thread, such as a permission
/// prompt, become questions on the thread and wait until the person answers with <c>/thread answer</c>.
/// </summary>
internal sealed class ThreadUI(ITheme theme, Action<AgentEvent> onEvent) : IExtensionUI
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string?>> _open = new();

    public void Answer(string id, string? answer) { if (_open.TryRemove(id, out var w)) w.TrySetResult(answer); }
    public void DismissAll() { foreach (var id in _open.Keys) Answer(id, null); }

    private async Task<string?> AskAsync(string method, string title, IReadOnlyList<string> options, DialogOptions? dialog)
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _open[id] = answer;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(dialog?.Cancel ?? default);
        if (dialog?.Timeout is { } timeout) cancel.CancelAfter(timeout);
        using var _ = cancel.Token.Register(() => Answer(id, null));
        onEvent(new AgentEvent.Asked(id, method, title, options, dialog?.Timeout));
        return await answer.Task;
    }

    public Task<string?> SelectAsync(string title, IReadOnlyList<string> options, DialogOptions? dialog = null) => AskAsync("select", title, options, dialog);
    public async Task<bool> ConfirmAsync(string title, string message, DialogOptions? dialog = null) => await AskAsync("confirm", $"{title}\n{message}", ["yes", "no"], dialog) == "yes";
    public Task<string?> InputAsync(string title, string? placeholder = null, DialogOptions? dialog = null, bool secret = false) =>
        // An answer typed as a command stays visible in the terminal, so a secret can't be entered this way.
        secret ? Task.FromResult<string?>(null) : AskAsync("input", title, [], dialog);
    public Task<string?> EditorAsync(string title, string? prefill = null, DialogOptions? dialog = null) => AskAsync("editor", prefill is null ? title : $"{title}\n{prefill}", [], dialog);

    public ITheme Theme => theme;
    public string EditorText { get; set; } = "";
    public bool OpenUrl(string url) => false;
    public Task<T?> CustomAsync<T>(Func<ITheme, Action<T?>, IFocusable> factory, bool overlay = false) => Task.FromResult<T?>(default);
    public void Notify(string message, NotifyLevel level = NotifyLevel.Info) { }
    public void SetStatus(string key, string? text) { }
    public void SetWidget(string key, IReadOnlyList<string>? lines, WidgetPlacement placement = WidgetPlacement.AboveEditor) { }
    public void SetWidget(string key, Func<ITheme, IComponent> factory, WidgetPlacement placement = WidgetPlacement.AboveEditor) { }
    public void SetTitle(string title) { }
    public void SetWorkingMessage(string? message) { }
    public void SetFooter(Func<ITheme, IComponent>? factory) { }
    public void SetHeader(Func<ITheme, IComponent>? factory) { }
    public void RequestRender() { }
}

/// <summary>Wrapped plain text. Control characters are dropped, because thread output is not trusted to style the terminal.</summary>
internal sealed class TextBlock(string text, Func<string, string>? style = null) : IComponent
{
    public IReadOnlyList<string> Render(int width)
    {
        var lines = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = new System.Text.StringBuilder();
            var used = 0;
            foreach (var rune in raw.EnumerateRunes())
            {
                if (System.Text.Rune.IsControl(rune)) { if (rune.Value != '\t') continue; }
                var cell = rune.Value == '\t' ? "  " : rune.ToString();
                var size = rune.Value == '\t' ? 2 : Cells(rune);
                if (used + size > Math.Max(1, width) && used > 0) { lines.Add(line.ToString()); line.Clear(); used = 0; }
                line.Append(cell);
                used += size;
            }
            lines.Add(line.ToString());
        }
        return style is null ? lines : [.. lines.Select(style)];
    }

    private static int Cells(System.Text.Rune r) => System.Text.Rune.GetUnicodeCategory(r) switch
    {
        System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.EnclosingMark or System.Globalization.UnicodeCategory.Format => 0,
        _ => r.Value is >= 0x1100 and <= 0x115F or >= 0x2E80 and <= 0xA4CF or >= 0xAC00 and <= 0xD7A3 or >= 0xF900 and <= 0xFAFF
            or >= 0xFE30 and <= 0xFE6F or >= 0xFF00 and <= 0xFF60 or >= 0xFFE0 and <= 0xFFE6 or >= 0x1F300 and <= 0x1FAFF or >= 0x20000 and <= 0x3FFFD ? 2 : 1,
    };
}
