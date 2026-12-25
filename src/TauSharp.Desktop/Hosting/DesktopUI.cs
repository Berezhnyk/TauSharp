using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TauSharp.Extensibility;
using TauSharp.Tui;

namespace TauSharp.Desktop.Hosting;

public enum DialogKind { Select, Confirm, Input, Editor }

public sealed record DialogChoice(string Label, string Value, bool IsPrimary, IRelayCommand Pick);

/// <summary>A question that waits for the user. It is answered once: by a choice, by text, or by null when dismissed.</summary>
public sealed partial class DialogViewModel : ObservableObject
{
    private readonly TaskCompletionSource<string?> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public DialogViewModel(DialogKind kind, string title, string? message = null, IReadOnlyList<(string Label, string Value)>? choices = null, string? text = null, string? placeholder = null, bool secret = false)
    {
        (Kind, Title, Message, Text, Placeholder, IsSecret) = (kind, title, message, text ?? "", placeholder, secret);
        Choices = [.. (choices ?? []).Select((c, i) => new DialogChoice(c.Label, c.Value, i == 0 && kind == DialogKind.Confirm, new RelayCommand(() => Answer(c.Value))))];
    }

    public DialogKind Kind { get; }
    public string Title { get; }
    public string? Message { get; }
    public string? Placeholder { get; }
    public bool IsSecret { get; }
    public char PasswordChar => IsSecret ? '•' : '\0';
    public IReadOnlyList<DialogChoice> Choices { get; }
    public bool IsText => Kind is DialogKind.Input or DialogKind.Editor;
    public bool IsList => Kind == DialogKind.Select;
    public bool IsConfirm => Kind == DialogKind.Confirm;
    public bool IsMultiline => Kind == DialogKind.Editor;
    [ObservableProperty] public partial string Text { get; set; }
    public Task<string?> Result => _answer.Task;

    public void Answer(string? value) => _answer.TrySetResult(value);
    [RelayCommand] private void Submit() => Answer(Text);
    [RelayCommand] private void Dismiss() => Answer(null);
}

public sealed record WidgetLine(string Key, string Text);

/// <summary>
/// The app's side of <see cref="IExtensionUI"/> for one conversation. Dialogs appear above the message box and wait there, so other
/// conversations stay usable. Terminal components cannot run here: text widgets are shown, and custom components return their default.
/// </summary>
public sealed partial class DesktopUI : ObservableObject, IExtensionUI
{
    public ObservableCollection<DialogViewModel> Dialogs { get; } = [];
    public ObservableCollection<WidgetLine> Statuses { get; } = [];
    public ObservableCollection<WidgetLine> Widgets { get; } = [];
    [ObservableProperty] public partial string? WorkingMessage { get; set; }
    /// <summary>What the agent may do with the screen, mouse and keyboard. Null when nothing.</summary>
    [ObservableProperty] public partial string? ComputerAccess { get; set; }
    private volatile string _editorText = "";

    public event Action<NotifyLevel, string>? Notified;
    public event Action<string>? EditorTextSet;
    public event Action<string>? UrlRequested;

