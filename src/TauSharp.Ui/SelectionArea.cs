using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace TauSharp.Ui;

/// <summary>
/// Lets one selection run through all the texts inside it. By itself, each <see cref="SelectableTextBlock"/> selects only its own text.
/// The selection lives in the texts: a drag that leaves the first one selects everything up to the pointer, and copying puts the parts together.
/// </summary>
public class SelectionArea : Border
{
    /// <summary>What stands before a text when it is copied together with the one above it, such as a line break and a list marker. A blank line by default.</summary>
    public static readonly AttachedProperty<string?> LeadProperty = AvaloniaProperty.RegisterAttached<SelectionArea, Control, string?>("Lead");
    public static string? GetLead(Control c) => c.GetValue(LeadProperty);
    public static void SetLead(Control c, string? value) => c.SetValue(LeadProperty, value);

    private readonly DispatcherTimer _scrolling;
    // Where the selection started. A double click starts with a whole word.
    private (SelectableTextBlock Text, int Start, int End)? _anchor;
    private ScrollViewer? _scroll;
    private IPointer? _pointer;
    private Point _at;

    public SelectionArea()
    {
        // The gaps between the texts belong to it too.
        Background = Brushes.Transparent;
        _scrolling = new(TimeSpan.FromMilliseconds(30), DispatcherPriority.Input, (_, _) => ScrollOn()) { IsEnabled = false };
        AddHandler(PointerPressedEvent, OnPressing, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnPressed, RoutingStrategies.Bubble, true);
        AddHandler(PointerMovedEvent, OnMoved, RoutingStrategies.Bubble, true);
        AddHandler(PointerReleasedEvent, (_, _) => EndDrag(), RoutingStrategies.Bubble, true);
        AddHandler(PointerCaptureLostEvent, (_, _) => EndDrag(), RoutingStrategies.Bubble, true);
        AddHandler(LostFocusEvent, OnFocusLeft, RoutingStrategies.Bubble, true);
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        AddHandler(SelectableTextBlock.CopyingToClipboardEvent, OnCopying, RoutingStrategies.Bubble);
    }

    /// <summary>Whether more than one text is selected.</summary>
    public bool HasSeveral => Selected().Skip(1).Any();

    /// <summary>The selected text of all parts.</summary>
    public string SelectedText
    {
        get
        {
            var all = new StringBuilder();
            Control? before = null;
            foreach (var text in Selected())
            {
                var owner = text.GetSelfAndVisualAncestors().TakeWhile(v => v != this).OfType<Control>().FirstOrDefault(c => GetLead(c) is not null);
                // Only the first paragraph of a list item gets the marker.
                var lead = owner is null ? "\n\n" : owner == before ? "\n" : GetLead(owner)!;
                // The first part has nothing above it, and it keeps its marker only when it is selected from its beginning.
                if (all.Length == 0) lead = Math.Min(text.SelectionStart, text.SelectionEnd) == 0 ? lead.TrimStart('\n', '\t') : "";
                all.Append(lead.Replace("\n", Environment.NewLine)).Append(text is LinkedTextBlock linked ? linked.SelectedWords : text.SelectedText);
                before = owner;
            }
            return all.ToString();
        }
    }

    public void ClearSelection() => ClearExcept(null);

