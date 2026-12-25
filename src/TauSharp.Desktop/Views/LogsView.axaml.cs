using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using TauSharp.Desktop.ViewModels;

namespace TauSharp.Desktop.Views;

public sealed partial class LogsView : UserControl
{
    public LogsView() => InitializeComponent();

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        // A test has set its own way to save already.
        if (DataContext is LogsViewModel logs) logs.OpenExport ??= SaveAsync;
    }

    private async Task<Stream?> SaveAsync(string name)
    {
        var file = await TopLevel.GetTopLevel(this)!.StorageProvider.SaveFilePickerAsync(new()
        {
            Title = "Export logs", SuggestedFileName = name, DefaultExtension = "txt", FileTypeChoices = [new("Text file") { Patterns = ["*.txt"], MimeTypes = ["text/plain"], AppleUniformTypeIdentifiers = ["public.plain-text"] }],
        });
        return file is null ? null : await file.OpenWriteAsync();
    }

    private async void OnOpenFolder(object? sender, RoutedEventArgs e)
    {
        var top = TopLevel.GetTopLevel(this)!;
        var dir = ((LogsViewModel)DataContext!).Directory;
        Directory.CreateDirectory(dir);
        if (await top.StorageProvider.TryGetFolderFromPathAsync(dir) is { } folder) await top.Launcher.LaunchFileAsync(folder);
    }
}
