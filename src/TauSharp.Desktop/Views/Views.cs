using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TauSharp.Desktop.ViewModels;

namespace TauSharp.Desktop.Views;

public sealed partial class StartView : UserControl { public StartView() => InitializeComponent(); }

public sealed partial class DialogView : UserControl
{
    public DialogView() => InitializeComponent();
    // A question takes the keyboard only for text. A choice must not be made by an Enter that was meant for the message box.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(() => { if (DataContext is Hosting.DialogViewModel { IsText: true } d) (d.IsMultiline ? Area : Line).Focus(); }, DispatcherPriority.Loaded);
    }
}

/// <summary>An update and what can be done with it. In the sidebar it can also be put off.</summary>
public sealed partial class UpdateCard : UserControl
{
    public UpdateCard() => InitializeComponent();
    private MainViewModel Main => (MainViewModel)TopLevel.GetTopLevel(this)!.DataContext!;
    private void OnWhatIsNew(object? sender, RoutedEventArgs e) => Main.ShowUpdatesCommand.Execute(null);
    private void OnOpenPage(object? sender, RoutedEventArgs e) => Main.OpenUrl(((UpdateViewModel)DataContext!).Release!.Url);
}

public sealed partial class SidebarView : UserControl
{
    public SidebarView()
    {
        InitializeComponent();
        // macOS draws its window buttons in the top left corner.
        if (OperatingSystem.IsMacOS()) Brand.Margin = new Thickness(80, 0, 0, 0);
    }

    private MainViewModel Main => (MainViewModel)DataContext!;
    private static SessionRow Row(object? sender) => (SessionRow)((StyledElement)sender!).DataContext!;
    private void OnRename(object? sender, RoutedEventArgs e) => Main.RenameCommand.Execute(Row(sender));
    private void OnClose(object? sender, RoutedEventArgs e) => Main.CloseSessionCommand.Execute(Row(sender));
    private void OnDelete(object? sender, RoutedEventArgs e) => Main.DeleteCommand.Execute(Row(sender));

    private void OnRenameShown(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != IsVisibleProperty || e.NewValue is not true || sender is not TextBox { DataContext: SessionRow row } box) return;
        box.Text = row.Title;
        Dispatcher.UIThread.Post(() => { box.Focus(); box.SelectAll(); });
    }

    private async void OnRenameKey(object? sender, KeyEventArgs e)
    {
        var box = (TextBox)sender!;
        if (e.Key == Key.Escape) { Row(sender).IsRenaming = false; e.Handled = true; }
        else if (e.Key == Key.Enter) { e.Handled = true; await Main.FinishRenameAsync(Row(sender), box.Text ?? ""); }
    }
    private async void OnRenameLeft(object? sender, RoutedEventArgs e) => await Main.FinishRenameAsync(Row(sender), ((TextBox)sender!).Text ?? "");
}

public sealed partial class PaletteView : UserControl
{
    public PaletteView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
    }

    private MainViewModel Main => (MainViewModel)DataContext!;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && change.NewValue is true) Dispatcher.UIThread.Post(() => { Query.Focus(); Query.SelectAll(); }, DispatcherPriority.Loaded);
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        var n = Main.PaletteItems.Count;
        switch (e.Key)
        {
            case Key.Escape: Main.IsPalette = false; break;
            case Key.Enter: Main.RunPaletteCommand.Execute(null); break;
            case Key.Down when n > 0: Main.PaletteIndex = (Main.PaletteIndex + 1) % n; List.ScrollIntoView(Main.PaletteIndex); break;
            case Key.Up when n > 0: Main.PaletteIndex = (Main.PaletteIndex + n - 1) % n; List.ScrollIntoView(Main.PaletteIndex); break;
            default: return;
        }
        e.Handled = true;
    }

    private void OnTapped(object? sender, TappedEventArgs e) { if ((e.Source as StyledElement)?.DataContext is PaletteItem item) Main.RunPaletteCommand.Execute(item); }
    private void OnScrim(object? sender, PointerPressedEventArgs e) => Main.IsPalette = false;
}

public sealed partial class SidePanel : UserControl
{
    private MainViewModel? _main;
    public SidePanel() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_main is not null) _main.PropertyChanged -= OnMain;
        if ((_main = DataContext as MainViewModel) is not null) { _main.PropertyChanged += OnMain; SelectTab(); }
    }

    private void OnMain(object? sender, System.ComponentModel.PropertyChangedEventArgs e) { if (e.PropertyName == nameof(MainViewModel.Project)) SelectTab(); }
    /// <summary>A project opens on its threads, and an ordinary session on its changes.</summary>
    private void SelectTab() => Tabs.SelectedIndex = _main?.Project is null ? 2 : 0;

    private async void OnPullRequest(object? sender, RoutedEventArgs e)
    {
        if (_main?.Project?.PullRequestUrl is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https") await TopLevel.GetTopLevel(this)!.Launcher.LaunchUriAsync(uri);
    }
    private void OnCompact(object? sender, RoutedEventArgs e) { if (_main?.Session is { Conversation: { } c } s) _ = s.RunAsync(() => c.CompactAsync(null)); }
}

public sealed partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();
    private async void OnOpenFolder(object? sender, RoutedEventArgs e)
    {
        var top = TopLevel.GetTopLevel(this)!;
        var dir = ((MainViewModel)DataContext!).Settings.AgentDir;
        Directory.CreateDirectory(Path.Combine(dir, "extensions"));
        if (await top.StorageProvider.TryGetFolderFromPathAsync(dir) is { } folder) await top.Launcher.LaunchFileAsync(folder);
    }
}

