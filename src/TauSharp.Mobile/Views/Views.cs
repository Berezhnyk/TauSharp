using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using TauSharp.Mobile.ViewModels;
using TauSharp.Ui;

namespace TauSharp.Mobile.Views;

public sealed partial class MainView : UserControl
{
    private const double Edge = 28, SwipeLength = 70;
    private Point? _swipe;
    private TopLevel? _top;

    public MainView()
    {
        InitializeComponent();
        // Handled events too, because buttons and text below the finger take them first.
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            _swipe = e.Pointer.Type == PointerType.Touch && e.GetPosition(this) is { X: < Edge } p ? p : null;
            // Otherwise a list would take the finger and scroll.
            if (_swipe is not null) e.PreventGestureRecognition();
        }, RoutingStrategies.Tunnel, true);
        AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (_swipe is { } from && e.GetPosition(this) - from is { X: > SwipeLength } way && way.X > 2 * Math.Abs(way.Y) && DataContext is AppViewModel app) app.GoBack();
            _swipe = null;
        }, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, true);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _top = TopLevel.GetTopLevel(this);
        if (_top is null) return;
        if (_top.InsetsManager is { } insets) { insets.DisplayEdgeToEdgePreference = true; insets.SafeAreaChanged += (_, _) => Fit(); }
        if (_top.InputPane is { } keyboard) keyboard.StateChanged += (_, _) => Fit();
        _top.BackRequested += (_, b) => b.Handled = (DataContext as AppViewModel)?.GoBack() == true;
        // This view does the fitting itself, together with the keyboard.
        TopLevel.SetAutoSafeAreaPadding(this, false);
        Fit();
    }

    /// <summary>Keeps clear of the notch, the home bar and the keyboard.</summary>
    private void Fit()
    {
        var safe = _top?.InsetsManager?.SafeAreaPadding ?? default;
        var keyboard = _top?.InputPane is { State: InputPaneState.Open } pane ? Math.Max(0, _top.ClientSize.Height - pane.OccludedRect.Top) : 0;
        Safe.Margin = new(safe.Left, safe.Top, safe.Right, Math.Max(safe.Bottom, keyboard));
        Chooser.Fit(new(safe.Left, safe.Top, safe.Right, safe.Bottom), keyboard);
    }
}

public sealed partial class ConnectView : UserControl
{
    public ConnectView() => InitializeComponent();
    private async void OnPaste(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard && DataContext is AppViewModel app) app.OpenLink(await clipboard.TryGetTextAsync());
    }
}

public sealed partial class LinksView : UserControl
{
    public LinksView() => InitializeComponent();
    private async void OnOpen(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher && sender is Button { Tag: string address }) await launcher.LaunchUriAsync(new(address));
    }
}

public sealed partial class ConfirmView : UserControl { public ConfirmView() => InitializeComponent(); }
public sealed partial class AllView : UserControl { public AllView() => InitializeComponent(); }
public sealed partial class ArchiveView : UserControl { public ArchiveView() => InitializeComponent(); }
public sealed partial class ArchiveButton : UserControl { public ArchiveButton() => InitializeComponent(); }
public sealed partial class RowView : UserControl { public RowView() => InitializeComponent(); }

public sealed partial class ComposerView : UserControl
{
    public ComposerView() => InitializeComponent();
    /// <summary>After the page is there, because what is hidden can't take the keyboard.</summary>
    public void Write() => Dispatcher.UIThread.Post(() => Input.Focus(), DispatcherPriority.Loaded);
}

public sealed partial class HomeView : UserControl
{
    private HomeViewModel? _shown;
    public HomeView() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_shown is not null) _shown.WriteHere -= Composer.Write;
        _shown = DataContext as HomeViewModel;
        if (_shown is not null) _shown.WriteHere += Composer.Write;
    }
}

public sealed partial class SheetView : UserControl
{
    public SheetView() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e) { base.OnDataContextChanged(e); Rows.Offset = default; }
    private void OnOutside(object? sender, PointerReleasedEventArgs e) => (DataContext as SheetViewModel)?.CloseCommand.Execute(null);

    /// <summary>The sheet reaches down to the edge of the screen, and its content stays above the home bar and the keyboard.</summary>
    public void Fit(Thickness safe, double keyboard)
    {
        Card.Margin = new(safe.Left, safe.Top + 40, safe.Right, keyboard);
        Card.Padding = new(0, 8, 0, keyboard > 0 ? 8 : safe.Bottom + 8);
    }
}
public sealed partial class QuestionView : UserControl { public QuestionView() => InitializeComponent(); }
public sealed partial class ThreadsView : UserControl { public ThreadsView() => InitializeComponent(); }

public sealed partial class FileView : UserControl
{
    public FileView() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Body.Offset = default;
        Body.Content = DataContext is not TextFileViewModel file ? null : file.Language.ToLowerInvariant() switch
        {
            "md" or "markdown" => new MarkdownView { Text = file.Text, Margin = new(20, 16, 20, 24) },
            "txt" => new TextBlock { Classes = { "md" }, Text = file.Text, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new(20, 16, 20, 24) },
            _ => new CodeView { Language = file.Language, Code = file.Text, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top, Margin = new(12, 12, 12, 24) },
        };
    }
}

public sealed partial class ThreadPage : UserControl { public ThreadPage() => InitializeComponent(); }

public sealed partial class ComputerView : UserControl
{
    public ComputerView() => InitializeComponent();
    private void OnForget(object? sender, RoutedEventArgs e) => Sure.IsVisible = true;
    private void OnKeep(object? sender, RoutedEventArgs e) => Sure.IsVisible = false;
    private void OnReallyForget(object? sender, RoutedEventArgs e) { Sure.IsVisible = false; (DataContext as AppViewModel)?.ForgetCommand.Execute(null); }
}

public sealed partial class ConversationView : UserControl
{
    private bool _atEnd = true;
    private ConversationViewModel? _shown;

    public ConversationView()
    {
        InitializeComponent();
        Scroll.ScrollChanged += OnScroll;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_shown is not null) _shown.Opened -= GoToEnd;
        _shown = DataContext as ConversationViewModel;
        if (_shown is not null) _shown.Opened += GoToEnd;
    }

    private void GoToEnd() { _atEnd = true; ToEnd.IsVisible = false; Dispatcher.UIThread.Post(Scroll.ScrollToEnd, DispatcherPriority.Loaded); }
    private void OnToEnd(object? sender, RoutedEventArgs e) => GoToEnd();

    /// <summary>Follows new text only while the reader is at the end.</summary>
    private void OnScroll(object? sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0) { if (_atEnd) Scroll.ScrollToEnd(); }
        else _atEnd = Scroll.Offset.Y >= Scroll.Extent.Height - Scroll.Viewport.Height - 40;
        ToEnd.IsVisible = !_atEnd && _shown?.Items.Count > 0;
    }

    /// <summary>A long press copies a message, because selecting text would get in the way of scrolling.</summary>
    private async void OnHold(object? sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState != HoldingState.Started || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        if ((sender as Control)?.DataContext switch { YouItem y => y.Text, TextItem t => t.Text, NoticeItem n => n.Text, _ => null } is not { Length: > 0 } text) return;
        await clipboard.SetTextAsync(text);
        (this.FindAncestor()?.DataContext as AppViewModel)?.Tell("Copied");
    }

    private MainView? FindAncestor() => Avalonia.VisualTree.VisualExtensions.FindAncestorOfType<MainView>(this);
}
