using Avalonia;
using Avalonia.iOS;
using Foundation;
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
}