public sealed partial class SessionView : UserControl
{
    private bool _atEnd = true;
    private SessionViewModel? _session;

    public SessionView()
    {
        InitializeComponent();
        Input.AddHandler(KeyDownEvent, OnInputKey, RoutingStrategies.Tunnel);
        Input.PropertyChanged += OnInputChanged;
        Scroll.ScrollChanged += OnScroll;
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private SessionViewModel? Session => DataContext as SessionViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_session == Session) return;
        _session = Session;
        _atEnd = true;
        if (_session is not null) FocusInput();
    }

    public void FocusInput() => Dispatcher.UIThread.Post(() => { Scroll.ScrollToEnd(); Input.Focus(); }, DispatcherPriority.Loaded);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Windows and Linux draw the window buttons over the top right corner. The panel toggle stays clear of them.
        if (!OperatingSystem.IsMacOS()) PanelToggle.Margin = new Thickness(0, 0, 148, 0);
    }

    // ---- Scrolling: follow new text only while the reader is at the end ----

    private void OnScroll(object? sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0) { if (_atEnd) Scroll.ScrollToEnd(); }
        else _atEnd = Scroll.Offset.Y >= Scroll.Extent.Height - Scroll.Viewport.Height - 24;
        ToEnd.IsVisible = !_atEnd;
    }
    private void OnToEnd(object? sender, RoutedEventArgs e) { _atEnd = true; Scroll.ScrollToEnd(); ToEnd.IsVisible = false; }

    // ---- Message box ----

    private void OnInputChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBox.CaretIndexProperty || e.Property == TextBox.TextProperty)
            Dispatcher.UIThread.Post(() => { if (Session is { } s) _ = s.UpdateCompletionsAsync(); }, DispatcherPriority.Background);
    }

    private async void OnInputKey(object? sender, KeyEventArgs e)
    {
        if (Session is not { } s) return;
        var open = s.Completions.Count;
        var mod = e.KeyModifiers;
        if (open > 0 && e.Key is Key.Down or Key.Up && open > 0) { s.CompletionIndex = (s.CompletionIndex + (e.Key == Key.Down ? 1 : open - 1)) % open; e.Handled = true; }
        else if (open > 0 && e.Key == Key.Tab) e.Handled = s.AcceptCompletion();
        else if (open > 0 && e.Key == Key.Escape) { s.CloseCompletions(); e.Handled = true; }
        else if (e.Key == Key.Enter && mod == KeyModifiers.None)
        {
            e.Handled = true;
            // A command that is typed out runs at once; a partial one is completed first.
            if (open > 0 && s.Completions.ElementAtOrDefault(s.CompletionIndex) is { } c && !s.Draft.TrimEnd().EndsWith(c.Insert.TrimEnd(), StringComparison.Ordinal) && s.AcceptCompletion(c)) return;
            _atEnd = true;
            if (s.SendCommand.CanExecute(null)) await s.SendCommand.ExecuteAsync(null);
        }
        else if (e.Key == Key.Enter && mod == KeyModifiers.Alt) { e.Handled = true; await s.SendLaterCommand.ExecuteAsync(null); }
        else if (e.Key == Key.V && mod is KeyModifiers.Control or KeyModifiers.Meta) await PasteImageAsync(s, e);
    }

    private async Task PasteImageAsync(SessionViewModel s, KeyEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        using var data = await clipboard.TryGetDataAsync();
        if (data is null || data.Contains(DataFormat.Text)) return;
        if (await data.TryGetFilesAsync() is { Length: > 0 } files) await s.AddFilesAsync(files.Select(f => f.TryGetLocalPath()).OfType<string>());
        else if (await data.TryGetBitmapAsync() is { } bitmap)
        {
            using var stream = new MemoryStream();
            bitmap.Save(stream, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            s.AddImage("Pasted image", stream.ToArray(), "image/png");
        }
    }

    private async void OnAttach(object? sender, RoutedEventArgs e)
    {
        if (Session is not { } s || TopLevel.GetTopLevel(this) is not { } top) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new() { Title = "Add files or images", AllowMultiple = true, SuggestedStartLocation = await top.StorageProvider.TryGetFolderFromPathAsync(s.Cwd) });
        await s.AddFilesAsync(files.Select(f => f.TryGetLocalPath()).OfType<string>());
        Input.Focus();
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (Session is { } s && e.DataTransfer.TryGetFiles() is { } files) await s.AddFilesAsync(files.Select(f => f.TryGetLocalPath()).OfType<string>());
    }

    private void OnCompletionTapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as StyledElement)?.DataContext is Completion c) Session?.AcceptCompletion(c);
        Input.Focus();
    }

    private void OnThinking(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Ai.ThinkingLevel level }) Session?.SetThinkingCommand.Execute(level);
        (sender as Visual)?.FindAncestorOfType<Avalonia.Controls.Primitives.PopupRoot>()?.Hide();
        Input.Focus();
    }

    private void OnEditHere(object? sender, RoutedEventArgs e) => Go(sender, false);
    private void OnForkHere(object? sender, RoutedEventArgs e) => Go(sender, true);
    private async void Go(object? sender, bool fork)
    {
        if (Session is { } s && (sender as StyledElement)?.DataContext is UserItem item) { await s.EditFromAsync(item, fork); Input.Focus(); }
    }
}
