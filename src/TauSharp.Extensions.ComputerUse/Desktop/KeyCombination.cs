namespace TauSharp.Extensions.ComputerUse;

/// <summary>Keys pressed together, such as <c>ctrl+shift+s</c>.</summary>
/// <param name="Modifiers">Any of <c>ctrl</c>, <c>alt</c>, <c>shift</c> and <c>win</c>.</param>
/// <param name="Key">A name from <see cref="Names"/>, a single character, or null when only modifiers are pressed.</param>
public sealed record KeyCombination(IReadOnlyList<string> Modifiers, string? Key)
{
    static readonly Dictionary<string, string> ModifierNames = new()
    {
        ["ctrl"] = "ctrl", ["control"] = "ctrl", ["alt"] = "alt", ["option"] = "alt", ["shift"] = "shift",
        ["win"] = "win", ["windows"] = "win", ["super"] = "win", ["meta"] = "win", ["cmd"] = "win",
    };

    /// <summary>Other spellings that models use.</summary>
    static readonly Dictionary<string, string> Aliases = new()
    {
        ["return"] = "enter", ["esc"] = "escape", ["del"] = "delete", ["ins"] = "insert", ["back"] = "backspace", ["pgup"] = "pageup", ["pgdn"] = "pagedown",
        ["page_up"] = "pageup", ["page_down"] = "pagedown", ["arrowup"] = "up", ["arrowdown"] = "down", ["arrowleft"] = "left", ["arrowright"] = "right",
        ["spacebar"] = "space", ["plus"] = "+", ["minus"] = "-",
    };

    public static IReadOnlyCollection<string> Names { get; } =
        new HashSet<string>(["enter", "escape", "tab", "space", "backspace", "delete", "insert", "home", "end", "pageup", "pagedown", "up", "down", "left", "right", "printscreen", "menu",
            .. Enumerable.Range(1, 12).Select(n => "f" + n)]);

    public static KeyCombination Parse(string text)
    {
        var trimmed = text.Trim();
        // "ctrl++" and "+" mean the plus key.
        var parts = trimmed == "+" ? ["plus"] : (trimmed.EndsWith("++", StringComparison.Ordinal) ? trimmed[..^1] + "plus" : trimmed).Split('+', StringSplitOptions.TrimEntries);
        var modifiers = new List<string>();
        string? key = null;
        foreach (var part in parts)
        {
            var name = part.ToLowerInvariant();
            if (ModifierNames.TryGetValue(name, out var modifier)) { if (!modifiers.Contains(modifier)) modifiers.Add(modifier); continue; }
            name = Aliases.GetValueOrDefault(name, name);
            if (key is not null) throw new ArgumentException($"\"{text}\" has more than one key besides modifiers. Press one combination at a time.");
            if (!Names.Contains(name) && name.Length != 1) throw new ArgumentException($"Unknown key \"{part}\". Use a single character, ctrl, alt, shift, win, or one of: {string.Join(", ", Names)}.");
            key = name;
        }
        var result = new KeyCombination(modifiers, key);
        if (key == "escape" && modifiers.Contains("ctrl") && modifiers.Contains("alt")) throw new ArgumentException("Ctrl+Alt+Escape is reserved for the user, to stop you.");
        return result;
    }
}
