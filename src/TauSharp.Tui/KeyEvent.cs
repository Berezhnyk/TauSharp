namespace TauSharp.Tui;

public enum KeyPhase { Press, Repeat, Release }

/// <summary>
/// A decoded key press. <see cref="Key"/> uses the names of <c>keybindings.json</c>: modifiers in the order <c>ctrl</c>, <c>shift</c>,
/// <c>alt</c>, <c>super</c>, then the key, for example <c>ctrl+shift+p</c>, <c>enter</c>, <c>pageUp</c> or <c>a</c>.
/// </summary>
/// <param name="Text">Text to insert. Null for keys that do not type anything.</param>
/// <param name="IsPaste">True when <paramref name="Text"/> was pasted; <paramref name="Key"/> is then empty.</param>
public readonly record struct KeyEvent(string Key, string? Text = null, bool IsPaste = false, KeyPhase Phase = KeyPhase.Press)
{
    public static KeyEvent Paste(string text) => new("", text, true);
}
