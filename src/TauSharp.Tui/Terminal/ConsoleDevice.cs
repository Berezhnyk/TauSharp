using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace TauSharp.Tui;

/// <summary>Raw input and output of the console. Input callbacks come from a reader thread.</summary>
internal abstract class ConsoleDevice
{
    public static ConsoleDevice Create() => OperatingSystem.IsWindows() ? new WindowsConsole() : new UnixConsole();

    public abstract void Start(Action<string> onInput, Action onResize);
    public abstract void Stop();
    public abstract void Write(string data);
    public abstract (int Columns, int Rows)? Size { get; }
    /// <summary>Whether Shift is held now, for terminals that send the same byte for Enter and Shift+Enter.</summary>
    public virtual bool IsShiftPressed => false;
}

/// <summary>
/// The Windows console in virtual terminal mode: input arrives as escape sequences, like on Unix. Records are read instead of a stream,
/// because a stream read cannot be cancelled and would take input from a child process.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WindowsConsole : ConsoleDevice
{
    private const int StdInput = -10, StdOutput = -11;
    private const uint EnableProcessedInput = 0x1, EnableLineInput = 0x2, EnableEchoInput = 0x4, EnableWindowInput = 0x8,
        EnableMouseInput = 0x10, EnableQuickEdit = 0x40, EnableExtendedFlags = 0x80, EnableVirtualTerminalInput = 0x200;
    private const uint EnableProcessedOutput = 0x1, EnableVirtualTerminalProcessing = 0x4, DisableNewlineAutoReturn = 0x8;
    private const uint Utf8 = 65001;
    private const ushort KeyEventRecord = 1, WindowBufferSizeEvent = 4;
    private const int VkShift = 0x10, VkMenu = 0x12;

    [StructLayout(LayoutKind.Explicit, Size = 20)]
    private struct InputRecord
    {
        [FieldOffset(0)] public ushort EventType;
        [FieldOffset(4)] public int KeyDown;
        [FieldOffset(8)] public ushort RepeatCount;
        [FieldOffset(10)] public ushort VirtualKey;
        [FieldOffset(14)] public char Character;
        [FieldOffset(16)] public uint ControlKeyState;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenBufferInfo
    {
        public short SizeX, SizeY, CursorX, CursorY;
        public ushort Attributes;
        public short Left, Top, Right, Bottom, MaxX, MaxY;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)] private static partial nint GetStdHandle(int id);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetConsoleMode(nint handle, out uint mode);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetConsoleMode(nint handle, uint mode);
    [LibraryImport("kernel32.dll")] private static partial uint GetConsoleOutputCP();
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetConsoleOutputCP(uint codePage);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool ReadConsoleInputW(nint handle, InputRecord* records, uint length, out uint read);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetConsoleScreenBufferInfo(nint handle, out ScreenBufferInfo info);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool WriteFile(nint handle, byte* data, uint length, out uint written, nint overlapped);
    [LibraryImport("kernel32.dll")] private static partial uint WaitForMultipleObjects(uint count, nint* handles, [MarshalAs(UnmanagedType.Bool)] bool all, uint timeout);
    [LibraryImport("user32.dll")] private static partial short GetAsyncKeyState(int key);

    private readonly nint _input = GetStdHandle(StdInput), _output = GetStdHandle(StdOutput);
    private readonly ManualResetEvent _stop = new(false);
    private uint _inputMode, _outputMode, _outputCodePage;
    private Thread? _reader;

    public override bool IsShiftPressed => GetAsyncKeyState(VkShift) < 0;

    public override (int Columns, int Rows)? Size =>
        GetConsoleScreenBufferInfo(_output, out var info) ? (info.Right - info.Left + 1, info.Bottom - info.Top + 1) : null;

    public override void Start(Action<string> onInput, Action onResize)
    {
        if (!GetConsoleMode(_input, out _inputMode) || !GetConsoleMode(_output, out _outputMode))
            throw new InvalidOperationException("The interactive interface needs a console for input and output.");
        _outputCodePage = GetConsoleOutputCP();
        SetConsoleOutputCP(Utf8);
        SetConsoleMode(_input, _inputMode & ~(EnableProcessedInput | EnableLineInput | EnableEchoInput | EnableMouseInput | EnableQuickEdit)
            | EnableWindowInput | EnableExtendedFlags | EnableVirtualTerminalInput);
        // Without the last flag a line feed also returns the carriage, which moves the cursor after full lines.
        if (!SetConsoleMode(_output, _outputMode | EnableProcessedOutput | EnableVirtualTerminalProcessing | DisableNewlineAutoReturn))
            SetConsoleMode(_output, _outputMode | EnableProcessedOutput | EnableVirtualTerminalProcessing);
        _stop.Reset();
        _reader = new(() => Read(onInput, onResize)) { IsBackground = true, Name = "TauSharp.Tui input" };
        _reader.Start();
    }

    private void Read(Action<string> onInput, Action onResize)
    {
        var handles = stackalloc nint[] { _stop.SafeWaitHandle.DangerousGetHandle(), _input };
        var records = stackalloc InputRecord[256];
        var text = new StringBuilder();
        while (WaitForMultipleObjects(2, handles, false, uint.MaxValue) == 1)
        {
            if (!ReadConsoleInputW(_input, records, 256, out var count)) return;
            var resized = false;
            for (var i = 0; i < count; i++)
            {
                ref var record = ref records[i];
                if (record.EventType == WindowBufferSizeEvent) resized = true;
                if (record.EventType != KeyEventRecord || record.Character == 0 && record.VirtualKey != ' ') continue;
                // Characters entered with Alt and the number pad arrive when Alt is released.
                if (record.KeyDown == 0 && record.VirtualKey != VkMenu) continue;
                text.Append(record.Character, Math.Max((ushort)1, record.RepeatCount));
            }
            // A surrogate pair can be split between two reads.
            var length = text.Length > 0 && char.IsHighSurrogate(text[^1]) ? text.Length - 1 : text.Length;
            if (length > 0)
            {
                onInput(text.ToString(0, length));
                text.Remove(0, length);
            }
            if (resized) onResize();
        }
    }

    public override void Stop()
    {
        if (_reader is null) return;
        _stop.Set();
        if (Thread.CurrentThread != _reader) _reader.Join();
        _reader = null;
        SetConsoleMode(_input, _inputMode | EnableExtendedFlags);
        SetConsoleMode(_output, _outputMode);
        SetConsoleOutputCP(_outputCodePage);
    }

    public override void Write(string data)
    {
        var bytes = Encoding.UTF8.GetBytes(data);
        fixed (byte* start = bytes)
        {
            // Older consoles reject very large writes.
            for (var offset = 0; offset < bytes.Length;)
            {
                var length = Math.Min(bytes.Length - offset, 32 * 1024);
                while (offset + length < bytes.Length && (bytes[offset + length] & 0xc0) == 0x80) length--; // Not inside a character
                if (!WriteFile(_output, start + offset, (uint)length, out var written, 0) || written == 0) return;
                offset += (int)written;
            }
        }
    }
}

