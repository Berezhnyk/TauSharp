using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;
using TauSharp.Desktop.Views;

namespace TauSharp.Desktop;

public sealed class App : Application
{
    /// <summary>Folder given on the command line, to open right away.</summary>
    public static string? StartFolder { get; set; }

    private Tray? _tray;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var harness = new Harness();
            harness.Log.CaptureCrashes();
            harness.Log.Write(CodingAgent.LogKind.App, CodingAgent.LogLevel.Info, $"TauSharp {CodingAgent.AppPaths.Version} started", RuntimeInformation.OSDescription);
            var window = Create(harness, DesktopState.Load(harness.AgentDir));
            desktop.MainWindow = window;
            _tray = new(this, window);
            // A click on the app in the dock of macOS.
            if (this.TryGetFeature<IActivatableLifetime>() is { } activation) activation.Activated += (_, e) => { if (e.Kind == ActivationKind.Reopen) window.Reveal(); };
            if (StartFolder is { } folder) 
            {
                async void Open(object? sender, EventArgs e) { window.Opened -= Open; await ((MainViewModel)window.DataContext!).NewSessionAsync(folder); }
                window.Opened += Open;
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    public static MainWindow Create(IHarness harness, DesktopState state)
    {
        var main = new MainViewModel(harness, state);
        void Appearance() => Apply(state.Theme, state.TextSize);
        main.Settings.AppearanceChanged += Appearance;
        Appearance();
        return new MainWindow { DataContext = main };
    }

    public static void Apply(AppTheme theme, TextSize size)
    {
        var app = Current!;
        app.RequestedThemeVariant = theme switch { AppTheme.Light => ThemeVariant.Light, AppTheme.Dark => ThemeVariant.Dark, _ => ThemeVariant.Default };
        var scale = size switch { TextSize.Small => 0.92, TextSize.Large => 1.15, _ => 1.0 };
        foreach (var (key, value) in new[] { ("TextSmall", 12.5), ("TextUi", 14), ("TextBody", 15), ("TextHeading", 18), ("TextTitle", 28), ("TextCode", 13) })
            app.Resources[key] = Math.Round(value * scale * 2) / 2;
    }
}
