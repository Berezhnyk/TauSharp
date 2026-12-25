using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using TauSharp.CodingAgent;

namespace TauSharp.Cli.Interactive;

/// <summary>The system clipboard. Terminals can only take text through an escape sequence, so programs of the system do the rest.</summary>
static partial class Clipboard
{
    static readonly bool Wsl = Environment.GetEnvironmentVariable("WSL_DISTRO_NAME") is not null;
    static bool Has(string v) => Environment.GetEnvironmentVariable(v) is { Length: > 0 };
    static bool Remote => Has("SSH_CONNECTION") || Has("SSH_TTY");

    static async Task<byte[]?> RunAsync(string program, string[] args, byte[]? input = null)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(program, args) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true });
            if (p is null) return null;
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var kill = stop.Token.Register(() => { try { p.Kill(true); } catch (InvalidOperationException) { } });
            if (input is not null) await p.StandardInput.BaseStream.WriteAsync(input);
            p.StandardInput.Close();
            var output = new MemoryStream();
            // Clipboard owners such as xclip stay in the background and keep the output open.
            if (input is null) { var errors = p.StandardError.ReadToEndAsync(); await p.StandardOutput.BaseStream.CopyToAsync(output); await errors; }
            await p.WaitForExitAsync();
            return p.ExitCode == 0 ? output.ToArray() : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { return null; }
    }

    /// <summary>Copies text. Returns null, or what went wrong.</summary>
    /// <param name="terminal">Sends an escape sequence to the terminal.</param>
    public static async Task<string?> CopyAsync(string text, Action<string> terminal)
    {
        var bytes = Encoding.UTF8.GetBytes(text); var done = false;
        if (!Remote)
        {
            if (OperatingSystem.IsWindows()) done = SetWindowsText(text);
            else if (OperatingSystem.IsMacOS()) done = await RunAsync("pbcopy", [], bytes) is not null;
            else if (Wsl) done = await RunAsync("clip.exe", [], Encoding.Unicode.GetBytes(text)) is not null;
            else if (Has("TERMUX_VERSION")) done = await RunAsync("termux-clipboard-set", [], bytes) is not null;
            else done = Has("WAYLAND_DISPLAY") && await RunAsync("wl-copy", [], bytes) is not null || Has("DISPLAY") && (await RunAsync("xclip", ["-selection", "clipboard"], bytes) is not null || await RunAsync("xsel", ["--clipboard", "--input"], bytes) is not null);
        }
        if (done) return null;
        var encoded = Convert.ToBase64String(bytes);
        if (encoded.Length > 100_000) return "The text is too long to copy through the terminal";
        terminal($"\x1b]52;c;{encoded}\a");
        return null;
    }

    public static async Task<string?> TextAsync()
    {
        static string? S(byte[]? b) => b is null ? null : Encoding.UTF8.GetString(b);
        if (OperatingSystem.IsWindows()) return GetWindowsText();
        if (OperatingSystem.IsMacOS()) return S(await RunAsync("pbpaste", []));
        if (Wsl) return S(await RunAsync("powershell.exe", ["-NoProfile", "-Command", "[Console]::OutputEncoding=[Text.Encoding]::UTF8; Get-Clipboard -Raw"]))?.TrimEnd('\r', '\n');
        if (Has("TERMUX_VERSION")) return S(await RunAsync("termux-clipboard-get", []));
        return (Has("WAYLAND_DISPLAY") ? S(await RunAsync("wl-paste", ["--no-newline"])) : null) ?? (Has("DISPLAY") ? S(await RunAsync("xclip", ["-selection", "clipboard", "-o"])) ?? S(await RunAsync("xsel", ["--clipboard", "--output"])) : null);
    }

    /// <summary>Paths of copied files on macOS and Windows, or a picture saved to a temporary file.</summary>
    public static async Task<IReadOnlyList<string>> FilesAsync()
    {
        var file = Path.Combine(Path.GetTempPath(), $"tausharp-clipboard-{Guid.NewGuid():N}.png");
        if (OperatingSystem.IsWindows() || Wsl)
        {
            var target = file;
            if (Wsl) { if (await RunAsync("wslpath", ["-w", file]) is not { } w) return []; target = Encoding.UTF8.GetString(w).Trim(); }
            var script = "[Console]::OutputEncoding=[Text.Encoding]::UTF8; Add-Type -AssemblyName System.Windows.Forms,System.Drawing; $f=[Windows.Forms.Clipboard]::GetFileDropList(); if($f.Count){$f}else{$i=[Windows.Forms.Clipboard]::GetImage(); if($i){$i.Save('" + target.Replace("'", "''") + "',[Drawing.Imaging.ImageFormat]::Png)}}";
            var output = await RunAsync("powershell.exe", ["-NoProfile", "-STA", "-Command", script]);
            if (File.Exists(file)) return [file];
            return output is null || Wsl ? [] : [.. Encoding.UTF8.GetString(output).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];
        }
        if (OperatingSystem.IsMacOS())
        {
            const string files = "ObjC.import('AppKit'); const u=$.NSPasteboard.generalPasteboard.readObjectsForClassesOptions($([$.NSURL.class]),$({NSPasteboardURLReadingFileURLsOnlyKey:true})); const r=[]; for(let i=0;i<(u.isNil()?0:u.count);i++) r.push(ObjC.unwrap(u.objectAtIndex(i).path)); r.join('\\n')";
            if (await RunAsync("osascript", ["-l", "JavaScript", "-e", files]) is { } paths && Encoding.UTF8.GetString(paths).Trim() is { Length: > 0 } list) return list.Split('\n');
            await RunAsync("osascript", ["-e", "set d to the clipboard as «class PNGf»", "-e", $"set f to open for access POSIX file \"{file}\" with write permission", "-e", "write d to f", "-e", "close access f"]);
            return File.Exists(file) && new FileInfo(file).Length > 0 ? [file] : [];
        }
        var data = (Has("WAYLAND_DISPLAY") ? await RunAsync("wl-paste", ["--type", "image/png"]) : null) ?? (Has("DISPLAY") ? await RunAsync("xclip", ["-selection", "clipboard", "-t", "image/png", "-o"]) : null);
        if (data is null || Images.Detect(data) is null) return [];
        await File.WriteAllBytesAsync(file, data);
        return [file];
    }

    // ---- Windows ----

    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool OpenClipboard(nint owner);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseClipboard();
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool EmptyClipboard();
    [LibraryImport("user32")] private static partial nint SetClipboardData(uint format, nint data);
    [LibraryImport("user32")] private static partial nint GetClipboardData(uint format);
    [LibraryImport("kernel32")] private static partial nint GlobalLock(nint memory);
    [LibraryImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GlobalUnlock(nint memory);
    const uint UnicodeText = 13;

    // Another program may hold the clipboard for a moment.
    static bool Open() { for (var i = 0; i < 10; i++) { if (OpenClipboard(0)) return true; Thread.Sleep(20); } return false; }

    static bool SetWindowsText(string text)
    {
        if (!Open()) return false;
        try
        {
            EmptyClipboard();
            var memory = Marshal.StringToHGlobalUni(text); // The system frees it after a successful call.
            if (SetClipboardData(UnicodeText, memory) != 0) return true;
            Marshal.FreeHGlobal(memory);
            return false;
        }
        finally { CloseClipboard(); }
    }

    static string? GetWindowsText()
    {
        if (!Open()) return null;
        try
        {
            if (GetClipboardData(UnicodeText) is not (not 0 and var data) || GlobalLock(data) is not (not 0 and var p)) return null;
            try { return Marshal.PtrToStringUni(p)?.ReplaceLineEndings("\n"); } finally { GlobalUnlock(data); }
        }
        finally { CloseClipboard(); }
    }
}
