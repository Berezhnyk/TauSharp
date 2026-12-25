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

/// <summary>
/// A question. It takes the keyboard when it appears, unless the user is writing something. Whatever is typed that does not answer
/// it goes to the message box, see <see cref="SessionView"/>.
/// </summary>
public sealed partial class DialogView : UserControl
{
    /// <summary>An Enter that was meant for the message box must not answer a question that has only just appeared.</summary>
    internal static TimeSpan Grace { get; set; } = TimeSpan.FromMilliseconds(400);
    private long _shownAt;
    private bool _touched;

    public DialogView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
    }

    private Hosting.DialogViewModel? Dialog => DataContext as Hosting.DialogViewModel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); Appear(); }
    // The next question can reuse the view of the one before.
    protected override void OnDataContextChanged(EventArgs e) { base.OnDataContextChanged(e); Appear(); }

    private void Appear()
    {
        (_shownAt, _touched) = (Environment.TickCount64, false);
        Dispatcher.UIThread.Post(TakeFocusIfFree, DispatcherPriority.Loaded);
    }

    /// <summary>Takes the keyboard, but not from a text that is being written or from a layer above.</summary>
    public void TakeFocusIfFree()
    {
        if (TopLevel.GetTopLevel(this) is not MainWindow { HasLayer: false } window || IsKeyboardFocusWithin) return;
        if (window.FocusManager?.GetFocusedElement() is TextBox { IsEffectivelyVisible: true } box && (box.Name != "Input" || box.Text is { Length: > 0 })) return;
        TakeFocus();
    }

    public void TakeFocus()
    {
        if (Dialog is not { } d) return;
        if (d.IsText) (d.IsMultiline ? Area : Line).Focus();
        else if (d.HasFilter) Filter.Focus();
        else if (d.IsList) FocusCurrent();
        else Buttons.GetVisualDescendants().OfType<Button>().FirstOrDefault()?.Focus(NavigationMethod.Tab);
    }

    private void FocusCurrent()
    {
        List.ScrollIntoView(Dialog!.Index);
        List.ContainerFromIndex(Dialog.Index)?.Focus(NavigationMethod.Directional);
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (Dialog is not { IsText: false } d || e.KeyModifiers != KeyModifiers.None) return;
        var onButton = (e.Source as Visual)?.FindAncestorOfType<Button>(true) is not null;
        var number = e.Key is >= Key.D1 and <= Key.D9 ? e.Key - Key.D0 : e.Key is >= Key.NumPad1 and <= Key.NumPad9 ? e.Key - Key.NumPad0 : 0;
        var answers = e.Key == Key.Enter || e.Key == Key.Space && !Filter.IsFocused || number > 0 && !d.HasFilter;
        if (answers && !_touched && Environment.TickCount64 - _shownAt < Grace.TotalMilliseconds) { e.Handled = true; return; }
        switch (e.Key)
        {
            case Key.Escape: d.DismissCommand.Execute(null); break;
            case Key.Enter or Key.Space when d.IsList && answers && !onButton: d.PickCurrent(); break;
            case Key.Down when d.IsList: Move(1, true); break;
            case Key.Up when d.IsList: Move(-1, true); break;
            case Key.PageDown when d.IsList: Move(6, false); break;
            case Key.PageUp when d.IsList: Move(-6, false); break;
            case Key.Home when d.IsList && !Filter.IsFocused: Move(-d.Found.Count, false); break;
            case Key.End when d.IsList && !Filter.IsFocused: Move(d.Found.Count, false); break;
            default:
                if (number == 0 || d.Choices.FirstOrDefault(c => c.Number == number) is not { } choice) return;
                choice.Pick.Execute(null);
                break;
        }
        e.Handled = true;
    }

    private void Move(int by, bool wrap)
    {
        _touched = true;
        if (Dialog is not { Found.Count: > 0 and var n } d) return;
        d.Index = wrap ? (d.Index + by + n) % n : Math.Clamp(d.Index + by, 0, n - 1);
        if (Filter.IsFocused) List.ScrollIntoView(d.Index); else FocusCurrent();
    }

    private void OnTapped(object? sender, TappedEventArgs e) { if ((e.Source as StyledElement)?.DataContext is Hosting.DialogChoice choice) choice.Pick.Execute(null); }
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

    /// <summary>Moves the keyboard to the answers of the open thread's question.</summary>
    public bool FocusAnswers() => Answers.IsEffectivelyVisible && Answers.GetVisualDescendants().OfType<Button>().FirstOrDefault()?.Focus(NavigationMethod.Tab) == true;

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
    /// <summary>Puts the keyboard on the current section, so that the arrow keys move from there.</summary>
    public void FocusSection() => this.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("nav") && b.Classes.Contains("on"))?.Focus();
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
        AddHandler(TextInputEvent, OnTextOutside);
    }

    private SessionViewModel? Session => DataContext as SessionViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_session == Session) return;
        if (_session is not null) _session.PropertyChanged -= OnSession;
        _session = Session;
        if (_session is not null) _session.PropertyChanged += OnSession;
        _atEnd = true;
        if (_session is not null) FocusInput();
    }

    public void FocusInput() => Dispatcher.UIThread.Post(() => { Scroll.ScrollToEnd(); FocusBottom(); }, DispatcherPriority.Loaded);

    /// <summary>The keyboard goes to the message box, or to a question that waits above it.</summary>
    public void FocusBottom()
    {
        Input.Focus();
        if (Session?.NeedsYou == true) Question?.TakeFocusIfFree();
    }

    private DialogView? Question => this.GetVisualDescendants().OfType<DialogView>().FirstOrDefault(v => v.IsEffectivelyVisible);

    private void OnSession(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // The answered question had the keyboard, so the message box gets it back.
        if (e.PropertyName == nameof(SessionViewModel.NeedsYou) && Session?.NeedsYou == false)
            Dispatcher.UIThread.Post(() => { if (TopLevel.GetTopLevel(this) is MainWindow { HasLayer: false, HasLostFocus: true }) Input.Focus(); }, DispatcherPriority.Loaded);
    }

    /// <summary>Who types while a question has the keyboard means to write a message.</summary>
    private void OnTextOutside(object? sender, TextInputEventArgs e)
    {
        if (e.Handled || Session is not { } s || string.IsNullOrWhiteSpace(e.Text) || e.Source is TextBox || (e.Source as Visual)?.FindAncestorOfType<DialogView>(true) is null) return;
        s.Draft += e.Text;
        Input.Focus();
        Input.CaretIndex = s.Draft.Length;
        e.Handled = true;
    }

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
        else if (open == 0 && e.Key == Key.Tab && mod == KeyModifiers.Shift && (s.NeedsYou ? Question is not null : Panel.FocusAnswers())) { if (s.NeedsYou) Question!.TakeFocus(); e.Handled = true; }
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

    private void OnThinkingOpened(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        var levels = Levels.GetVisualDescendants().OfType<Button>().ToList();
        (levels.FirstOrDefault(b => Equals(b.DataContext, Session?.Conversation?.Session.ThinkingLevel)) ?? levels.FirstOrDefault())?.Focus(NavigationMethod.Directional);
    }, DispatcherPriority.Loaded);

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
