using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TauSharp.Desktop.ViewModels;

namespace TauSharp.Desktop.Views;

public sealed partial class ExtensionPageView : UserControl
{
    private ExtensionPageViewModel? _page;
    /// <summary>The field that had the keyboard last.</summary>
    private FieldRow? _last;

    public ExtensionPageView()
    {
        InitializeComponent();
        AddHandler(GotFocusEvent, (_, e) => _last = (e.Source as Control)?.DataContext as FieldRow);
        AddHandler(LostFocusEvent, (_, e) => { if (e.Source is TextBox { DataContext: DraftRow row }) row.Commit(); });
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_page == DataContext) return;
        if (_page is not null) _page.Loaded -= KeepFocus;
        if ((_page = DataContext as ExtensionPageViewModel) is not null) _page.Loaded += KeepFocus;
        _last = null;
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None || e.Source is not TextBox { AcceptsReturn: false, DataContext: DraftRow row }) return;
        row.Commit();
        e.Handled = true;
    }

    /// <summary>What had the keyboard is gone, such as the button that removed a key: it goes to the same field, or to the list of pages.</summary>
    private void KeepFocus() => Dispatcher.UIThread.Post(() =>
    {
        if (_last is null || !IsEffectivelyVisible || TopLevel.GetTopLevel(this) is not MainWindow { HasLayer: false, HasLostFocus: true }) return;
        if (this.GetVisualDescendants().OfType<InputElement>().FirstOrDefault(c => c.Focusable && c.IsEffectivelyVisible && c.IsEffectivelyEnabled && c.DataContext == _last) is { } field) field.Focus(NavigationMethod.Tab);
        else this.FindAncestorOfType<SettingsView>()?.FocusSection();
    }, DispatcherPriority.Background);
}
