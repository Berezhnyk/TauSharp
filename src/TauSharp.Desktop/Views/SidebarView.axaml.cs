using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TauSharp.Desktop.ViewModels;

namespace TauSharp.Desktop.Views;

public sealed partial class SidebarView : UserControl
{
    public SidebarView()
    {
        InitializeComponent();
        // macOS draws its window buttons in the top left corner.
        if (OperatingSystem.IsMacOS()) Brand.Margin = new Thickness(80, 0, 0, 0);
        AddHandler(PointerPressedEvent, OnRowPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnRowMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnRowReleased, RoutingStrategies.Tunnel);
        _scroll.Tick += (_, _) => ScrollWhileDragging();
    }

    private MainViewModel Main => (MainViewModel)DataContext!;
    private static SidebarRow Row(object? sender) => (SidebarRow)((StyledElement)sender!).DataContext!;

    /// <summary>Escape belongs to a name that is being typed or a row that is being dragged, and must not stop the agent.</summary>
    public bool TakesEscape(object? source) => _dragging || source is TextBox;

    // ---- Menu and keys ----

    private void OnMore(object? sender, RoutedEventArgs e) => ShowMenu((Control)sender!, false);
    private void OnMenu(object? sender, ContextRequestedEventArgs e) { ShowMenu((Control)sender!, e.TryGetPosition(null, out _)); e.Handled = true; }

    private void ShowMenu(Control anchor, bool atPointer)
    {
        var row = Row(anchor);
        var entry = anchor.FindAncestorOfType<Panel>()!;
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        void Add(string text, KeyGesture? key, bool enabled, Action run)
        {
            var item = new MenuItem { Header = text, InputGesture = key, IsEnabled = enabled };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
        if (row is SessionRow s) Add(s.IsArchived ? "Move back" : "Complete", CompleteKey, true, () => Main.CompleteCommand.Execute(s));
        Add("Rename", new(Key.F2), true, () => Main.RenameCommand.Execute(row));
        Add("Move up", new(Key.Up, KeyModifiers.Alt), Main.CanMove(row, -1), () => Main.Move(row, -1));
        Add("Move down", new(Key.Down, KeyModifiers.Alt), Main.CanMove(row, 1), () => Main.Move(row, 1));
        if (Main.HasOwnOrder(row)) Add("Sort by latest", null, true, () => Main.SortByLatest(row));
        if (row is SessionRow { IsOpen: true } session) Add("Close", null, true, () => Main.CloseSessionCommand.Execute(session));
        Add("Export…", null, Main.CanExport(row), () => Main.ExportCommand.Execute(row));
        menu.Items.Add(new Separator());
        Add("Delete", new(Key.Delete), true, () => Main.DeleteCommand.Execute(row));
        entry.Classes.Add("menu");
        menu.Closed += (_, _) => entry.Classes.Remove("menu");
        menu.ShowAt(anchor, atPointer);
    }

    private static readonly KeyGesture CompleteKey = new(Key.E, OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control);

    /// <summary>The next row takes the keyboard, so that several can be completed in a row.</summary>
    private async Task CompleteAsync(SessionRow row)
    {
        var (next, wasArchived) = (Main.Beside(row), row.IsArchived);
        await Main.CompleteCommand.ExecuteAsync(row);
        if (row.IsArchived == wasArchived && Main.AllRows.Contains(row)) return; // The user kept it.
        if (next is not null) FocusRow(next);
        else if (Main.Archived.Count > 0) ArchiveToggle.Focus(NavigationMethod.Directional);
    }

    private void OnRowKey(object? sender, KeyEventArgs e)
    {
        var row = Row(sender);
        // The key above Return on a Mac is Back.
        var delete = e.Key == Key.Delete || OperatingSystem.IsMacOS() && e.Key == Key.Back;
        if (e.KeyModifiers == KeyModifiers.None && e.Key == Key.F2) Main.RenameCommand.Execute(row);
        else if (CompleteKey.Matches(e) && row is SessionRow session) _ = CompleteAsync(session);
        else if (e.KeyModifiers == KeyModifiers.None && delete) Main.DeleteCommand.Execute(row);
        else if (e.KeyModifiers == KeyModifiers.Alt && e.Key is Key.Up or Key.Down)
        {
            Main.Move(row, e.Key == Key.Up ? -1 : 1);
            FocusRow(row);
        }
        else return;
        e.Handled = true;
    }

    /// <summary>A row that moved or was renamed got new controls or lost the keyboard.</summary>
    private void FocusRow(SidebarRow row) => Dispatcher.UIThread.Post(() =>
    {
        if (this.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.DataContext == row && b.Classes.Contains("row")) is not { } button) return;
        button.Focus(NavigationMethod.Directional);
        button.BringIntoView();
    }, DispatcherPriority.Loaded);

    // ---- Rename ----