    internal static bool HasSeveralAround(Visual text) => text.FindAncestorOfType<SelectionArea>()?.HasSeveral == true;

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        EndDrag();
        _anchor = null;
    }

    private IEnumerable<SelectableTextBlock> Texts() => this.GetVisualDescendants().OfType<SelectableTextBlock>().Where(t => t.IsEffectivelyVisible);
    private IEnumerable<SelectableTextBlock> Selected() => Texts().Where(t => t.SelectionStart != t.SelectionEnd);
    private void ClearExcept(SelectableTextBlock? keep) { foreach (var t in Selected().ToList()) if (t != keep) t.ClearSelection(); }

    // ---- Pointer ----

    private void OnPressing(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsRightButtonPressed || !HasSeveral) return;
        // The menu of a selected part copies all parts. The click moves the keyboard to that part, which would clear the selection.
        var parts = Selected().Select(t => (Text: t, t.SelectionStart, t.SelectionEnd)).ToList();
        if (TextOf(e.Source) is not { } text || IndexAt(text, e.GetPosition(text)) is var i && !parts.Any(p => p.Text == text && i >= Math.Min(p.SelectionStart, p.SelectionEnd) && i <= Math.Max(p.SelectionStart, p.SelectionEnd))) { ClearSelection(); return; }
        text.Focus(NavigationMethod.Pointer);
        foreach (var (part, start, end) in parts) Select(part, start, end);
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Pointer.Type == PointerType.Touch) return;
        var text = TextOf(e.Source);
        // Buttons and scroll bars keep their clicks.
        if (text is null && e.Handled) return;
        var at = e.GetPosition(this);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _anchor is { } a && Texts().Contains(a.Text) && (text != a.Text || HasSeveral))
        {
            a.Text.Focus(NavigationMethod.Pointer);
            Extend(at, true);
        }
        else
        {
            ClearExcept(text);
            if (text is not null) _anchor = (text, Math.Min(text.SelectionStart, text.SelectionEnd), Math.Max(text.SelectionStart, text.SelectionEnd));
            else if (Nearest(at) is { } start) _anchor = (start.Text, start.Index, start.Index);
            else return;
        }
        if (text is null) { e.Pointer.Capture(this); e.Handled = true; }
        _pointer = e.Pointer;
        _scroll = this.FindAncestorOfType<ScrollViewer>();
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_pointer != e.Pointer || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _at = e.GetPosition(_scroll ?? (Visual)this);
        // The text that was pressed follows the pointer by itself. From a gap, nothing does.
        Extend(e.GetPosition(this), e.Pointer.Captured == this);
        _scrolling.IsEnabled = Overshoot != 0;
    }

    private void EndDrag()
    {
        _scrolling.Stop();
        if (_pointer is { } p) { _pointer = null; if (p.Captured == this) p.Capture(null); }
    }

    private double Overshoot => _scroll is null ? 0 : _at.Y < 0 ? _at.Y : Math.Max(0, _at.Y - _scroll.Bounds.Height);

    /// <summary>Goes on scrolling while the pointer is held above or below the visible part.</summary>
    private void ScrollOn()
    {
        if (_scroll is not { } scroll || Overshoot == 0) { _scrolling.Stop(); return; }
        var y = Math.Clamp(scroll.Offset.Y + Math.Clamp(Overshoot / 2, -60, 60), 0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
        if (y == scroll.Offset.Y) return;
        scroll.Offset = scroll.Offset.WithY(y);
        scroll.UpdateLayout();
        if (scroll.TranslatePoint(new(_at.X, Math.Clamp(_at.Y, 0, scroll.Bounds.Height)), this) is { } at) Extend(at, true);
    }

    /// <summary>Selects from the start of the selection to a point.</summary>
    private void Extend(Point to, bool inside)
    {
        if (_anchor is not { } a || Nearest(to) is not { } end) return;
        var texts = Texts().ToList();
        var (from, until) = (texts.IndexOf(a.Text), texts.IndexOf(end.Text));
        // A text that is still being written is built again and again.
        if (from < 0) { _anchor = null; EndDrag(); return; }
        if (!a.Text.IsFocused && (from != until || end.Index != a.Start)) a.Text.Focus(NavigationMethod.Pointer);
        for (var i = 0; i < texts.Count; i++)
        {
            var t = texts[i];
            if (i == from)
            {
                if (until > from) Select(t, a.Start, Length(t));
                else if (until < from) Select(t, a.End, 0);
                else if (inside) Select(t, end.Index < a.Start ? a.End : a.Start, end.Index >= a.Start ? Math.Max(end.Index, a.End) : end.Index);
            }
            else if (i == until) { if (until > from) Select(t, 0, end.Index); else Select(t, end.Index, Length(t)); }
            else if (i > Math.Min(from, until) && i < Math.Max(from, until)) Select(t, 0, Length(t));
            else if (t.SelectionStart != t.SelectionEnd) t.ClearSelection();
        }
    }

    /// <summary>The text at a height, or the closest one. Cells of a table stand side by side, so the closest one across wins.</summary>
    private (SelectableTextBlock Text, int Index)? Nearest(Point p)
    {
        (SelectableTextBlock Text, Rect Box)? best = null;
        var least = (Y: double.MaxValue, X: double.MaxValue);
        foreach (var t in Texts())
        {
            if (VisibleBox(t) is not { } box) continue;
            var distance = (Y: Math.Max(0, Math.Max(box.Top - p.Y, p.Y - box.Bottom)), X: Math.Max(0, Math.Max(box.Left - p.X, p.X - box.Right)));
            if (distance.CompareTo(least) < 0) (best, least) = ((t, box), distance);
        }
        if (best is not { } found) return null;
        var (text, area) = found;
        if (p.Y < area.Top) return (text, IndexAt(text, this.TranslatePoint(area.TopLeft, text)!.Value));
        if (p.Y > area.Bottom) return (text, area.Bottom < BoxOf(text)!.Value.Bottom - 1 ? IndexAt(text, this.TranslatePoint(area.BottomRight, text)!.Value) : Length(text));
        return (text, IndexAt(text, this.TranslatePoint(p, text)!.Value));
    }

    private Rect? BoxOf(Visual v) => v.TransformToVisual(this) is { } m ? new Rect(v.Bounds.Size).TransformToAABB(m) : null;

    /// <summary>The part of a text that is not scrolled away inside the area, as in a long output.</summary>
    private Rect? VisibleBox(SelectableTextBlock text)
    {
        if (BoxOf(text) is not { } box) return null;
        foreach (var clip in text.GetVisualAncestors().TakeWhile(v => v != this).Where(v => v.ClipToBounds))
        {
            if (BoxOf(clip) is not { } c) return null;
            box = box.Intersect(c);
            if (box.Width <= 0 || box.Height <= 0) return null;
        }
        return box;
    }

    private static int IndexAt(SelectableTextBlock text, Point p) => Math.Clamp(text.TextLayout.HitTestPoint(p - new Point(text.Padding.Left, text.Padding.Top)).TextPosition, 0, Length(text));
    private static int Length(SelectableTextBlock text) => (text.Inlines is { Count: > 0 } inlines ? inlines.Text : text.Text)?.Length ?? 0;

    private static void Select(SelectableTextBlock text, int start, int end)
    {
        text.SetCurrentValue(SelectableTextBlock.SelectionStartProperty, start);
        text.SetCurrentValue(SelectableTextBlock.SelectionEndProperty, end);
    }

    /// <summary>The text that was hit, but not when it was a link inside it.</summary>
    private static SelectableTextBlock? TextOf(object? source) => source as SelectableTextBlock;

    // ---- Focus and copying ----

    private void OnFocusLeft(object? sender, RoutedEventArgs e)
    {
        // While its menu is open, a text keeps its selection, and so do the others.
        if (e.Source is SelectableTextBlock { ContextFlyout.IsOpen: true } or SelectableTextBlock { ContextMenu.IsOpen: true }) return;
        ClearSelection();
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Source is not SelectableTextBlock text || Application.Current?.PlatformSettings?.HotkeyConfiguration is not { } keys || !HasSeveral) return;
        // The text that has the keyboard may have nothing selected itself, when the drag started at its very end.
        if (keys.Copy.Any(k => k.Matches(e))) { e.Handled = true; Copy(); }
        else if (keys.SelectAll.Any(k => k.Matches(e))) ClearExcept(text);
    }

    private void OnCopying(object? sender, RoutedEventArgs e)
    {
        if (e.Handled || !HasSeveral) return;
        e.Handled = true;
        Copy();
    }

    private async void Copy()
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        // Another program can hold the clipboard for a moment.
        try { await clipboard.SetTextAsync(SelectedText); } catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or TimeoutException) { }
    }
}
