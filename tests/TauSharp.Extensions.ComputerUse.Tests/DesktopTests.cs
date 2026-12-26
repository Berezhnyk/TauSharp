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

    /// <summary>Newer programs, such as the Paint of Windows 11, read the messages of the pointer instead of those of the mouse.</summary>
    [Fact]
    public async Task A_drawn_line_reaches_a_Windows_program_that_reads_the_pointer()
    {
        if (!OperatingSystem.IsWindows() || !OnBuildServer) Assert.Skip("Moves the mouse, so it only runs on the Windows build server");
        using var dir = new TempDir();
        var script = dir.Write("pointer.ps1", $$"""
            Add-Type -ReferencedAssemblies System.Windows.Forms, System.Drawing -TypeDefinition @'
            using System; using System.IO; using System.Collections.Generic; using System.Runtime.InteropServices; using System.Windows.Forms;
            public class PointerForm : Form {
                [DllImport("user32")] public static extern bool EnableMouseInPointer(bool on);
                List<string> points = new List<string>(); bool down;
                protected override void WndProc(ref Message m) {
                    if (m.Msg >= 0x245 && m.Msg <= 0x247) {
                        long at = m.LParam.ToInt64();
                        if (m.Msg == 0x246) { down = true; points.Clear(); }
                        if (down) points.Add((short)(at & 0xFFFF) + "," + (short)(at >> 16 & 0xFFFF));
                        if (m.Msg == 0x247 && down) { down = false; File.WriteAllLines(@"{{dir["points"]}}.new", points.ToArray()); File.Move(@"{{dir["points"]}}.new", @"{{dir["points"]}}"); }
                        return;
                    }
                    base.WndProc(ref m);
                }
            }
            '@
            [PointerForm]::EnableMouseInPointer($true) | Out-Null
            $form = New-Object PointerForm
            $form.Text = 'Pointer test'; $form.TopMost = $true; $form.StartPosition = 'Manual'; $form.Location = '200,150'; $form.ClientSize = '600,400'
            [Windows.Forms.Application]::Run($form)
            """);
        using var program = Process.Start("powershell.exe", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-STA", "-File", script]);
        try
        {
            using var computer = new Computer(Desktops.Open);
            for (var i = 0; computer.Desktop.GetWindows().All(w => w.Title != "Pointer test"); i++) { Assert.True(i < 150, "The test window did not appear"); await Task.Delay(200); }
            await Task.Delay(500);
            await computer.DragAsync([(300, 300), (500, 300), (500, 450)], [], careful: false, CancellationToken.None);
            for (var i = 0; !File.Exists(dir["points"]) && i < 50; i++) await Task.Delay(100);
            Assert.True(File.Exists(dir["points"]), "The program saw no pointer");
            var points = File.ReadAllLines(dir["points"]);
            Assert.True(points.Distinct().Count() >= 8, "The program saw only " + string.Join("  ", points));
            Assert.Equal(("300,300", "500,450"), (points[0], points[^1]));
            Assert.Contains("500,300", points);
        }
        finally { program.Kill(true); }
    }

    [Fact]
    public async Task Reads_the_controls_of_a_Windows_program()
    {
        if (!OperatingSystem.IsWindows() || !OnBuildServer) Assert.Skip("Needs the active window, so it only runs on the Windows build server");
        using var dir = new TempDir();
        var script = dir.Write("controls.ps1", """
            Add-Type -AssemblyName System.Windows.Forms, System.Drawing, PresentationFramework, WindowsFormsIntegration
            $form = New-Object Windows.Forms.Form
            $form.Text = 'Controls test'; $form.TopMost = $true; $form.StartPosition = 'Manual'; $form.Location = '250,180'; $form.ClientSize = '500,300'
            $check = New-Object Windows.Forms.CheckBox; $check.Text = 'Eraser'; $check.Checked = $true; $check.Location = '20,20'
            $box = New-Object Windows.Forms.TextBox; $box.Text = 'puppy.png'; $box.AccessibleName = 'File name'; $box.Location = '20,60'; $box.Width = 200
            $secret = New-Object Windows.Forms.TextBox; $secret.Text = 'hidden words'; $secret.AccessibleName = 'Password'; $secret.UseSystemPasswordChar = $true; $secret.Location = '20,100'
            $save = New-Object Windows.Forms.Button; $save.Text = 'Save'; $save.Location = '20,140'; $save.Enabled = $false
            $canvas = New-Object Windows.Forms.Panel; $canvas.AccessibleName = 'Canvas'; $canvas.Location = '240,20'; $canvas.Size = '240,260'
            $frame = New-Object Windows.Forms.Panel; $frame.AccessibleName = 'Frame'; $frame.Location = '20,170'; $frame.Size = '200,120'
            $inner = New-Object Windows.Forms.Button; $inner.Text = 'Inside'; $frame.Controls.Add($inner)
            $size = New-Object Windows.Controls.Slider; [Windows.Automation.AutomationProperties]::SetName($size, 'Size'); $size.Minimum = 1; $size.Maximum = 50
            $slider = New-Object Windows.Forms.Integration.ElementHost; $slider.Child = $size; $slider.Location = '120,130'; $slider.Size = '110,30'
            $form.Controls.AddRange(@($check, $box, $secret, $save, $canvas, $frame, $slider))
            [Windows.Forms.Application]::Run($form)
            """);
        using var program = Process.Start("powershell.exe", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-STA", "-File", script]);
        try
        {
            using var computer = new Computer(Desktops.Open);
            for (var i = 0; computer.Desktop.GetWindows().All(w => w.Title != "Controls test"); i++) { Assert.True(i < 150, "The test window did not appear"); await Task.Delay(200); }
            await Task.Delay(500);
            var window = computer.Activate("Controls test");
            var controls = await computer.ControlsAsync(CancellationToken.None);
            ControlInfo Named(string name) => Assert.Single(controls, c => c.Name == name);
            Assert.Equal(("checkbox", true), (Named("Eraser").Kind, Named("Eraser").State.Contains("on")));
            Assert.Equal(("field", "puppy.png"), (Named("File name").Kind, Named("File name").Value));
            Assert.Null(Named("Password").Value);
            Assert.DoesNotContain(controls, c => (c.Name + c.Value).Contains("hidden"));
            Assert.Contains("disabled", Named("Save").State);
            // A large empty place is an area. A frame around other controls is not.
            var canvas = Named("Canvas");
            Assert.Equal((ControlInfo.Area, 240, 260), (canvas.Kind, canvas.Bounds.Width, canvas.Bounds.Height));
            Assert.Contains(controls, c => c.Name == "Inside"); Assert.DoesNotContain(controls, c => c.Name == "Frame");
            Assert.StartsWith("20", await computer.SetAsync("size", 20, CancellationToken.None));
            Assert.StartsWith("50", await computer.SetAsync("Size", 500, CancellationToken.None));
            var at = Named("Eraser").Bounds;
            Assert.InRange(at.X, window.Bounds.X + 10, window.Bounds.X + 60); Assert.InRange(at.Y, window.Bounds.Y + 20, window.Bounds.Y + 100);
        }
        finally { program.Kill(true); }
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task The_highlight_is_visible_but_not_in_screenshots(bool canExclude)
    {
        if (!OperatingSystem.IsWindows() || !OnBuildServer) Assert.Skip("Draws on the screen, so it only runs on the Windows build server");
        using WindowsDesktop desktop = new() { CanExcludeWindows = canExclude }, observer = new();
        var display = desktop.GetDisplays()[0].Bounds;
        desktop.Move(display.Width / 2, display.Height / 2);
        await Task.Delay(300);
        Assert.Equal((0, 0), Count(desktop));
        var highlight = desktop.CreateHighlight()!;
        highlight.Show(display, null, "TauSharp is using this screen", true);
        await Task.Delay(700);
        Assert.Equal((0, 0), Count(desktop));
        if (!canExclude)
        {
            // Another program's screenshot shows what the user sees.
            await Task.Delay(500); // It comes back after the screenshot above.
            var (frame, ring) = Count(observer);
            TestContext.Current.AddAttachment("highlight.png", observer.Capture(display).ToPng(), "image/png");
            Assert.InRange(frame, display.Width, display.Width * 5); Assert.InRange(ring, 800, 5000);
        }
        // The windows of the highlight do not count as windows, and the one below gets the mouse.
        Assert.DoesNotContain(desktop.GetWindows(), w => w.Title.Contains("TauSharp is"));
        highlight.Hide();
        await Task.Delay(300);
        Assert.Equal((0, 0), Count(observer));

        // Yellow pixels in the top rows and around the mouse
        (int, int) Count(IDesktop on)
        {
            var frame = on.Capture(display);
            int Yellow(Area a) { var n = 0; for (var y = a.Y; y < a.Y + a.Height; y++) for (var x = a.X; x < a.X + a.Width; x++) { var i = (y * frame.Width + x) * 4; if (frame.Bgrx[i] < 40 && frame.Bgrx[i + 1] is > 200 and < 245 && frame.Bgrx[i + 2] > 240) n++; } return n; }
            return (Yellow(new(0, 0, display.Width, 5)), Yellow(new(display.Width / 2 - 50, display.Height / 2 - 50, 100, 100)));
        }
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
            prepare: h => new ComputerUseConfig { Mode = ComputerUseMode.Control, VisionModel = "faux/faux-2", OverviewSize = 640 }.Save(h.AgentDir)); // Small enough that every screen is read in two steps
        h.Model.Call("screen", []).ReplyWithRed()
            .Call("computer", new() { ["action"] = "click", ["target"] = "the red area" }).ReplyWithRed().ReplyWithRed()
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
