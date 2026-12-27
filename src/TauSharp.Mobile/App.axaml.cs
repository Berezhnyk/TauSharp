using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using TauSharp.Mobile.ViewModels;
using TauSharp.Mobile.Views;

namespace TauSharp.Mobile;

/// <summary>What the app needs from the phone.</summary>
public interface IPhonePlatform
{
    /// <summary>The name that the computer shows for this phone.</summary>
    string Name { get; }
    /// <summary>The saved computer with its key. It belongs in the system's safe place for secrets.</summary>
    string? Load();
    /// <summary>Null forgets it.</summary>
    void Save(string? secret);
    /// <summary>For copies of files from the computer. The app deletes it when it starts, and the system may do so before.</summary>
    string FileFolder { get; }
    /// <summary>Shows a picture, video or document in front of the app, with a way to save or send it.</summary>
    void Show(string path);
    /// <summary>Saves, sends or prints a file. The iPhone's view of a file does that too.</summary>
    void Share(string path) => Show(path);
    /// <summary>Whether the user lets the app talk to a computer in the same network. iOS does not tell.</summary>
    bool MayUseNetwork => true;
    /// <summary>Asks the user for that, if the system does not do it by itself. Ends with the answer.</summary>
    Task AskForNetworkAsync() => Task.CompletedTask;
}

public sealed class App : Application
{
    /// <summary>Set before the app starts.</summary>
    public static IPhonePlatform? Platform { get; set; }

    private AppViewModel? _app;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (Platform is { } platform)
        {
            var app = _app = new AppViewModel(platform);
            var view = new MainView { DataContext = app };
            // Android can end the screen while the app goes on, and then starts a new one.
            if (ApplicationLifetime is IActivityApplicationLifetime activity) activity.MainViewFactory = () =>
            {
                view.DataContext = null;
                return view = new() { DataContext = app };
            };
            else if (ApplicationLifetime is ISingleViewApplicationLifetime single) single.MainView = view;
            else if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.MainWindow = new Window { Content = view, Width = 390, Height = 844, Title = "TauSharp" };
            if (this.TryGetFeature<IActivatableLifetime>() is { } life)
            {
                life.Activated += (_, e) =>
                {
                    if (e is ProtocolActivatedEventArgs link) app.OpenLink(link.Uri.OriginalString);
                    else if (e.Kind == ActivationKind.Background) app.Resume();
                };
                life.Deactivated += (_, e) => { if (e.Kind == ActivationKind.Background) app.Pause(); };
            }
            app.Start();
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>The app is in front. For a system whose lifetime does not always say so.</summary>
    public void Resume() => _app?.Resume();
}