/// <summary>A Unix terminal in raw mode.</summary>
[UnsupportedOSPlatform("windows")]
internal sealed unsafe partial class UnixConsole : ConsoleDevice
{
    private const int StdIn = 0, StdOut = 1, TcsaFlush = 2, Interrupted = 4, TryAgain = 11, TryAgainMac = 35;
    private const short PollIn = 1;
    // Larger than termios on any system. The C library fills it, so its layout does not matter here.
    private const int TermiosSize = 256;

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd { public int Fd; public short Events; public short Returned; }

    [LibraryImport("libc", SetLastError = true)] private static partial int tcgetattr(int fd, byte* termios);
    [LibraryImport("libc", SetLastError = true)] private static partial int tcsetattr(int fd, int action, byte* termios);
    [LibraryImport("libc")] private static partial void cfmakeraw(byte* termios);
    [LibraryImport("libc", SetLastError = true)] private static partial nint read(int fd, byte* buffer, nint count);
    [LibraryImport("libc", SetLastError = true)] private static partial nint write(int fd, byte* buffer, nint count);
    [LibraryImport("libc", SetLastError = true)] private static partial int poll(PollFd* fds, nuint count, int timeout);
    [LibraryImport("libc", SetLastError = true)] private static partial int pipe(int* fds);
    [LibraryImport("libc")] private static partial int close(int fd);

