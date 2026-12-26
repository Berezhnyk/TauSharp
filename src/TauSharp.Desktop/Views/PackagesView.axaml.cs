using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using TauSharp.Desktop.ViewModels;

namespace TauSharp.Desktop.Views;

public sealed partial class PackagesView : UserControl
{
    private PackagesViewModel? _page;

    public PackagesView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_page == DataContext) return;
        if (_page is not null) { _page.PropertyChanged -= OnPage; _page.Rearranged -= KeepFocus; }
        if ((_page = DataContext as PackagesViewModel) is not null) { _page.PropertyChanged += OnPage; _page.Rearranged += KeepFocus; }
    }

    private void OnPage(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PackagesViewModel.IsFinding) && _page!.IsFinding) Dispatcher.UIThread.Post(() => { if (TopLevel.GetTopLevel(this) is MainWindow { HasLayer: false }) Search.Focus(); }, DispatcherPriority.Loaded);
    }

    /// <summary>The row that had the keyboard is gone.</summary>
    private void KeepFocus() => Dispatcher.UIThread.Post(() =>
    {
        if (IsEffectivelyVisible && TopLevel.GetTopLevel(this) is MainWindow { HasLayer: false, HasLostFocus: true }) (_page!.IsFinding ? ShowFind : ShowInstalled).Focus(NavigationMethod.Tab);
    }, DispatcherPriority.Background);

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e is not { Key: Key.Enter, KeyModifiers: KeyModifiers.None } || e.Source != OtherBox) return;
        _page?.InstallOtherCommand.Execute(null);
        e.Handled = true;
    }
}
