using System.ComponentModel;
using System.Diagnostics;
using TauSharp.Mcp;
using ModelContextProtocol.Client;

namespace TauSharp.Extensions.Mcp;

public sealed record McpSessionOptions
{
    public required McpApp App { get; init; }
    /// <summary>How long the first prompt waits for servers with <c>direct</c> tools.</summary>
    public TimeSpan StartupWait { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>Opens the authorization page.</summary>
    public Action<Uri> OpenUrl { get; init; } = Browser.Open;
    public string CodemodeTool { get; init; } = "codemode";
    public string ToolSearchTool { get; init; } = "tool_search";
    /// <summary>Creates transports in place of stdio and HTTP, for tests.</summary>
    public Func<McpServerEntry, IClientTransport>? CreateTransport { get; init; }
}

internal static class Browser
{
    /// <summary>Best effort: the address is always shown to the user too.</summary>
    public static void Open(Uri url)
    {
        // The address comes from the server, so nothing but web pages may be opened.
        if (url.Scheme is not ("http" or "https")) return;
        try
        {
            var start = OperatingSystem.IsWindows() ? new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true }
                : new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open", [url.AbsoluteUri]) { RedirectStandardOutput = true, RedirectStandardError = true };
            using var process = Process.Start(start);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
        }
    }
}