    private byte[]? _savedMode;
    private Thread? _reader;
    private int _stopWrite;
    private PosixSignalRegistration? _resize;

    public override (int Columns, int Rows)? Size
    {
        get
        {
            try { return Console.IsOutputRedirected ? null : (Console.WindowWidth, Console.WindowHeight); }
            catch (IOException) { return null; }
        }
    }

    public override void Start(Action<string> onInput, Action onResize)
    {
        _ = Size; // The runtime sets up its own console state on first use; that must happen before raw mode
        var saved = new byte[TermiosSize];
        var raw = new byte[TermiosSize];
        fixed (byte* savedStart = saved, rawStart = raw)
        {
            if (tcgetattr(StdIn, savedStart) != 0) throw new InvalidOperationException("The interactive interface needs a terminal for input.");
            saved.CopyTo(raw, 0);
            cfmakeraw(rawStart);
            // Keep output processing, so that lines written by others still return the carriage. The output flags are the second field.
            var flagSize = OperatingSystem.IsMacOS() ? sizeof(ulong) : sizeof(uint);
            saved.AsSpan(flagSize, flagSize).CopyTo(raw.AsSpan(flagSize));
            _ = tcsetattr(StdIn, TcsaFlush, rawStart);
        }
        _savedMode = saved;
        _resize = PosixSignalRegistration.Create(PosixSignal.SIGWINCH, _ => onResize());

        var stopPipe = stackalloc int[2];
        if (pipe(stopPipe) != 0) throw new IOException("Could not create a pipe.");
        var stopRead = stopPipe[0];
        _stopWrite = stopPipe[1];
        _reader = new(() => Read(stopRead, onInput)) { IsBackground = true, Name = "TauSharp.Tui input" };
        _reader.Start();
    }

    private static void Read(int stop, Action<string> onInput)
    {
        const int size = 64 * 1024;
        var bytes = new byte[size];
        var characters = new char[size + 1];
        var decoder = Encoding.UTF8.GetDecoder(); // Keeps characters that are split between reads
        var fds = stackalloc PollFd[2];
        fixed (byte* buffer = bytes)
        {
            while (true)
            {
                fds[0] = new() { Fd = StdIn, Events = PollIn };
                fds[1] = new() { Fd = stop, Events = PollIn };
                if (poll(fds, 2, -1) < 0)
                {
                    if (Marshal.GetLastPInvokeError() == Interrupted) continue;
                    break;
                }
                if (fds[1].Returned != 0) break;
                if (fds[0].Returned == 0) continue;
                var count = read(StdIn, buffer, size);
                if (count < 0 && Marshal.GetLastPInvokeError() is Interrupted or TryAgain or TryAgainMac) continue;
                if (count <= 0) break; // The terminal is gone
                var length = decoder.GetChars(bytes, 0, (int)count, characters, 0);
                if (length > 0) onInput(new(characters, 0, length));
            }
        }
        _ = close(stop);
    }

    public override void Stop()
    {
        if (_reader is null) return;
        _ = close(_stopWrite); // Ends the poll
        if (Thread.CurrentThread != _reader) _reader.Join();
        _reader = null;
        _resize?.Dispose();
        fixed (byte* saved = _savedMode) _ = tcsetattr(StdIn, TcsaFlush, saved);
    }

    public override void Write(string data)
    {
        var bytes = Encoding.UTF8.GetBytes(data);
        fixed (byte* start = bytes)
        {
            for (nint offset = 0; offset < bytes.Length;)
            {
                var written = write(StdOut, start + offset, bytes.Length - offset);
                if (written >= 0) { offset += written; continue; }
                var error = Marshal.GetLastPInvokeError();
                if (error == Interrupted) continue;
                if (error is not (TryAgain or TryAgainMac)) return;
                // Another program left the terminal in non-blocking mode.
                var fd = new PollFd { Fd = StdOut, Events = 4 };
                _ = poll(&fd, 1, 1000);
            }
        }
    }
}
