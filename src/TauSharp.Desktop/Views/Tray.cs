using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;

namespace TauSharp.Desktop.Views;

/// <summary>The icon next to the clock, or in the menu bar of macOS, while the app may stay there without a window.</summary>
internal sealed class Tray
{
    private readonly MainWindow _window;
    private readonly MainViewModel _main;
    private readonly TrayIcon _icon = new() { ToolTipText = "TauSharp", IsVisible = false };
    private readonly WindowIcon _plain, _marked;
    private RunningApp? _running;

    public Tray(Application app, MainWindow window)
    {
        (_window, _main) = (window, (MainViewModel)window.DataContext!);
        using (var file = AssetLoader.Open(new("avares://tausharp-desktop/Assets/tausharp.png")))
        {
            using var picture = new Bitmap(file);
            (_plain, _marked) = (Draw(picture, false), Draw(picture, true));
        }
        var open = new NativeMenuItem("Open TauSharp");
        open.Click += (_, _) => window.Reveal();
        var quit = new NativeMenuItem("Quit TauSharp");
        quit.Click += (_, _) => window.Quit();
        _icon.Icon = _plain;
        _icon.Menu = new() { open, new NativeMenuItemSeparator(), quit };
        _icon.Clicked += (_, _) => window.Reveal();
        // The application removes these icons when it ends.
        TrayIcon.SetIcons(app, [_icon]);
        _icon.IsVisible = _main.State.KeepInTray;
        _main.Settings.PropertyChanged += OnSetting;
        _main.AttentionRequested += (session, what) => { if (window.InTray) Show(_marked, $"{session.Title} {what}"); };
        window.InTrayChanged += OnInTray;
    }

    private void OnSetting(object? sender, PropertyChangedEventArgs e) { if (e.PropertyName == nameof(SettingsViewModel.KeepInTray)) _icon.IsVisible = _main.State.KeepInTray; }

    private void OnInTray()
    {
        Show(_plain, "TauSharp");
        _running?.Dispose();
        // A second start would otherwise open another window next to the hidden one.
        _running = _window.InTray ? RunningApp.Listen(_main.State.Path!, folder => Avalonia.Threading.Dispatcher.UIThread.Post(() => _window.Reveal(folder)), _main.Log) : null;
    }

    private void Show(WindowIcon icon, string text) => (_icon.Icon, _icon.ToolTipText) = (icon, text.Length > 120 ? text[..119] + "…" : text);

    /// <summary>The app's icon, with a dot when something waits for the user.</summary>
    private static WindowIcon Draw(Bitmap picture, bool marked)
    {
        const int Size = 64;
        using var drawn = new RenderTargetBitmap(new PixelSize(Size, Size));
        using (var context = drawn.CreateDrawingContext())
        {
            using (context.PushRenderOptions(new() { BitmapInterpolationMode = BitmapInterpolationMode.HighQuality })) context.DrawImage(picture, new Rect(0, 0, Size, Size));
            if (marked) context.DrawEllipse(new SolidColorBrush(Color.Parse("#E5322D")), new Pen(Brushes.White, 5), new Point(46, 46), 15, 15);
        }
        return new(drawn);
    }
}
