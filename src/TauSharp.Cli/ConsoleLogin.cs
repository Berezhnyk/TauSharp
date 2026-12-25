using System.Diagnostics;
using System.Text;
using TauSharp.Ai;

namespace TauSharp.Cli;

/// <summary>Runs a login in the plain terminal.</summary>
sealed class ConsoleLogin(bool openBrowser) : ILoginInteraction
{
    public async Task<string> PromptAsync(LoginPrompt p, CancellationToken ct)
    {
        Console.Error.WriteLine(p.Message + (p is { Kind: LoginPromptKind.Text, Placeholder: { } usual } ? $" [{usual}]" : ""));
        if (p.Kind == LoginPromptKind.Select)
        {
            for (var i = 0; i < p.Options!.Count; i++) Console.Error.WriteLine($"  {i + 1}. {p.Options[i].Label}");
            while (true)
            {
                Console.Error.Write("> ");
                if (int.TryParse(await ReadAsync(false, ct), out var n) && n >= 1 && n <= p.Options.Count) return p.Options[n - 1].Id;
            }
        }
        Console.Error.Write("> ");
        return await ReadAsync(p.Kind == LoginPromptKind.Secret, ct);
    }

    // Reads key by key, so that it can be cancelled when the browser answers first.
    static async Task<string> ReadAsync(bool secret, CancellationToken ct)
    {
        var sb = new StringBuilder();
        while (true)
        {
            while (!Console.KeyAvailable) await Task.Delay(30, ct);
            var k = Console.ReadKey(true);
            if (k.Key == ConsoleKey.Enter) { Console.Error.WriteLine(); return sb.ToString().Trim(); }
            if (k.Key == ConsoleKey.Escape) throw new OperationCanceledException();
            if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) { sb.Length--; if (!secret) Console.Error.Write("\b \b"); } }
            else if (!char.IsControl(k.KeyChar)) { sb.Append(k.KeyChar); if (!secret) Console.Error.Write(k.KeyChar); }
        }
    }

    public void ShowUrl(string url, string? instructions)
    {
        Console.Error.WriteLine(instructions ?? "Open this page to sign in:"); Console.Error.WriteLine(url);
        if (openBrowser) Browser.Open(url);
    }
    public void ShowDeviceCode(string code, string uri, string? complete)
    {
        Console.Error.WriteLine($"Open {uri} and enter the code {code}");
        if (openBrowser) Browser.Open(complete ?? uri);
    }
    public void Progress(string message) => Console.Error.WriteLine(message);
}

static class Browser
{
    public static bool Open(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return false;
        try
        {
            if (OperatingSystem.IsWindows()) { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true })?.Dispose(); return true; }
            if (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("DISPLAY") is null && Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is null && Environment.GetEnvironmentVariable("WSL_DISTRO_NAME") is null) return false;
            var p = new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { RedirectStandardOutput = true, RedirectStandardError = true }; p.ArgumentList.Add(u.AbsoluteUri);
            Process.Start(p)?.Dispose();
            return true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }
}
