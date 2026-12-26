using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TauSharp.Desktop.ViewModels;

namespace TauSharp.Desktop.Views;

public sealed partial class McpView : UserControl
{
    private McpViewModel? _page;
    /// <summary>The server that had the keyboard last.</summary>
    private McpServerRow? _last;

    public McpView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        AddHandler(GotFocusEvent, (_, e) => { if (_page?.Form is null) _last = (e.Source as Visual)?.GetSelfAndVisualAncestors().OfType<Control>().Select(c => c.DataContext).OfType<McpServerRow>().FirstOrDefault(); });
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_page == DataContext) return;
        if (_page is not null) { _page.PropertyChanged -= OnPage; _page.Rearranged -= KeepFocus; }
        if ((_page = DataContext as McpViewModel) is not null) { _page.PropertyChanged += OnPage; _page.Rearranged += KeepFocus; }
    }

    private void OnPage(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(McpViewModel.Form)) return;
        if (_page!.Form is not null) Dispatcher.UIThread.Post(() => { this.FindAncestorOfType<ScrollViewer>()?.ScrollToHome(); FocusForm(); }, DispatcherPriority.Loaded);
        else KeepFocus();
    }

    private void FocusForm() => FormArea.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(b => b.IsEffectivelyVisible)?.Focus();

    /// <summary>What had the keyboard is gone: it goes to the server where it was, or to the button that adds one.</summary>
    private void KeepFocus() => Dispatcher.UIThread.Post(() =>
    {
        if (!IsEffectivelyVisible || _page?.Form is not null || TopLevel.GetTopLevel(this) is not MainWindow { HasLayer: false, HasLostFocus: true }) return;
        var row = this.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("row") && _last is not null && b.DataContext == _last);
        (row ?? AddServer).Focus(NavigationMethod.Tab);
    }, DispatcherPriority.Background);

    /// <summary>Enter saves from a box with one line.</summary>
    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None || _page?.Form is not { } form || e.Source is not TextBox { AcceptsReturn: false }) return;
        form.SaveCommand.Execute(null);
        e.Handled = true;
    }
}
