using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TauSharp.CodingAgent;
using TauSharp.Desktop.ViewModels;

namespace TauSharp.Desktop.Views;

public sealed partial class MainWindow : Window
{
    private bool _closing, _quitting, _started;

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    protected override void OnResized(WindowResizedEventArgs e)
    {
        base.OnResized(e);
        if (DataContext is MainViewModel main) main.FitTo(ClientSize.Width);
    }

    // ---- Keyboard ----

    private IInputElement? _beforeLayer;
    /// <summary>The search list or a confirmation lies over the window and has the keyboard.</summary>
    public bool HasLayer => ConfirmLayer.IsVisible || DataContext is MainViewModel { IsPalette: true } or MainViewModel { Viewer: not null };
    /// <summary>What had the keyboard is gone, so key presses would reach nothing.</summary>
    public bool HasLostFocus => FocusManager?.GetFocusedElement() is not Visual { IsEffectivelyVisible: true } v || v == this;

    /// <summary>Gives the keyboard back when something closes, unless what the user chose there has taken it.</summary>
    private void RestoreFocus() => Dispatcher.UIThread.Post(() =>
    {
        if (HasLayer || !HasLostFocus) return;
        if (_beforeLayer is Visual { IsEffectivelyVisible: true } && _beforeLayer is not TextBox { Name: "Input" }) _beforeLayer.Focus();
        else if (Main.IsSettings) this.GetVisualDescendants().OfType<SettingsView>().First().FocusSection();
        else this.GetVisualDescendants().OfType<SessionView>().FirstOrDefault(v => v.IsEffectivelyVisible)?.FocusBottom();
        _beforeLayer = null;
    }, DispatcherPriority.Background);

    // ---- Full screen ----

    private WindowState _beforeFullScreen = WindowState.Normal;
    private readonly List<Visual> _titleBars = [];

