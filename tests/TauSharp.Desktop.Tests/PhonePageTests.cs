using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;
using TauSharp.Remote;

namespace TauSharp.Desktop.Tests;

public sealed class PhonePageTests
{
    [Theory, InlineData(AppTheme.Light), InlineData(AppTheme.Dark)]
    public Task A_phone_is_added_and_removed_with_the_keyboard(AppTheme theme) => TestApp.Run(async () =>
    {
        await using var d = new Desk(theme: theme);
        d.Main.ShowSettingsCommand.Execute(null);
        d.Main.Settings.ShowCommand.Execute(SettingsSection.Phone);
        var page = d.Main.Settings.Phone;
        void Press(PhysicalKey key) { d.Window.KeyPressQwerty(key, RawInputModifiers.None); d.Window.KeyReleaseQwerty(key, RawInputModifiers.None); }
        async Task PressOn(string text)
        {
            Button? Find() => d.Window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => b.IsEffectivelyVisible && b.Content as string == text);
            await d.Until(() => Find() is not null, text);
            Assert.True(Find()!.Focusable && Find()!.Focus());
            Press(PhysicalKey.Enter);
        }

        Assert.False(page.IsOn);
        Assert.False(File.Exists(Path.Combine(d.Harness.AgentDir, "phone.json")));
        var power = await d.FindAsync<ToggleSwitch>("PhoneSwitch");
        await d.ShotAsync($"phone-off-{theme}");
        string? opened = null;
        d.Main.UrlRequested += url => opened = url;
        await PressOn("Get the app for iPhone or Android");
        Assert.EndsWith("/docs/phone.md", opened);
        power.Focus();
        Press(PhysicalKey.Space);
        // The first phone is the reason to turn it on, so its code comes at once.
        await d.Until(() => page is { IsOn: true, HasCode: true }, "the code");
        await d.ShotAsync($"phone-code-{theme}");
        await PressOn("Copy as link");
        string? copied = null;
        await d.Until(() => (copied = d.Window.Clipboard!.TryGetTextAsync().Result) is not null, "the copied link");
        var link = PairingLink.Parse(copied)!;

        var (client, _) = await Task.Run(() => RemoteClient.PairAsync(link with { Hosts = ["127.0.0.1"] }, "My iPhone"));
        await d.Until(() => page is { HasCode: false, Phones: [{ IsConnected: true, Name: "My iPhone" }] }, "the phone in the list");
        await d.ShotAsync($"phone-added-{theme}");
        await client.DisposeAsync();
        await d.Until(() => page.Phones is [{ IsConnected: false }], "the phone to leave");
        await PressOn("Remove");
        await d.Until(() => !page.HasPhones, "the phone to be removed");
        await PressOn("Add a phone");
        Assert.True(page.HasCode);
        power.Focus();
        Press(PhysicalKey.Space);
        await d.Until(() => page is { IsOn: false, HasCode: false }, "it to turn off");
        await Assert.ThrowsAsync<UnreachableException>(() => Task.Run(() => RemoteClient.PairAsync(link with { Hosts = ["127.0.0.1"] }, "Late")));
    });
}
