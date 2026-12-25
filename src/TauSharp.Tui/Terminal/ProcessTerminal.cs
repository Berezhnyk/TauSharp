using System.Text.RegularExpressions;

namespace TauSharp.Tui;

/// <summary>The terminal this process runs in.</summary>
public sealed partial class ProcessTerminal(IUiDispatcher dispatcher) : ITerminal
{
    private const string ProgressActive = "\x1b]9;4;3\a", ProgressClear = "\x1b]9;4;0\a";
    // Kitty flags: 1 disambiguate, 2 report press, repeat and release, 4 report shifted and base layout keys.
    private const string KittyQuery = "\x1b[>7u\x1b[?u", KittyPop = "\x1b[<u", DeviceAttributesQuery = "\x1b[c";
    private const string ModifyOtherKeysOn = "\x1b[>4;2m", ModifyOtherKeysOff = "\x1b[>4;0m";
    private const string PasteOn = "\x1b[?2004h", PasteOff = "\x1b[?2004l";

    [GeneratedRegex(@"^\x1b\[\?(\d+)u$")]
    private static partial Regex KittyReply { get; }

    [GeneratedRegex(@"^\x1b\[\?[\d;]*c$")]
    internal static partial Regex DeviceAttributesReply { get; }

    private readonly ConsoleDevice _device = ConsoleDevice.Create();
    private readonly string? _writeLog = ResolveWriteLog();
    private InputSequencer? _sequencer;
    private Action<string>? _onInput;
    private int _session; // Input that was queued before a stop must not reach the next start
    private bool _kittyPushed, _modifyOtherKeys;
    private int _pendingDeviceAttributes; // Replies owed to our own queries. Others belong to someone else.
    private IDisposable? _progress;
    private ProgramStatus? _status;
    private bool _statusSupported, _statusPending;
    private TimeSpan _lastInput;
    private bool _draining;

    public int Columns => _device.Size is { Columns: > 0 } size ? size.Columns : int.TryParse(Env.Get("COLUMNS"), out var columns) && columns > 0 ? columns : 80;
    public int Rows => _device.Size is { Rows: > 0 } size ? size.Rows : int.TryParse(Env.Get("LINES"), out var rows) && rows > 0 ? rows : 24;

    private static string? ResolveWriteLog()
    {
        var path = Env.Setting("TUI_WRITE_LOG");
        if (string.IsNullOrEmpty(path)) return null;
        return Directory.Exists(path) ? Path.Combine(path, $"tui-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}-{Environment.ProcessId}.log") : path;
    }

    public void Start(Action<string> onInput, Action onResize)
    {
        _onInput = onInput;
        _draining = false;
        var session = ++_session;
        _sequencer = new(dispatcher, HandleSequence, text => Forward($"\x1b[200~{text}\x1b[201~")) { EscapeTimeout = InputSequencer.DefaultEscapeTimeout };
        _device.Start(
            data => dispatcher.Post(() => { if (session == _session) { _lastInput = dispatcher.Now; _sequencer?.Process(data); } }),
            () => dispatcher.Post(() => { if (session == _session) onResize(); }));

        var statusSetting = Env.Setting("PROGRAM_STATUS");
        _statusSupported = statusSetting == "1";
        _statusPending = statusSetting is not ("0" or "1");
        _kittyPushed = true;
        _pendingDeviceAttributes++;
        // All terminals answer the last query, and in order. So its reply means that the ones before are not supported.
        Write(PasteOn + KittyQuery + (_statusPending ? ProgramStatus.Query : "") + DeviceAttributesQuery);
        WriteStatus();
    }

