using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TauSharp.CodingAgent;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;
using TauSharp.Ui;

namespace TauSharp.Desktop.Views;

/// <summary>Shows a file in place of the conversation. The arrow keys go through the other files of the same answer.</summary>
public sealed partial class FileViewer : UserControl
{
    private const int MaxText = 200_000;
    private const long MaxDocument = 300_000_000;
    private FileViewerViewModel? _model;
    private int _run;

    public FileViewer()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
    }

    private MainViewModel? Main => TopLevel.GetTopLevel(this)?.DataContext as MainViewModel;
    private ZoomView? Zoom => Body.Content as ZoomView;
    /// <summary>What is on screen, or null while it loads.</summary>
    internal object? Shown => Busy.IsVisible ? null : Failure.IsVisible ? FailureText.Text : Body.Content;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // The window buttons lie over a corner of the bar.
        if (OperatingSystem.IsMacOS()) CloseViewer.Margin = new(80, 0, 0, 0); else Tools.Margin = new(0, 0, 148, 0);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_model is not null) _model.PropertyChanged -= OnModel;
        _model = DataContext as FileViewerViewModel;
        if (_model is not null) _model.PropertyChanged += OnModel;
        _ = LoadAsync();
    }

    private void OnModel(object? sender, PropertyChangedEventArgs e) { if (e.PropertyName == nameof(FileViewerViewModel.Index)) _ = LoadAsync(); }

    private async Task LoadAsync()
    {
        var run = ++_run;
        // Takes the old view out, which ends its video and frees its document.
        Body.Content = null;
        Note.IsVisible = Failure.IsVisible = ZoomTools.IsVisible = Busy.IsVisible = false;
        PageText.Text = "";
        if (_model?.Current is not { } file) return;
        Dispatcher.UIThread.Post(() => { if (run == _run && !IsKeyboardFocusWithin) Focus(); }, DispatcherPriority.Loaded);
        Busy.IsVisible = true;
        try
        {
            var view = await OpenAsync(file);
            if (run != _run) return;
            Show(view);
        }
        // Files come from anywhere, and each format fails in its own ways.
        catch (Exception e)
        {
            if (run != _run) return;
            Fail(e is FileNotFoundException or DirectoryNotFoundException ? "This file no longer exists. It was moved, renamed or deleted."
                : e is InvalidDataException or IOException or UnauthorizedAccessException ? e.Message : "This file is damaged, or it has something in it that TauSharp can't show.", e is not (FileNotFoundException or DirectoryNotFoundException));
        }
        finally { if (run == _run) Busy.IsVisible = Body.Content is WebPane { IsReady: false }; }
    }

    private void Show(Control view)
    {
        Body.Content = view;
        Back.Classes.Set("desk", view is ZoomView);
        if (view is ZoomView zoom)
        {
            ZoomTools.IsVisible = true;
            void Update() { ZoomText.Content = $"{zoom.Zoom * 100:0}%"; if (zoom is PdfView pdf) PageText.Text = $"Page {pdf.Page} of {pdf.PageCount}"; }
            zoom.ZoomChanged += Update;
            if (zoom is PdfView) zoom.AddHandler(ScrollViewer.ScrollChangedEvent, (_, _) => Update());
        }
        Dispatcher.UIThread.Post(() => { if (Body.Content != view) return; if (view is SheetView table) table.TakeFocus(); else if (view is WebPane web) web.TakeFocus(); }, DispatcherPriority.Loaded);
    }

    private void Fail(string text, bool canLaunch)
    {
        Body.Content = null;
        Busy.IsVisible = false;
        FailureText.Text = text;
        FailureOpen.Opacity = canLaunch ? 1 : 0;
        FailureOpen.IsEnabled = canLaunch;
        Failure.IsVisible = true;
        if (canLaunch && FailureOpen.IsVisible) Dispatcher.UIThread.Post(() => FailureOpen.Focus(), DispatcherPriority.Loaded);
    }

    private void Tell(string note) { NoteText.Text = note; Note.IsVisible = true; }

    private async Task<Control> OpenAsync(ResultFile file)
    {
        var path = await Task.Run(file.Locate);
        if (!File.Exists(path)) throw new FileNotFoundException();
        switch (file.Kind)
        {
            case FileKind.Picture: return await PictureView.OpenAsync(await ReadAsync(path));
            case FileKind.Pdf: return await PdfView.OpenAsync(await ReadAsync(path));
            case FileKind.Word or FileKind.Slides:
                var document = await DocumentView.OpenAsync(await ReadAsync(path), file.Kind);
                Tell(document.Children.Count >= OfficeFile.MaxParts ? "The beginning of this document, without its layout. Open it in its own program for the rest."
                    : "Text, tables and pictures without the exact layout. For that, open it in its own program.");
                return Page(document);
            case FileKind.Sheet:
                var data = await ReadAsync(path);
                return new SheetView(await Task.Run(() => OfficeFile.ReadSheets(new MemoryStream(data))));
            case FileKind.Table:
                return new SheetView([await Task.Run(() => { using var r = new StreamReader(Open(path)); return OfficeFile.ReadCsv(r, path.EndsWith(".tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : null); })]);
            case FileKind.Markdown: return Page(new MarkdownView { Text = await ReadTextAsync(path) });
            case FileKind.Video or FileKind.Sound or FileKind.Drawing or FileKind.WebPage when WebPane.IsAvailable:
                var web = new WebPane(path, file.Kind, Path.Combine(Main!.Settings.AgentDir, "webview"));
                web.Ready += () => { if (Body.Content == web) Busy.IsVisible = false; };
                web.CloseRequested += () => Main?.CloseViewerCommand.Execute(null);
                web.UrlRequested += url => Main?.OpenUrl(url);
                web.Failed += () => { if (Body.Content == web) Fail("This format can't be played here.", true); };
                return web;
            case FileKind.Drawing or FileKind.WebPage:
                var source = await ReadTextAsync(path);
                Tell("This is the source, because this computer has no web view. To see the page, open it in your browser.");
                return Page(new CodeView { Language = "html", Code = source }, true);
            case FileKind.Video or FileKind.Sound:
                throw new InvalidDataException(OperatingSystem.IsWindows() ? "Playing this here needs Microsoft's WebView2 Runtime, which this computer does not have." : "Playing this here needs WebKitGTK 4.1, which this computer does not have.");
            case FileKind.Other: throw new InvalidDataException("TauSharp can't show this format.");
            default: return Page(new CodeView { Language = Path.GetExtension(path).TrimStart('.'), Code = await ReadTextAsync(path) }, true);
        }
    }

    private static ScrollViewer Page(Control content, bool isWide = false)
    {
        content.Margin = new(32, 16, 32, 32);
        content.MaxWidth = isWide ? 1200 : 780;
        return new() { Content = new SelectionArea { Child = content }, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = true };
    }

    // The agent may still write to it.
    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, true);

    private static async Task<byte[]> ReadAsync(string path)
    {
        await using var s = Open(path);
        if (s.Length > MaxDocument) throw new InvalidDataException("This file is too large to show here.");
        using var copy = new MemoryStream((int)s.Length);
        await s.CopyToAsync(copy);
        return copy.ToArray();
    }

    private async Task<string> ReadTextAsync(string path)
    {
        using var reader = new StreamReader(Open(path));
        var buffer = new char[MaxText + 1];
        var n = await reader.ReadBlockAsync(buffer);
        if (buffer.AsSpan(0, Math.Min(n, 8000)).Contains('\0')) throw new InvalidDataException("This is not a text file, and TauSharp can't show its format.");
        if (n > MaxText) Tell("The beginning of this file. It is too long to show all of it here.");
        return new(buffer, 0, Math.Min(n, MaxText));
    }

    // ---- Keyboard ----

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (_model is not { } model || e.Source is Visual v && (v.FindAncestorOfType<ComboBox>(true) is { } box && (box.IsDropDownOpen || e.Key is Key.Up or Key.Down)) || e.Source is NativeWebView) return;
        var command = e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta;
        if (e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift) && !command) return;
        var onButton = (e.Source as Visual)?.FindAncestorOfType<Button>(true) is not null;
        switch (e.Key)
        {
            case Key.OemPlus or Key.Add when Zoom is { } z: z.ZoomBy(1.25); break;
            case Key.OemMinus or Key.Subtract when Zoom is { } z: z.ZoomBy(0.8); break;
            case Key.D0 or Key.NumPad0 when Zoom is { } z: z.Fit(); break;
            case Key.D1 or Key.NumPad1 when Zoom is { } z: z.ActualSize(); break;
            case Key.Space when onButton: return;
            // A picture that is larger than the window moves first.
            case Key.Left or Key.Right or Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End or Key.Space when !command && Zoom?.ScrollBy(e.Key) == true: break;
            case Key.Left when !command && model.HasSeveral && Body.Content is not SheetView: model.PreviousCommand.Execute(null); break;
            case Key.Right when !command && model.HasSeveral && Body.Content is not SheetView: model.NextCommand.Execute(null); break;
            case Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End or Key.Space when !command && Body.Content is ScrollViewer page: Scroll(page, e.Key); break;
            default: return;
        }
        e.Handled = true;
    }

    private static void Scroll(ScrollViewer page, Key key)
    {
        switch (key)
        {
            case Key.Up: page.Offset -= new Vector(0, 60); break;
            case Key.Down: page.Offset += new Vector(0, 60); break;
            case Key.PageUp: page.PageUp(); break;
            case Key.PageDown or Key.Space: page.PageDown(); break;
            case Key.Home: page.ScrollToHome(); break;
            case Key.End: page.ScrollToEnd(); break;
        }
    }

    // ---- Buttons ----

    private void OnZoomIn(object? sender, RoutedEventArgs e) => Zoom?.ZoomBy(1.25);
    private void OnZoomOut(object? sender, RoutedEventArgs e) => Zoom?.ZoomBy(0.8);
    private void OnFit(object? sender, RoutedEventArgs e) => Zoom?.Fit();

    private async void OnLaunch(object? sender, RoutedEventArgs e)
    {
        if (_model is not { CanLaunch: true, Current: { } file } || TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            if (await top.StorageProvider.TryGetFileFromPathAsync(await Task.Run(file.Locate)) is { } found && await top.Launcher.LaunchFileAsync(found)) return;
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { /* Said below. */ }
        Tell("No program opens this file. Use “Show in folder” instead.");
    }

    private async void OnShowInFolder(object? sender, RoutedEventArgs e)
    {
        if (_model?.Current is not { } file || TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            if (await top.StorageProvider.TryGetFolderFromPathAsync(Path.GetDirectoryName(await Task.Run(file.Locate))!) is { } folder && await top.Launcher.LaunchFileAsync(folder)) return;
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { /* Said below. */ }
        Tell("The folder could not be opened.");
    }
}
