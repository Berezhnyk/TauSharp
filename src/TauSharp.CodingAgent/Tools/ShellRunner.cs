using System.Diagnostics;
using System.Text;

namespace TauSharp.CodingAgent;

public sealed class ShellTimeoutException(double seconds, int? exitCode) : TimeoutException($"Command timed out after {seconds} seconds")
{
    /// <summary>Set when the shell had already exited and only background processes kept the output open.</summary>
    public int? ExitCode => exitCode;
}

/// <summary>How to start a shell. With <see cref="ViaEnv"/> the command travels in an environment variable, because Git Bash cuts long arguments.</summary>
public sealed record ShellConfig(string Path, IReadOnlyList<string> Args, bool ViaEnv = false, bool ViaStdin = false);

/// <summary>Finds shells and runs commands in them, killing the whole process tree on abort.</summary>
public static class ShellRunner
{
    const string CommandVariable = "TAUSHARP_BASH_COMMAND";
    static readonly HashSet<Process> Running = [];
    static readonly Dictionary<string, ShellConfig> Found = [];

    static ShellRunner() => AppDomain.CurrentDomain.ProcessExit += (_, _) => { lock (Running) foreach (var p in Running) Kill(p); };

    public static string? FindOnPath(string name)
    {
        var names = OperatingSystem.IsWindows() && !System.IO.Path.HasExtension(name) ? new[] { name + ".exe", name + ".cmd", name + ".bat" } : [name];
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var n in names)
                try { var f = System.IO.Path.Combine(d.Trim('"'), n); if (File.Exists(f)) return f; } catch (ArgumentException) { }
        return null;
    }

    public static ShellConfig Bash(string? custom = null)
    {
        lock (Found)
        {
            if (Found.TryGetValue(custom ?? "", out var c) && File.Exists(c.Path)) return c;
            return Found[custom ?? ""] = FindBash(custom);
        }
    }

    static ShellConfig FindBash(string? custom)
    {
        if (custom is not null)
        {
            var p = AppPaths.Expand(custom, Environment.CurrentDirectory);
            if (!File.Exists(p)) p = FindOnPath(custom) ?? throw new FileNotFoundException($"Custom shell path not found: {custom}");
            return Config(p);
        }
        if (!OperatingSystem.IsWindows()) return Config(File.Exists("/bin/bash") ? "/bin/bash" : FindOnPath("bash") ?? "/bin/sh");
        var tried = new[] { "ProgramFiles", "ProgramFiles(x86)", "LocalAppData" }.Select(Environment.GetEnvironmentVariable).OfType<string>()
            .Select(d => System.IO.Path.Combine(d.EndsWith("Local", StringComparison.OrdinalIgnoreCase) ? System.IO.Path.Combine(d, "Programs") : d, "Git", "bin", "bash.exe")).ToList();
        if (tried.FirstOrDefault(File.Exists) is { } known) return Config(known);
        // git.exe lies in <root>\cmd, <root>\bin or <root>\mingw64\bin.
        if (FindOnPath("git.exe") is { } git)
            for (var d = System.IO.Path.GetDirectoryName(git); d is not null; d = System.IO.Path.GetDirectoryName(d))
                if (File.Exists(System.IO.Path.Combine(d, "bin", "bash.exe")) && File.Exists(System.IO.Path.Combine(d, "usr", "bin", "sh.exe"))) return Config(System.IO.Path.Combine(d, "bin", "bash.exe"));
        if (FindOnPath("bash.exe") is { } any) return Config(any);
        throw new FileNotFoundException("No bash shell found. Options:\n  1. Install Git for Windows: https://git-scm.com/download/win\n  2. Add your bash to PATH (Cygwin, MSYS2, etc.)\n  3. Set shellPath in settings.json\n  4. Use the powershell tool instead: \"defaultTools\": [\"-bash\", \"+powershell\"]\n\nSearched:\n" + string.Join("\n", tried.Select(t => "  " + t)));
    }

    static ShellConfig Config(string path)
    {
        if (!OperatingSystem.IsWindows() || !System.IO.Path.GetFileName(path).StartsWith("bash", StringComparison.OrdinalIgnoreCase)) return new(path, ["-c"]);
        // The launchers in System32 and WindowsApps start WSL, which does not get Windows environment variables.
        if (path.Contains(@"\System32\", StringComparison.OrdinalIgnoreCase) || path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)) return new(path, ["-s"], ViaStdin: true);
        return new(path, ["-c", $"eval -- \"unset {CommandVariable}; ${CommandVariable}\""], ViaEnv: true);
    }

    public static ShellConfig PowerShell()
    {
        var p = FindOnPath(OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh");
        if (p is null && OperatingSystem.IsWindows())
        {
            var seven = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe");
            p = File.Exists(seven) ? seven : System.IO.Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        }
        return new(p ?? throw new FileNotFoundException("PowerShell (pwsh) was not found on PATH"), ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command"]);
    }

    /// <summary>Adapts a command for PowerShell: UTF-8 output, and the exit code of 5.1, which reports native stderr output as failure.</summary>
    public static string PowerShellCommand(string command, ShellConfig shell) =>
        "try { [Console]::OutputEncoding=[System.Text.Encoding]::UTF8 } catch {}\n" + command
        + (shell.Path.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase) && !command.EndsWith('`')
            ? "\n;\nif ($?) { exit 0 }\nif (($LASTEXITCODE -eq 0) -and (\"$($Error[0].FullyQualifiedErrorId)\" -like \"NativeCommandError*\")) { exit 0 }\nexit 1" : "");

    /// <summary>Runs a command and returns its exit code. Throws <see cref="OperationCanceledException"/> on abort and <see cref="ShellTimeoutException"/> on timeout.</summary>
    public static async Task<int> RunAsync(ShellConfig shell, string command, string cwd, Action<byte[]> onData, TimeSpan? timeout = null, IReadOnlyDictionary<string, string?>? env = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!Directory.Exists(cwd)) throw new DirectoryNotFoundException($"Working directory does not exist: {cwd}");
        var psi = new ProcessStartInfo(shell.Path) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in shell.Args) psi.ArgumentList.Add(a);
        if (!shell.ViaEnv && !shell.ViaStdin) psi.ArgumentList.Add(command);
        foreach (var (k, v) in env ?? new Dictionary<string, string?>()) if (v is null) psi.Environment.Remove(k); else psi.Environment[k] = v;
        if (shell.ViaEnv) psi.Environment[CommandVariable] = command;
        // Tools that page or prompt would hang without a terminal.
        psi.Environment.TryAdd("GIT_TERMINAL_PROMPT", "0");
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start " + shell.Path);
        lock (Running) Running.Add(p);
        try
        {
            if (shell.ViaStdin) await p.StandardInput.WriteAsync(command);
            p.StandardInput.Close();
            var gate = new Lock(); var open = true;
            async Task Pump(Stream s)
            {
                var buf = new byte[16384];
                try { int n; while ((n = await s.ReadAsync(buf)) > 0) lock (gate) { if (!open) return; onData(buf[..n]); } }
                catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
            }
            var pumps = Task.WhenAll(Pump(p.StandardOutput.BaseStream), Pump(p.StandardError.BaseStream));
            var activity = pumps;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (timeout is { } t) stop.CancelAfter(t);
            try
            {
                await WaitExit(p, stop.Token);
                // Background processes may hold the pipes open. Without a timeout, give them a moment and return.
                if (timeout is null) await Task.WhenAny(pumps, Task.Delay(250, stop.Token)); else await pumps.WaitAsync(stop.Token);
            }
            catch (OperationCanceledException)
            {
                int? exited = p.HasExited ? p.ExitCode : null;
                Kill(p);
                await Task.WhenAny(Task.WhenAll(pumps, p.WaitForExitAsync(CancellationToken.None)), Task.Delay(2000, CancellationToken.None));
                ct.ThrowIfCancellationRequested();
                throw new ShellTimeoutException(timeout!.Value.TotalSeconds, exited);
            }
            finally { lock (gate) open = false; }
            return p.ExitCode;
        }
        finally { lock (Running) Running.Remove(p); }
    }

    // WaitForExitAsync also waits for redirected streams in some cases, so poll the process itself.
    static async Task WaitExit(Process p, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        p.EnableRaisingEvents = true;
        p.Exited += (_, _) => tcs.TrySetResult();
        if (p.HasExited) return;
        await tcs.Task.WaitAsync(ct);
    }

    static void Kill(Process p) { try { p.Kill(true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or AggregateException) { } }
}

/// <summary>Collects command output: keeps the tail in memory and writes everything to a temporary file once it is large.</summary>
public sealed class OutputBuffer(string prefix)
{
    const int Keep = Truncate.MaxBytes * 2;
    readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    readonly StringBuilder _tail = new();
    readonly Lock _lock = new();
    FileStream? _file;
    long _bytes, _lines;
    long _lineBytes, _lastLineBytes;
    MemoryStream? _head = new();
    public string? File { get; private set; }
    public string? FileError { get; private set; }

    public void Append(byte[] data)
    {
        lock (_lock)
        {
            _bytes += data.Length;
            foreach (var b in data) if (b == '\n') { _lines++; _lastLineBytes = _lineBytes; _lineBytes = 0; } else _lineBytes++;
            var chars = new char[_decoder.GetCharCount(data, 0, data.Length)];
            _decoder.GetChars(data, 0, data.Length, chars, 0);
            _tail.Append(chars);
            if (_file is not null) Write(data);
            else if (_head is not null) { _head.Write(data); if (_bytes > Truncate.MaxBytes || _lines > Truncate.MaxLines) Spill(); }
            if (_tail.Length > Keep * 2) _tail.Remove(0, _tail.Length - Keep);
        }
    }

    void Spill()
    {
        try
        {
            File = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}.log");
            var o = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read };
            if (!OperatingSystem.IsWindows()) o.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            _file = new(File, o);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { FileError = e.Message; File = null; }
        if (_head is not null) Write(_head.ToArray());
        _head = null;
    }

    void Write(byte[] d) { try { _file?.Write(d); } catch (IOException e) { FileError = e.Message; File = null; _file?.Dispose(); _file = null; } }
    public void Close() { lock (_lock) { _file?.Dispose(); _file = null; } }

    /// <summary>The visible end of the output, cleaned of escape sequences.</summary>
    public (Truncation T, string Text) Snapshot(string empty = "(no output)")
    {
        lock (_lock)
        {
            var t = Truncate.Tail(Clean(_tail.ToString()));
            var total = (int)Math.Min(int.MaxValue, _lines + (_lineBytes > 0 ? 1 : 0));
            if (_bytes > Truncate.MaxBytes || _lines > Truncate.MaxLines)
                t = t with { TotalLines = Math.Max(total, t.OutputLines), TotalBytes = _bytes, By = t.By ?? "bytes" };
            var text = t.Content.Length > 0 ? t.Content : empty;
            if (t.Truncated)
            {
                var full = File is not null ? $"Full output: {File}" : $"Could not save the full output: {FileError}";
                var first = t.TotalLines - t.OutputLines + 1;
                text += t.PartialLine
                    ? $"\n\n[Showing last {Truncate.Size(Encoding.UTF8.GetByteCount(t.Content))} of line {first} (line is {Truncate.Size(Math.Max(_lineBytes, _lastLineBytes))}). {full}]"
                    : $"\n\n[Showing lines {first}-{t.TotalLines} of {t.TotalLines}{(t.By == "bytes" ? $" ({Truncate.Size(Truncate.MaxBytes)} limit)" : "")}. {full}]";
            }
            return (t, text);
        }
    }

    /// <summary>All output up to a limit, for programmatic callers.</summary>
    public (string Text, bool Truncated) Full(int max)
    {
        lock (_lock)
        {
            if (_head is not null) return (Clean(Encoding.UTF8.GetString(_head.ToArray())), false);
            if (File is null) return (Clean(_tail.ToString()), true);
            using var s = new FileStream(File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buf = new byte[Math.Min(max, s.Length)];
            s.ReadExactly(buf);
            return (Clean(Encoding.UTF8.GetString(buf)), s.Length > max);
        }
    }

    /// <summary>Removes escape sequences and control characters, and applies carriage returns the way a terminal shows progress lines.</summary>
    public static string Clean(string s)
    {
        if (s.Contains('\u001b')) s = System.Text.RegularExpressions.Regex.Replace(s, @"\x1b(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1b]*(?:\x07|\x1b\\)|[PX^_][^\x1b]*\x1b\\|[ -/]*[0-~])", "");
        s = s.Replace("\r\n", "\n");
        if (s.Contains('\r')) s = string.Join('\n', s.Split('\n').Select(l => { l = l.TrimEnd('\r'); return l[(l.LastIndexOf('\r') + 1)..]; }));
        return s.Any(c => c < ' ' && c is not ('\n' or '\t')) ? string.Concat(s.Where(c => c >= ' ' || c is '\n' or '\t')) : s;
    }
}
