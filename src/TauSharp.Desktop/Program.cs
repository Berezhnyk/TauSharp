using Avalonia;

namespace TauSharp.Desktop;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--version"]) { Console.WriteLine(CodingAgent.AppPaths.Version); return 0; }
        Hosting.LoginShell.Apply();
        if (args.FirstOrDefault(a => !a.StartsWith('-')) is { } folder && Directory.Exists(folder)) App.StartFolder = Path.GetFullPath(folder);
        if (Hosting.RunningApp.TryShow(Hosting.DesktopState.PathIn(CodingAgent.AppPaths.DefaultAgentDir), App.StartFolder)) return 0;
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
