namespace TauSharp.Tui;

/// <summary>What the interface needs from a terminal. All calls and callbacks happen on the dispatcher.</summary>
public interface ITerminal
{
    int Columns { get; }
    int Rows { get; }

    /// <param name="onInput">Gets one complete key or escape sequence at a time. Pasted text comes inside bracketed paste markers.</param>
    void Start(Action<string> onInput, Action onResize);
    void Stop();
    void Write(string data);

    /// <summary>Discards input until none arrives for a while, so that late key releases do not reach the shell.</summary>
    Task DrainInputAsync(TimeSpan? maximum = null, TimeSpan? idle = null);
    /// <summary>Restores the terminal while the process exits without <see cref="Stop"/>. Writes the given sequences around its own.</summary>
    void RestoreOnExit(string before, string after);

    void SetTitle(string title) => Write($"\x1b]0;{AnsiText.ReplaceControlCharacters(title)}\a");
    /// <summary>Shows or clears a progress indicator, for example in the taskbar.</summary>
    void SetProgress(bool active);
    /// <summary>Reports what the program is doing. Sent only to terminals that support it.</summary>
    void SetProgramStatus(ProgramStatus status);
    void HideCursor() => Write("\x1b[?25l");
    void ShowCursor() => Write("\x1b[?25h");
}
