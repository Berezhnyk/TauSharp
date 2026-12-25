using System.Diagnostics;

namespace TauSharp.Extensions.ComputerUse.Tests;

/// <summary>
/// The whole way on a real screen: find a window by its color, click, type, press keys. On Linux in an X server of its own. On Windows
/// this moves the mouse of whoever runs it, so it only runs in CI.
/// </summary>
[Collection("mouse")]
public class DesktopTests
{
    const string Text = "Grüße, 世界! (a+b)*2 = {x}";

    static readonly bool OnBuildServer = Environment.GetEnvironmentVariable("CI") == "true";

    [Fact]
    public async Task Controls_an_X11_program()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/Xvfb") || !File.Exists("/usr/bin/xterm")) Assert.Skip("Needs Linux with Xvfb and xterm");
        using var dir = new TempDir();
        var name = ":" + Random.Shared.Next(200, 5000);
        using var server = Process.Start("Xvfb", [name, "-screen", "0", "1600x900x24", "-nolisten", "tcp"]);
        try
        {
            for (var i = 0; !File.Exists("/tmp/.X11-unix/X" + name[1..]) && i < 100; i++) await Task.Delay(50);
            var start = new ProcessStartInfo("xterm", ["-u8", "-bg", "#ff0000", "-geometry", "60x15+900+400", "-e", "sh", "-c", $"read line; printf %s \"$line\" > '{dir["typed"]}'; read end"]);
            start.Environment["DISPLAY"] = name; start.Environment["LC_ALL"] = "C.UTF-8";
            using var program = Process.Start(start)!;
            await Run(() => X11Desktop.Open(name), dir["typed"]);
            program.Kill(true);
        }
        finally { server.Kill(true); }
    }

    [Fact]
    public async Task Controls_a_Windows_program()
    {
        if (!OperatingSystem.IsWindows() || !OnBuildServer) Assert.Skip("Moves the mouse, so it only runs on the Windows build server");
        using var dir = new TempDir();
        // A window of its own program, with a red text field that saves its line on Enter.
        var script = dir.Write("window.ps1", $$"""
            Add-Type -AssemblyName System.Windows.Forms, System.Drawing
            $form = New-Object Windows.Forms.Form
            $form.Text = 'Computer use test'; $form.TopMost = $true; $form.StartPosition = 'Manual'; $form.Location = '300,200'; $form.ClientSize = '500,300'
            $box = New-Object Windows.Forms.TextBox
            $box.BackColor = 'Red'; $box.Location = '100,120'; $box.Width = 300; $box.Font = New-Object Drawing.Font('Segoe UI', 20)
            $other = New-Object Windows.Forms.Button
            $other.TabIndex = 0; $box.TabIndex = 1
            $box.Add_KeyDown({ if ($_.KeyCode -eq 'Return') { [IO.File]::WriteAllText('{{dir["typed"]}}', $box.Text) } })
            $form.Controls.Add($other); $form.Controls.Add($box)
            [Windows.Forms.Application]::Run($form)
            """);
        using var program = Process.Start("powershell.exe", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-STA", "-File", script]);
        try { await Run(Desktops.Open, dir["typed"]); }
        finally { program.Kill(true); }
    }

    static async Task Run(Func<IDesktop> open, string typed)
    {
        // Wait until the red window is on the screen.
        using (var desktop = open())
        {
            var bounds = desktop.GetDisplays()[0].Bounds;
            bool Red() { var p = desktop.Capture(bounds).Bgrx; var n = 0; for (var i = 0; i < p.Length; i += 4) if (p[i] < 60 && p[i + 1] < 60 && p[i + 2] > 180) n++; return n > 2000; }
            for (var i = 0; !Red(); i++) { Assert.True(i < 150, "The test window did not appear"); await Task.Delay(200); }
            await Task.Delay(500);
        }

        await using var h = await Harness.StartAsync(extensions: [new("computer-use", () => new ComputerUseExtension(open))], model: FauxApi.Model() with { Input = ["text"] }, mode: RunMode.Interactive,
            prepare: h => new ComputerUseConfig { Mode = ComputerUseMode.Control, VisionModel = "faux/faux-2" }.Save(h.AgentDir));
        h.Model.Call("screen", []).ReplyWithRed()
            .Call("computer", new() { ["action"] = "click", ["target"] = "the red area" }).ReplyWithRed()
            .Call("computer", new() { ["action"] = "type", ["text"] = Text + "x" })
            .Call("computer", new() { ["action"] = "key", ["text"] = "backspace" })
            .Call("computer", new() { ["action"] = "key", ["text"] = "enter" })
            .Reply("done");
        await h.AskAsync("go");
        var results = h.Session.Messages.OfType<ToolResultMessage>().ToList();
        Assert.All(results, r => Assert.False(r.IsError, r.Content.PlainText()));
        Assert.Contains("red area", results[0].Content.PlainText());
        for (var i = 0; !File.Exists(typed) && i < 50; i++) await Task.Delay(100);
        if (!File.Exists(typed)) { using var after = open(); TestContext.Current.AddAttachment("screen.png", after.Capture(after.GetDisplays()[0].Bounds).ToPng(), "image/png"); }
        Assert.True(File.Exists(typed), string.Join('\n', results.Select(r => r.Content.PlainText())));
        await Task.Delay(100);
        Assert.Equal(Text, File.ReadAllText(typed));

        // Ctrl+Alt+Esc reaches the program although another window is active.
        using var user = open();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (Assert.IsAssignableFrom<IDisposable>(user.WatchStopKey(() => stopped.TrySetResult())))
        {
            var keys = user.ResolveKeys(new(["ctrl", "alt"], "escape"));
            foreach (var key in keys) user.Key(key, true);
            foreach (var key in keys.Reverse()) user.Key(key, false);
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
