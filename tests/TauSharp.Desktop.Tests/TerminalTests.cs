using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Headless;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;

namespace TauSharp.Desktop.Tests;

public sealed class TerminalTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("tausharp-home-").FullName;
    public void Dispose() => Directory.Delete(_home, true);
    private string In(string name) => Path.Combine(_home, name);

    [Theory]
    [InlineData("/bin/zsh", ".zprofile"), InlineData("/bin/bash", ".bash_profile"), InlineData("/opt/homebrew/bin/fish", ".config/fish/conf.d/tausharp.fish")]
    public void One_line_makes_the_commands_known(string shell, string file)
    {
        var commands = new TerminalCommands("/Applications/TauSharp.app/bin", shell, _home);
        Assert.Equal(In(file), commands.Profile);
        Assert.False(commands.IsOn);
        commands.Set(true);
        commands.Set(true);
        Assert.True(commands.IsOn);
        Assert.Single(File.ReadAllLines(In(file)));
        // After a move of the app, its line is replaced.
        var moved = new TerminalCommands("/Users/me/Applications/TauSharp.app/bin", shell, _home);
        Assert.False(moved.IsOn);
        moved.Set(true);
        Assert.Contains("/Users/me/", Assert.Single(File.ReadAllLines(In(file))));
    }

    [Theory, InlineData("a=1\nb=2\n"), InlineData("a=1\nb=2"), InlineData("\n\n"), InlineData("")]
    public void Turning_it_off_leaves_the_rest_of_the_file(string text)
    {
        File.WriteAllText(In(".profile"), text);
        var commands = new TerminalCommands("/x", "/bin/bash", _home);
        Assert.Equal(In(".profile"), commands.Profile);
        commands.Set(true);
        Assert.StartsWith(text, File.ReadAllText(In(".profile")));
        commands.Set(false);
        Assert.Equal(text.TrimEnd('\n'), File.ReadAllText(In(".profile")).TrimEnd('\n'));
        Assert.False(commands.IsOn);
    }

    [Fact]
    public void A_shell_finds_the_command()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Only macOS needs this.");
        var folder = Directory.CreateDirectory(In("it's $HOME \"here\"")).FullName;
        File.WriteAllText(Path.Combine(folder, "tau"), "#!/bin/sh\necho found\n");
        File.SetUnixFileMode(Path.Combine(folder, "tau"), (UnixFileMode)0b111_101_101);
        new TerminalCommands(folder, "/bin/bash", _home).Set(true);
        using var p = Process.Start(new ProcessStartInfo("/bin/bash", ["-lc", "tau"]) { RedirectStandardOutput = true, Environment = { ["HOME"] = _home } })!;
        Assert.Equal("found\n", p.StandardOutput.ReadToEnd());
    }

    /// <summary>What the user's files print or start must not disturb.</summary>
    [Theory, InlineData("echo hello; sleep 30 & printf 'A=1\\nB=2\\0'", true), InlineData("exit 3", false), InlineData("sleep 30", false)]
    public void Variables_come_from_the_login_shell(string startup, bool works)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Only macOS needs this.");
        var shell = In("shell");
        File.WriteAllText(shell, $"#!/bin/bash\n{startup}\nexport TAUSHARP_PROBE=$'two\\nlines=yes'\nexec /bin/bash -c \"$2\"\n");
        File.SetUnixFileMode(shell, (UnixFileMode)0b111_101_101);
        var clock = Stopwatch.StartNew();
        var found = LoginShell.Read(shell, TimeSpan.FromSeconds(3));
        Assert.Equal(works ? "two\nlines=yes" : null, found.GetValueOrDefault("TAUSHARP_PROBE"));
        Assert.Equal(works, found.ContainsKey("PATH"));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15));
    }

    [Fact]
    public Task The_setting_changes_the_file() => TestApp.Run(async () =>
    {
        await using var d = new Desk(prepare: _ => { });
        d.Main.Settings.Section = SettingsSection.Appearance;
        d.Main.IsSettings = true;
        Assert.False(d.Main.Settings.HasTerminalCommands);
        d.Main.IsSettings = false;
        d.Main.Settings.Terminal = new("/Applications/TauSharp.app/bin", "/bin/zsh", _home);
        d.Main.IsSettings = true;
        var toggle = await d.FindAsync<ToggleSwitch>("InTerminal");
        toggle.Focus(NavigationMethod.Tab);
        d.Window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        d.Window.KeyReleaseQwerty(PhysicalKey.Space, RawInputModifiers.None);
        Assert.True(File.Exists(In(".zprofile")));
        await d.ShotAsync("terminal-setting");
        d.Main.Settings.InTerminal = false;
        Assert.Equal("", File.ReadAllText(In(".zprofile")));
    });
}
