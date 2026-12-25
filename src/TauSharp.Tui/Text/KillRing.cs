namespace TauSharp.Tui;

/// <summary>Deleted text that can be pasted back, as in Emacs. Consecutive deletions can grow one entry.</summary>
public sealed class KillRing
{
    private readonly LinkedList<string> _entries = [];

    public int Count => _entries.Count;

    /// <summary>The most recent entry.</summary>
    public string? Peek() => _entries.Last?.Value;

    /// <param name="prepend">When accumulating, puts the text in front (deletion backward) instead of behind.</param>
    /// <param name="accumulate">Grows the most recent entry instead of adding one.</param>
    public void Push(string text, bool prepend, bool accumulate = false)
    {
        if (text.Length == 0) return;
        if (accumulate && _entries.Last is { } last) last.Value = prepend ? text + last.Value : last.Value + text;
        else _entries.AddLast(text);
    }

    /// <summary>Moves the most recent entry to the front, so that the one before it is next.</summary>
    public void Rotate()
    {
        if (_entries.Count < 2) return;
        var last = _entries.Last!;
        _entries.RemoveLast();
        _entries.AddFirst(last);
    }
}
