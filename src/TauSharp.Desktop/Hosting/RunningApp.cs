using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using TauSharp.CodingAgent;

namespace TauSharp.Desktop.Hosting;

/// <summary>Lets a second start of the app bring back the window of the one that waits in the tray.</summary>
public sealed partial class RunningApp : IDisposable
{
    private readonly CancellationTokenSource _stop = new();

    /// <summary>One name per user and per <c>desktop.json</c>, so that apps with different settings stay apart.</summary>
    private static string PipeName(string statePath) =>
        "tausharp-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Environment.UserName + "\0" + Path.GetFullPath(statePath))))[..16];

    /// <summary>Calls <paramref name="opened"/> off the UI thread, with the folder that the second start was given, if any.</summary>
    public static RunningApp Listen(string statePath, Action<string?> opened, EventLog log)
    {
        var app = new RunningApp();
        _ = Task.Run(() => app.ListenAsync(PipeName(statePath), opened, log));
        return app;
    }

    private async Task ListenAsync(string name, Action<string?> opened, EventLog log)
    {
        try
        {
            while (true)
            {
                await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(_stop.Token);
                try
                {
                    using var reader = new StreamReader(pipe, leaveOpen: true);
                    if (await reader.ReadLineAsync(_stop.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(3), _stop.Token) is not { } folder) continue;
                    await pipe.WriteAsync("ok\n"u8.ToArray(), _stop.Token);
                    opened(folder.Length > 0 ? folder : null);
                }
                catch (Exception e) when (e is IOException or TimeoutException) { /* The other side is gone or does not speak. */ }
            }
        }
        catch (OperationCanceledException) { /* The window is back. */ }
        // The window still comes back through the icon.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.Handled("Waiting in the tray for a second start", e); }
    }

    /// <summary>True when an app in the tray took over, so that this one can end.</summary>
    public static bool TryShow(string statePath, string? folder)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName(statePath), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            // Nobody listens in most cases, and then the start must not wait.
            pipe.Connect(0);
            // Windows lets only the program that the user just started bring a window to the front, unless it passes that on.
            if (OperatingSystem.IsWindows()) AllowSetForegroundWindow(-1);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            return Task.Run(async () =>
            {
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(folder + "\n"), limit.Token);
                using var reader = new StreamReader(pipe, leaveOpen: true);
                return await reader.ReadLineAsync(limit.Token) == "ok";
            }).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException or OperationCanceledException) { return false; }
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int process);

    public void Dispose() => _stop.Cancel();
}
