using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace TauSharp.Desktop.Views;

/// <summary>Flashes the taskbar button on Windows. Other systems have no counterpart without a notification service.</summary>
internal static partial class Attention
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo { public uint Size; public nint Window; public uint Flags; public uint Count; public uint Timeout; }

    [LibraryImport("user32.dll", EntryPoint = "FlashWindowEx")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlashWindowEx(ref FlashInfo info);

    public static void Request(Window window)
    {
        if (!OperatingSystem.IsWindows() || window.TryGetPlatformHandle()?.Handle is not { } handle) return;
        const uint tray = 2, untilForeground = 12;
        var info = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = handle, Flags = tray | untilForeground, Count = 3 };
        FlashWindowEx(ref info);
    }
}
