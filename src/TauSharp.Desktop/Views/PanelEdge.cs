using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Media;
using TauSharp.Desktop.ViewModels;

namespace TauSharp.Desktop.Views;

/// <summary>The inner edge of the sidebar or the side panel. Dragging it, or the arrow keys, change the width, and a double click resets it.</summary>
public sealed class PanelEdge : Control
{
    private const double KeyStep = 16;
    private (double X, double Width)? _drag;
    private IInputElement? _focusedBefore;

    public PanelEdge()
    {
        (Width, Margin, Focusable) = (8, new Thickness(-2, 0, 0, 0), true);
        Cursor = new Cursor(StandardCursorType.SizeWestEast);
        // The top of the sidebar is part of the title bar, which would move the window instead.
        WindowDecorationProperties.SetElementRole(this, WindowDecorationsElementRole.User);
        ToolTip.SetTip(this, "Drag to resize, double-click to reset");
        ToolTip.SetShowDelay(this, 800);
    }

    /// <summary>This is the edge of the side panel, not of the sidebar.</summary>
    public bool IsRight { get; set; }

    private MainViewModel Main => (MainViewModel)DataContext!;
    private double Current => IsRight ? Main.PanelWidth : Main.SidebarWidth;
    private void Resize(double? width) { if (IsRight) Main.ResizePanel(width); else Main.ResizeSidebar(width); }
    // The edge moves with the panel, so positions are measured in the window.
    private double X(PointerEventArgs e) => e.GetPosition(TopLevel.GetTopLevel(this)).X;

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        // The press has taken the keyboard. The message box keeps it, so that typing can go on after a drag.
        _focusedBefore?.Focus();
        _focusedBefore = null;
        if (e.ClickCount == 2) { Resize(null); Main.State.Save(); return; }
        _drag = (X(e), Current);
        e.Pointer.Capture(this);
        InvalidateVisual();
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        _focusedBefore = e.NavigationMethod == NavigationMethod.Pointer ? e.OldFocusedElement : null;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_drag is not { } start) return;
        var moved = X(e) - start.X;
        // A click that does not move must not turn the automatic width into a chosen one.
        if (moved == 0 && Current == start.Width) return;
        Resize(start.Width + (IsRight ? -moved : moved));
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e) { base.OnPointerReleased(e); EndDrag(); }
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e) { base.OnPointerCaptureLost(e); EndDrag(); }

    private void EndDrag()
    {
        if (_drag is null) return;
        _drag = null;
        Main.State.Save();
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Left or Key.Right)) return;
        Resize(Current + (e.Key == Key.Right != IsRight ? KeyStep : -KeyStep));
        Main.State.Save();
        e.Handled = true;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsPointerOverProperty || change.Property == IsFocusedProperty) InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        // Something must be drawn for the pointer to hit.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        if ((_drag is not null || IsPointerOver || IsFocused) && this.TryFindResource("LineStrong", ActualThemeVariant, out var brush))
            context.FillRectangle((IBrush)brush!, new Rect(1, 0, 2, Bounds.Height));
    }
}