    private void HandleSequence(string sequence)
    {
        if (ProgramStatus.IsReply(sequence))
        {
            if (!_statusPending) return;
            _statusPending = false;
            _statusSupported = true;
            WriteStatus();
            return;
        }
        if (KittyReply.Match(sequence) is { Success: true } kitty)
        {
            if (kitty.Groups[1].ValueSpan is "0") EnableModifyOtherKeys();
            else
            {
                DisableModifyOtherKeys();
                Keys.KittyProtocolActive = true;
            }
            return;
        }
        if (_pendingDeviceAttributes > 0 && DeviceAttributesReply.IsMatch(sequence))
        {
            if (--_pendingDeviceAttributes == 0) _statusPending = false;
            if (!Keys.KittyProtocolActive) EnableModifyOtherKeys();
            TerminalCapabilities.ApplyDeviceAttributes(sequence);
            return;
        }
        // The Windows console and some setups of Apple's terminal send the same bytes for Enter and Shift+Enter.
        if (sequence is "\r" or "\x1b\r" && (OperatingSystem.IsWindows() || Env.Get("TERM_PROGRAM") == "Apple_Terminal") && !Env.IsSsh && _device.IsShiftPressed)
            sequence = "\x1b[13;2u";
        Forward(sequence);
    }

    private void Forward(string sequence)
    {
        if (!_draining) _onInput?.Invoke(sequence);
    }

    private void EnableModifyOtherKeys()
    {
        if (Keys.KittyProtocolActive || _modifyOtherKeys) return;
        Write(ModifyOtherKeysOn);
        _modifyOtherKeys = true;
    }

    private void DisableModifyOtherKeys()
    {
        if (!_modifyOtherKeys) return;
        Write(ModifyOtherKeysOff);
        _modifyOtherKeys = false;
    }

    private void DisableKeyboardProtocols()
    {
        if (_kittyPushed || Keys.KittyProtocolActive) Write(KittyPop);
        _kittyPushed = Keys.KittyProtocolActive = false;
        DisableModifyOtherKeys();
    }

    public async Task DrainInputAsync(TimeSpan? maximum = null, TimeSpan? idle = null)
    {
        DisableKeyboardProtocols();
        _draining = true;
        var end = dispatcher.Now + (maximum ?? TimeSpan.FromSeconds(1));
        var quiet = idle ?? TimeSpan.FromMilliseconds(50);
        _lastInput = dispatcher.Now;
        while (dispatcher.Now < end && dispatcher.Now - _lastInput < quiet)
        {
            var waited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dispatcher.Schedule(quiet - (dispatcher.Now - _lastInput), waited.SetResult);
            await waited.Task;
        }
    }

    public void Stop()
    {
        if (_onInput is null) return;
        if (_progress is not null) SetProgress(false);
        if (_statusSupported && _status is not null) Write(new ProgramStatus(ProgramState.Clear).ToSequence());
        _statusSupported = _statusPending = false;
        Write(PasteOff);
        DisableKeyboardProtocols();
        _onInput = null;
        _session++;
        _sequencer?.Dispose();
        _sequencer = null;
        _device.Stop();
    }

    public void RestoreOnExit(string before, string after)
    {
        if (_onInput is null) return;
        _device.Write(before + (_progress is null ? "" : ProgressClear) + PasteOff
            + (_kittyPushed || Keys.KittyProtocolActive ? KittyPop : "") + (_modifyOtherKeys ? ModifyOtherKeysOff : "") + after);
        _device.Stop();
    }

    public void Write(string data)
    {
        _device.Write(data);
        if (_writeLog is null) return;
        try { File.AppendAllText(_writeLog, data); }
        catch (IOException) { } // The log is a debugging aid
        catch (UnauthorizedAccessException) { }
    }

    public void SetProgress(bool active)
    {
        _progress?.Dispose();
        _progress = null;
        Write(active ? ProgressActive : ProgressClear);
        // Terminals drop the indicator when it is not repeated.
        if (active) _progress = dispatcher.ScheduleRepeating(TimeSpan.FromSeconds(1), () => Write(ProgressActive));
    }

    public void SetProgramStatus(ProgramStatus status)
    {
        _status = status.State == ProgramState.Clear ? null : status;
        if (_statusSupported) Write(status.ToSequence());
    }

    private void WriteStatus()
    {
        if (_statusSupported && _status is not null) Write(_status.ToSequence());
    }
}
