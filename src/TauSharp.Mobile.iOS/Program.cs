using Avalonia;
using Avalonia.iOS;
using Foundation;
using QuickLook;
using Security;
using TauSharp.Mobile;
using UIKit;

UIApplication.Main(args, null, typeof(AppDelegate));

[Register("AppDelegate")]
public sealed class AppDelegate : AvaloniaAppDelegate<App>
{
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        App.Platform = new IPhone();
#if OPEN_TEST_LINK
        if (Environment.GetEnvironmentVariable("TAUSHARP_LINK") is { Length: > 0 } link)
            NSTimer.CreateScheduledTimer(4, _ =>
            {
                var app = (TauSharp.Mobile.ViewModels.AppViewModel)((Avalonia.Controls.ApplicationLifetimes.ISingleViewApplicationLifetime)Application.Current!.ApplicationLifetime!).MainView!.DataContext!;
                app.OpenLink(link);
                app.PairCommand.Execute(null);
            });
        // Opens the first conversation and a file of its answer.
        if (Environment.GetEnvironmentVariable("TAUSHARP_FILE") is { Length: > 0 } file)
            NSTimer.CreateRepeatingScheduledTimer(1, timer =>
            {
                var app = (TauSharp.Mobile.ViewModels.AppViewModel)((Avalonia.Controls.ApplicationLifetimes.ISingleViewApplicationLifetime)Application.Current!.ApplicationLifetime!).MainView!.DataContext!;
                if (app.IsHome) app.Home.Recent.FirstOrDefault()?.Open.Execute(null);
                if (app.Conversation.Items.OfType<TauSharp.Mobile.ViewModels.FilesItem>().SelectMany(f => f.Cards).FirstOrDefault(c => c.Name == file) is not { } card) return;
                timer.Invalidate();
                card.OpenCommand.Execute(null);
            });
#endif
        return base.CustomizeAppBuilder(builder);
    }
}

internal sealed class IPhone : IPhonePlatform
{
    /// <summary>iOS gives the user's own name for the phone only to apps with a special permission, and "iPhone" to others.</summary>
    public string Name => UIDevice.CurrentDevice.Name;

    private static SecRecord Place() => new(SecKind.GenericPassword) { Service = "TauSharp", Account = "computer" };

    public string? Load()
    {
        using var place = Place();
        using var data = SecKeyChain.QueryAsData(place);
        return data is null ? null : NSString.FromData(data, NSStringEncoding.UTF8)?.ToString();
    }

    /// <summary>The key of the computer stays in the keychain of this phone and out of backups for other devices.</summary>
    public void Save(string? secret)
    {
        using var place = Place();
        SecKeyChain.Remove(place);
        if (secret is null) return;
        place.ValueData = NSData.FromString(secret, NSStringEncoding.UTF8);
        place.Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly;
        if (SecKeyChain.Add(place) is not SecStatusCode.Success and var problem) Console.WriteLine($"The keychain refused the computer: {problem}");
    }

    public string FileFolder => Path.Combine(Path.GetTempPath(), "files");

    /// <summary>The system's preview knows pictures, videos, sounds, PDF and Office files. For anything else it shows the name, and its share button gives the file to an app that can open it.</summary>
    public void Show(string path)
    {
        var top = UIApplication.SharedApplication.ConnectedScenes.OfType<UIWindowScene>().SelectMany(s => s.Windows).FirstOrDefault(w => w.IsKeyWindow)?.RootViewController;
        while (top?.PresentedViewController is { } above) top = above;
        // One at a time: a second tap can arrive while the first file opens.
        if (top is null or QLPreviewController) return;
        _shown = new(path);
        top.PresentViewController(new QLPreviewController { DataSource = _shown }, true, null);
    }

    /// <summary>The preview does not keep it alive by itself.</summary>
    private OneFile? _shown;

    private sealed class OneFile(string path) : QLPreviewControllerDataSource
    {
        private readonly Item _item = new(path);
        public override nint PreviewItemCount(QLPreviewController controller) => 1;
        public override IQLPreviewItem GetPreviewItem(QLPreviewController controller, nint index) => _item;
    }

    private sealed class Item(string path) : QLPreviewItem
    {
        private readonly NSUrl _url = NSUrl.CreateFileUrl(path, null);
        public override NSUrl PreviewItemUrl => _url;
        public override string PreviewItemTitle => Path.GetFileName(path);
    }
}
