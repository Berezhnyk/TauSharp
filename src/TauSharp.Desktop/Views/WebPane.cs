using System.Net;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using TauSharp.Desktop.Hosting;

namespace TauSharp.Desktop.Views;

/// <summary>
/// Shows videos, sounds, drawings and web pages with the browser engine that the system has: WebView2 on Windows, WebKit elsewhere.
/// It lies above everything that the window draws itself, so nothing may overlap it.
/// </summary>
public sealed partial class WebPane : UserControl
{
    private const string EscapeCloses = "addEventListener('keydown',e=>{if(e.key==='Escape'&&!document.fullscreenElement)invokeCSharpAction('close')});";
    private readonly NativeWebView _web;
    private readonly Uri _page;
    private readonly string? _ownPage;

    private static WebViewAdapterType Engine => OperatingSystem.IsWindows() ? WebViewAdapterType.WebView2 : OperatingSystem.IsMacOS() ? WebViewAdapterType.WkWebView : WebViewAdapterType.WebKitGtk;
    private static bool? _isAvailable;
    /// <summary>Whether this computer has the browser engine. Windows 11 always does, and Linux needs WebKitGTK.</summary>
    public static bool IsAvailable { get => _isAvailable ??= WebViewAdapterInfo.GetAdapterInfo(Engine).IsInstalled; internal set => _isAvailable = value; }

    /// <summary>The engine has something to show. Its first start takes a moment.</summary>
    public bool IsReady { get; private set; }
    public event Action? Ready;
    public event Action? CloseRequested;
    /// <summary>The engine cannot play the file.</summary>
    public event Action? Failed;
    public event Action<string>? UrlRequested;

    /// <param name="dataFolder">Where the engine keeps its files. By default WebView2 puts them next to the program.</param>
    public WebPane(string file, FileKind kind, string dataFolder)
    {
        var target = new Uri(file).AbsoluteUri;
        if (kind != FileKind.WebPage) File.WriteAllText(_ownPage = Path.Combine(ResultFiles.Scratch, Guid.NewGuid().ToString("N") + ".html"), PageFor(kind, target, Path.GetFileName(file)));
        _page = new(_ownPage is null ? target : new Uri(_ownPage).AbsoluteUri);
        _web = new() { AdapterPreference = [Engine], Background = kind == FileKind.WebPage || kind == FileKind.Drawing ? Brushes.White : Brushes.Black };
        _web.EnvironmentRequested += (_, e) =>
        {
            switch (e)
            {
                case WindowsWebView2EnvironmentRequestedEventArgs w: (w.UserDataFolder, w.IsInPrivateModeEnabled, w.AdditionalBrowserArguments) = (dataFolder, true, "--autoplay-policy=no-user-gesture-required"); break;
                case GtkWebViewEnvironmentRequestedEventArgs g: g.EphemeralDataManager = true; break;
                case AppleWKWebViewEnvironmentRequestedEventArgs a: a.NonPersistentDataStore = true; break;
            }
        };
        _web.NavigationStarted += OnNavigation;
        _web.NewWindowRequested += (_, e) => { e.Handled = true; Leave(e.Request); };
        // A page of the agent does not know the app, so it gets the key that closes the viewer.
        _web.NavigationCompleted += async (_, _) => { IsReady = true; Ready?.Invoke(); if (_ownPage is null) try { await _web.InvokeScript(EscapeCloses); } catch (Exception) { /* The close button still works. */ } };
        _web.WebMessageReceived += (_, e) => { if (e.Body == "close") CloseRequested?.Invoke(); else if (e.Body == "failed" && _ownPage is not null) Failed?.Invoke(); };
        _web.Source = _page;
        Content = _web;
    }

    private static string PageFor(FileKind kind, string source, string name)
    {
        var (src, title) = (WebUtility.HtmlEncode(source), WebUtility.HtmlEncode(name));
        const string failed = "onerror=\"invokeCSharpAction('failed')\"";
        var element = kind switch
        {
            // As an image, a drawing cannot run scripts or load anything.
            FileKind.Drawing => $"<img alt=\"{title}\" src=\"{src}\" {failed}>",
            FileKind.Sound => $"<audio controls autoplay autofocus src=\"{src}\" {failed}></audio>",
            _ => $"<video controls autoplay autofocus src=\"{src}\" {failed}></video>",
        };
        return $$"""
            <!DOCTYPE html><html><head><meta charset="utf-8"><title>{{title}}</title><style>
            html,body{height:100%;margin:0;background:{{(kind == FileKind.Drawing ? "#fff" : "#000")}}}
            body{display:flex;align-items:center;justify-content:center;overflow:hidden}
            video{width:100%;height:100%;outline:none}img{max-width:94%;max-height:94%;width:94%;height:94%;object-fit:contain}audio{width:min(640px,90%)}
            </style><script>{{EscapeCloses}}</script></head><body>{{element}}</body></html>
            """;
    }

    private void OnNavigation(object? sender, WebViewNavigationStartingEventArgs e)
    {
        if (e.Request is not { } to || to.Scheme == "about" || to.IsFile && to.LocalPath == _page.LocalPath) return;
        e.Cancel = true;
        Leave(to);
    }

    /// <summary>Links go to the browser, where people have their bookmarks and see the address.</summary>
    private void Leave(Uri? to) { if (to?.Scheme is "http" or "https") UrlRequested?.Invoke(to.AbsoluteUri); }

    public void TakeFocus() => _web.Focus();

    private nint _window;
    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        if (OperatingSystem.IsWindows()) _window = TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.Handle ?? 0;
    }

    [LibraryImport("user32.dll")] private static partial nint SetFocus(nint window);

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        base.OnUnloaded(e);
        // The engine has a window of its own. When that goes, Windows gives the keyboard to nobody.
        if (_window != 0) SetFocus(_window);
        try { if (_ownPage is not null) File.Delete(_ownPage); } catch (IOException) { /* Goes with the temporary files. */ }
    }
}