    private void ToggleFullScreen()
    {
        if (WindowState == WindowState.FullScreen) { WindowState = _beforeFullScreen; return; }
        _beforeFullScreen = WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
        WindowState = WindowState.FullScreen;
    }
    private void OnExitFullScreen(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => ToggleFullScreen();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != WindowStateProperty || ExitFullScreen is null) return;
        var full = change.GetNewValue<WindowState>() == WindowState.FullScreen;
        ExitFullScreen.IsVisible = full;
        // Dragging a full screen window by its title bar would shrink it but leave it in the full screen state, without its buttons.
        if (full && _titleBars.Count == 0) _titleBars.AddRange(this.GetVisualDescendants().Where(v => WindowDecorationProperties.GetElementRole(v) == WindowDecorationsElementRole.TitleBar));
        foreach (var bar in _titleBars) WindowDecorationProperties.SetElementRole(bar, full ? WindowDecorationsElementRole.User : WindowDecorationsElementRole.TitleBar);
        if (!full) _titleBars.Clear();
    }

    private MainViewModel Main => (MainViewModel)DataContext!;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is not MainViewModel main) return;
        (Width, Height) = (Math.Max(MinWidth, main.State.Width), Math.Max(MinHeight, main.State.Height));
        if (main.State.Maximized) WindowState = WindowState.Maximized;
        main.PickFolderRequested += async () => await PickFolderAsync();
        main.PickProjectFolder ??= PickProjectFolderAsync;
        main.UrlRequested += async url => { if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") await Launcher.LaunchUriAsync(uri); };
        main.Settings.Updates.RestartRequested += Close;
        main.QuitRequested += Quit;
        main.Confirm = ConfirmAsync;
        // A test has set its own way to save already.
        main.PickExportFile ??= PickExportFileAsync;
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsPalette) && main.IsPalette) _beforeLayer = FocusManager?.GetFocusedElement();
            else if (e.PropertyName == nameof(MainViewModel.Viewer) && main.Viewer is not null) _beforeLayer = FocusManager?.GetFocusedElement();
            else if (e.PropertyName is nameof(MainViewModel.Viewer) or nameof(MainViewModel.IsPalette) or nameof(MainViewModel.IsSettings)) RestoreFocus();
        };
        main.AttentionRequested += (_, _) => { if (!IsActive) Attention.Request(this); };
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        // The window opens again each time it comes back from the tray.
        if (_started) return;
        _started = true;
        await Main.StartAsync();
    }

    // ---- Tray ----

    /// <summary>The window is hidden and the app goes on without it.</summary>
    public bool InTray { get; private set; }
    public event Action? InTrayChanged;

    private void HideInTray()
    {
        // A video would play on.
        Main.CloseViewerCommand.Execute(null);
        SaveSize();
        // It comes back where it was.
        WindowStartupLocation = WindowStartupLocation.Manual;
        Hide();
        InTray = true;
        InTrayChanged?.Invoke();
    }

    /// <summary>Brings the window back from the tray or from behind others, and opens a folder in it.</summary>
    public async void Reveal(string? folder = null)
    {
        if (_closing) return;
        if (InTray)
        {
            InTray = false;
            Show();
            InTrayChanged?.Invoke();
        }
        if (WindowState == WindowState.Minimized) WindowState = Main.State.Maximized ? WindowState.Maximized : WindowState.Normal;
        Activate();
        if (folder is not null) await Main.NewSessionAsync(folder);
    }

    /// <summary>Ends the app, also when closing the window would only hide it.</summary>
    public void Quit() { _quitting = true; Close(); }

    private void SaveSize()
    {
        Main.State.Maximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal) (Main.State.Width, Main.State.Height) = (Width, Height);
        Main.State.Save();
    }

    private async Task PickFolderAsync()
    {
        var picked = await StorageProvider.OpenFolderPickerAsync(new() { Title = "Open a folder" });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path) await Main.NewSessionAsync(path);
    }

    private async Task<string?> PickProjectFolderAsync()
    {
        var picked = await StorageProvider.OpenFolderPickerAsync(new() { Title = "Choose the project's working folder", SuggestedStartLocation = Main.NewProjectFolder.Length > 0 && Directory.Exists(Main.NewProjectFolder) ? await StorageProvider.TryGetFolderFromPathAsync(Main.NewProjectFolder) : null });
        return picked.FirstOrDefault()?.TryGetLocalPath();
    }

    private static FilePickerFileType FileType(ExportFormat format) => format switch
    {
        ExportFormat.Markdown => new("Markdown") { Patterns = ["*.md"], MimeTypes = ["text/markdown"], AppleUniformTypeIdentifiers = ["net.daringfireball.markdown"] },
        ExportFormat.SessionFile => new("TauSharp session") { Patterns = ["*.jsonl"], MimeTypes = ["application/jsonl"], AppleUniformTypeIdentifiers = ["public.json"] },
        _ => new("Web page") { Patterns = ["*.html"], MimeTypes = ["text/html"], AppleUniformTypeIdentifiers = ["public.html"] },
    };

    private async Task<ExportTarget?> PickExportFileAsync(string name)
    {
        var types = Enum.GetValues<ExportFormat>().ToDictionary(f => f, FileType);
        var picked = await StorageProvider.SaveFilePickerWithResultAsync(new()
        {
            Title = "Export the whole conversation", SuggestedFileName = name + ".html", DefaultExtension = "html", FileTypeChoices = [.. types.Values], SuggestedFileType = types[ExportFormat.WebPage],
        });
        if (picked.File is not { } file) return null;
        // Not every system changes the extension with the type. What the name says is what the file must hold.
        var format = SessionExport.FormatOf(file.Name) ?? types.FirstOrDefault(t => t.Value == picked.SelectedFileType).Key;
        return new(file.Name, file.TryGetLocalPath(), format, file.OpenWriteAsync);
    }

    private async void OnOpenExported(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Main.Exported?.Path is not { } path) return;
        if (await StorageProvider.TryGetFileFromPathAsync(path) is { } file && await Launcher.LaunchFileAsync(file)) Main.Exported = null;
        else Main.Problem = "No program opens this file. Use “Show in folder” instead.";
    }

    private async void OnShowExported(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (Path.GetDirectoryName(Main.Exported?.Path) is { } dir && await StorageProvider.TryGetFolderFromPathAsync(dir) is { } folder && await Launcher.LaunchFileAsync(folder)) Main.Exported = null;
    }

    private Task<bool> ConfirmAsync(string title, string text)
    {
        // A video or a web page in the viewer would cover the question.
        Main.CloseViewerCommand.Execute(null);
        var answer = new TaskCompletionSource<bool>();
        (ConfirmTitle.Text, ConfirmText.Text) = (title, text);
        ConfirmYes.Content = title.Split(' ')[0];
        void Done(bool yes) { ConfirmLayer.IsVisible = false; answer.TrySetResult(yes); RestoreFocus(); }
        ConfirmYes.Command = new CommunityToolkit.Mvvm.Input.RelayCommand(() => Done(true));
        ConfirmNo.Command = new CommunityToolkit.Mvvm.Input.RelayCommand(() => Done(false));
        _beforeLayer = FocusManager?.GetFocusedElement();
        ConfirmLayer.IsVisible = true;
        ConfirmNo.Focus(NavigationMethod.Tab);
        return answer.Task;
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        var main = Main;
        if (ConfirmLayer.IsVisible) { if (e.Key == Key.Escape) { ConfirmNo.Command?.Execute(null); e.Handled = true; } return; }
        if (main.IsPalette) return;
        if (main.Viewer is not null)
        {
            if (e.Key == Key.Escape) main.CloseViewerCommand.Execute(null); else if (e.Key == Key.F11) ToggleFullScreen(); else return;
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && (e.Source as Visual)?.FindAncestorOfType<SidebarView>(true)?.TakesEscape(e.Source) == true) return;
        var ctrl = e.KeyModifiers == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control);
        // In the sidebar, it is about the row that has the keyboard.
        if (ctrl && e.Key == Key.E && e.Source is StyledElement { DataContext: SessionRow }) return;
        var handled = true;
        if (ctrl && e.Key == Key.K) main.OpenPalette();
        else if (ctrl && e.Key == Key.N) main.NewCommand.Execute(null);
        else if (e.KeyModifiers == ((OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control) | KeyModifiers.Shift) && e.Key == Key.N) main.NewConversationCommand.Execute(null);
        else if (ctrl && e.Key == Key.O) main.PickFolderCommand.Execute(null);
        else if (ctrl && e.Key == Key.E && main.HasSession) main.CompleteSessionCommand.Execute(null);
        else if (ctrl && e.Key == Key.B) main.ToggleSidebarCommand.Execute(null);
        else if (ctrl && e.Key == Key.J) main.TogglePanelCommand.Execute(null);
        else if (ctrl && e.Key == Key.OemComma) main.ShowSettingsCommand.Execute(null);
        else if (ctrl && e.Key == Key.M) main.OpenModelsCommand.Execute(null);
        else if (ctrl && e.Key == Key.T && main.Session is { ThinkingLevels.Count: > 1, Conversation: { } c } s)
        {
            var levels = s.ThinkingLevels;
            s.SetThinkingCommand.Execute(levels[(levels.ToList().IndexOf(c.Session.ThinkingLevel) + 1) % levels.Count]);
        }
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.Tab) main.ShowNext(1);
        else if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.Tab) main.ShowNext(-1);
        else if (e.Key == Key.F11) ToggleFullScreen();
        else if (e.Key == Key.Escape && main is { IsSettings: true, Settings: { IsMcp: true, Mcp.Form: { } form } }) form.CancelCommand.Execute(null);
        else if (e.Key == Key.Escape && e.Source is TextBox { DataContext: DraftRow { IsChanged: true } field }) field.Revert();
        else if (e.Key == Key.Escape && main.IsSettings) main.CloseSettingsCommand.Execute(null);
        else if (e.Key == Key.Escape && main.Session is { IsRunning: true, NeedsYou: false, Completions.Count: 0 } running && !main.IsSettings) running.StopCommand.Execute(null);
        else handled = false;
        e.Handled = handled;
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_closing) return;
        e.Cancel = true;
        var running = Main.AllRows.Count(r => r.IsRunning) + Main.Projects.Count(p => p.IsWorking);
        // The update has asked already.
        var updating = Main.Settings.Updates.Step == UpdateStep.Restarting;
        var quit = _quitting || updating || e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown;
        _quitting = false;
        if (!quit && Main.State.KeepInTray) { if (!InTray) HideInTray(); return; }
        // The question is in the window.
        if (running > 0 && !updating) Reveal();
        if (running > 0 && !updating && !await ConfirmAsync("Quit TauSharp?", "Agents are still working and stop. You can continue their sessions later.")) return;
        _closing = true;
        SaveSize();
        // An extension that hangs on shutdown must not keep the window open.
        await Task.WhenAny(Main.DisposeAsync().AsTask(), Task.Delay(TimeSpan.FromSeconds(5)));
        Main.Settings.Updates.Launch();
        Close();
    }
}