    public async Task<string?> AskAsync(DialogViewModel dialog, DialogOptions? options = null)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(options?.Cancel ?? default);
        if (options?.Timeout is { } timeout) cancel.CancelAfter(timeout);
        using var _ = cancel.Token.Register(() => dialog.Answer(null));
        Dispatcher.UIThread.Post(() => Dialogs.Add(dialog));
        try { return await dialog.Result.ConfigureAwait(false); }
        finally { Dispatcher.UIThread.Post(() => Dialogs.Remove(dialog)); }
    }

    public Task<string?> SelectAsync(string title, IReadOnlyList<string> options, DialogOptions? dialog = null) =>
        AskAsync(new(DialogKind.Select, title, choices: [.. options.Select(o => (o, o))]), dialog);
    public async Task<bool> ConfirmAsync(string title, string message, DialogOptions? dialog = null) =>
        await AskAsync(new(DialogKind.Confirm, title, message, [("Yes", "yes"), ("No", "no")]), dialog) == "yes";
    public Task<string?> InputAsync(string title, string? placeholder = null, DialogOptions? dialog = null, bool secret = false) =>
        AskAsync(new(DialogKind.Input, title, placeholder: placeholder, secret: secret), dialog);
    public Task<string?> EditorAsync(string title, string? prefill = null, DialogOptions? dialog = null) =>
        AskAsync(new(DialogKind.Editor, title, text: prefill), dialog);

    public void Notify(string message, NotifyLevel level = NotifyLevel.Info) => Dispatcher.UIThread.Post(() => Notified?.Invoke(level, message));
    public void SetStatus(string key, string? text)
    {
        // Access to the computer stands out from other status texts.
        if (key == "computer-use") Dispatcher.UIThread.Post(() => ComputerAccess = string.IsNullOrWhiteSpace(text) ? null : text);
        else Set(Statuses, key, text);
    }
    public void SetWidget(string key, IReadOnlyList<string>? lines, WidgetPlacement placement = WidgetPlacement.AboveEditor) => Set(Widgets, key, lines is null ? null : string.Join('\n', lines));
    public void SetWidget(string key, Func<ITheme, IComponent> factory, WidgetPlacement placement = WidgetPlacement.AboveEditor)
    {
        string? text;
        try { text = string.Join('\n', factory(Theme).Render(80)); }
        catch (Exception e) { text = $"This widget could not be shown: {e.Message}"; }
        Set(Widgets, key, text);
    }

    private static void Set(ObservableCollection<WidgetLine> list, string key, string? text) => Dispatcher.UIThread.Post(() =>
    {
        var clean = text is null ? null : AnsiPattern().Replace(text, "");
        var i = list.ToList().FindIndex(w => w.Key == key);
        if (string.IsNullOrWhiteSpace(clean)) { if (i >= 0) list.RemoveAt(i); }
        else if (i >= 0) list[i] = new(key, clean);
        else list.Add(new(key, clean));
    });

    [System.Text.RegularExpressions.GeneratedRegex(@"\x1b(\[[0-?]*[ -/]*[@-~]|\][^\x07\x1b]*(\x07|\x1b\\)|_[^\x07\x1b]*(\x07|\x1b\\))")]
    internal static partial System.Text.RegularExpressions.Regex AnsiPattern();

    public void SetTitle(string title) { }
    public void SetWorkingMessage(string? message) => Dispatcher.UIThread.Post(() => WorkingMessage = message);
    public string EditorText
    {
        get => _editorText;
        set { _editorText = value; Dispatcher.UIThread.Post(() => EditorTextSet?.Invoke(value)); }
    }
    /// <summary>Called by the message box, so that extensions can read what is typed.</summary>
    public void TrackEditor(string text) => _editorText = text;

    public bool OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return false;
        Dispatcher.UIThread.Post(() => UrlRequested?.Invoke(uri.AbsoluteUri));
        return true;
    }

    public ITheme Theme { get; } = new PlainTheme();
    public Task<T?> CustomAsync<T>(Func<ITheme, Action<T?>, IFocusable> factory, bool overlay = false)
    {
        Notify("An extension tried to open a view that only works in the terminal.", NotifyLevel.Warning);
        return Task.FromResult<T?>(default);
    }
    public void SetFooter(Func<ITheme, IComponent>? factory) { }
    public void SetHeader(Func<ITheme, IComponent>? factory) { }
    public void RequestRender() { }

    private sealed class PlainTheme : ITheme
    {
        public string Name => "desktop";
        public bool IsDark => false;
        public string Fg(string color, string text) => text;
        public string Bg(string color, string text) => text;
        public string Bold(string text) => text;
        public string Italic(string text) => text;
    }
}