    private void OnRenameShown(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != IsVisibleProperty || e.NewValue is not true || sender is not TextBox { DataContext: SidebarRow row } box) return;
        box.Text = row.Label;
        Dispatcher.UIThread.Post(() => { box.Focus(); box.SelectAll(); });
    }

    private async void OnRenameKey(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Escape or Key.Enter)) return;
        var (box, row) = ((TextBox)sender!, Row(sender));
        e.Handled = true;
        if (e.Key == Key.Escape) row.IsRenaming = false;
        else await Main.FinishRenameAsync(row, box.Text ?? "");
        FocusRow(row);
    }
    private async void OnRenameLeft(object? sender, RoutedEventArgs e) => await Main.FinishRenameAsync(Row(sender), ((TextBox)sender!).Text ?? "");

    // ---- Drag to reorder ----

    private const double DragStart = 6, ScrollEdge = 28;
    private readonly DispatcherTimer _scroll = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private (Panel Entry, SidebarRow Row, Point From)? _pressed;
    private (SidebarRow Target, bool Below)? _drop;
    private Point _pointer;
    private bool _dragging;

    private void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        EndDrag();
        // A finger scrolls the list instead.
        if (e.Pointer.Type == PointerType.Touch || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is not Visual at) return;
        var path = at.GetSelfAndVisualAncestors().TakeWhile(v => v != this).ToList();
        if (path.OfType<Panel>().FirstOrDefault(p => p.Classes.Contains("entry")) is not { DataContext: SidebarRow { IsRenaming: false } row } entry) return;
        if (path.OfType<Button>().Any(b => !b.Classes.Contains("row")) || !Main.CanMove(row)) return;
        _pressed = (entry, row, e.GetPosition(this));
    }

    private void OnRowMoved(object? sender, PointerEventArgs e)
    {
        if (_pressed is not { } p) return;
        _pointer = e.GetPosition(this);
        if (!_dragging)
        {
            if (Math.Abs(_pointer.Y - p.From.Y) < DragStart) return;
            _dragging = true;
            // Taken from the button, so that letting go does not open the row.
            e.Pointer.Capture(this);
            p.Entry.Classes.Add("dragged");
            Focusable = true;
            Focus();
            _scroll.Start();
        }
        FindDrop();
        e.Handled = true;
    }

    /// <summary>Finds the gap nearest to the pointer in the list that the row belongs to, and marks it.</summary>
    private void FindDrop()
    {
        _drop = null;
        DropLine.IsVisible = false;
        if (_pressed is not { } p || p.Entry.FindAncestorOfType<ItemsControl>() is not { } list) return;
        var places = list.GetRealizedContainers().Where(c => c.DataContext is SidebarRow r && Main.CanMove(r)).Select(c => (Row: (SidebarRow)c.DataContext!, Top: c.TranslatePoint(default, this)!.Value.Y, c.Bounds.Height)).OrderBy(c => c.Top).ToList();
        if (places.Count < 2) return;
        var i = places.FindIndex(c => _pointer.Y < c.Top + c.Height / 2);
        var below = i < 0;
        if (below) i = places.Count - 1;
        var own = places.FindIndex(c => c.Row == p.Row);
        if (own < 0 || i == own || !below && i == own + 1) return; // It is there already.
        _drop = (places[i].Row, below);
        var layer = DropLine.GetVisualParent<Panel>()!;
        var y = this.TranslatePoint(new(0, places[i].Top + (below ? places[i].Height : 0)), layer)!.Value.Y - 1;
        DropLine.Margin = new(16, Math.Clamp(y, 0, Math.Max(0, layer.Bounds.Height - 2)), 16, 0);
        DropLine.IsVisible = true;
    }

    private void ScrollWhileDragging()
    {
        var y = this.TranslatePoint(_pointer, List)!.Value.Y;
        var step = y < ScrollEdge ? -8 : y > List.Bounds.Height - ScrollEdge ? 8 : 0;
        if (step == 0) return;
        List.Offset = List.Offset.WithY(Math.Clamp(List.Offset.Y + step, 0, Math.Max(0, List.Extent.Height - List.Viewport.Height)));
        FindDrop();
    }

    private void OnRowReleased(object? sender, PointerReleasedEventArgs e)
    {
        var (dragged, row, drop) = (_dragging, _pressed?.Row, _drop);
        EndDrag();
        if (!dragged) return;
        e.Pointer.Capture(null);
        e.Handled = true;
        if (drop is { } d) Main.Move(row!, d.Target, d.Below);
        FocusRow(row!);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { base.OnPointerCaptureLost(e); if (e.Source == this) EndDrag(); }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_dragging && e.Key == Key.Escape) { EndDrag(); e.Handled = true; }
        base.OnKeyDown(e);
    }

    private void EndDrag()
    {
        _pressed?.Entry.Classes.Remove("dragged");
        (_pressed, _drop, _dragging) = (null, null, false);
        DropLine.IsVisible = false;
        _scroll.Stop();
        Focusable = false;
    }
}
