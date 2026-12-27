using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;

namespace TauSharp.Mobile.Droid;

[Application]
public sealed class PhoneApplication(IntPtr reference, JniHandleOwnership transfer) : AvaloniaAndroidApplication<App>(reference, transfer)
{
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        App.Platform = new AndroidPhone(this);
        return base.CustomizeAppBuilder(builder);
    }
}

/// <summary>The app's only screen. Android can end it and start another one while the app goes on.</summary>
[Activity(MainLauncher = true, Exported = true, LaunchMode = LaunchMode.SingleTask, WindowSoftInputMode = Android.Views.SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.UiMode | ConfigChanges.Density | ConfigChanges.FontScale | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.Navigation)]
// The camera opens the QR code of the computer with this.
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable], DataScheme = "tausharp", DataHost = "pair")]
public sealed class MainActivity : AvaloniaMainActivity
{
    private const int AskNetwork = 1;
    private static TaskCompletionSource? _answer;
    /// <summary>The screen that is there now, for what only a screen can do.</summary>
    public static MainActivity? Current { get; private set; }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        // Android repeats the link that started the app when someone comes back to it from the list of recent apps. The code was used then.
        if (savedInstanceState is not null || Intent?.Flags.HasFlag(ActivityFlags.LaunchedFromHistory) == true) Intent?.SetData(null);
        Current = this;
        base.OnCreate(savedInstanceState);
    }

    protected override void OnStart()
    {
        base.OnStart();
        // Avalonia tells only the screen before this one.
        (Avalonia.Application.Current as App)?.Resume();
    }

    protected override void OnDestroy()
    {
        if (Current == this) { Current = null; _answer?.TrySetResult(); }
        base.OnDestroy();
    }

    /// <summary>Ends when the user has answered. Android asks nothing when the answer is known.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("android37.0")]
    public Task AskForNetworkAsync()
    {
        _answer?.TrySetResult();
        _answer = new();
        RequestPermissions([Android.Manifest.Permission.AccessLocalNetwork], AskNetwork);
        return _answer.Task;
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == AskNetwork) _answer?.TrySetResult();
    }
}
