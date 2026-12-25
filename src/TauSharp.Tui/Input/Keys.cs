using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TauSharp.Tui;

/// <summary>
/// Turns terminal input sequences into <see cref="KeyEvent"/>s. Understands legacy sequences, xterm's modifyOtherKeys and the Kitty
/// keyboard protocol.
/// </summary>
public static partial class Keys
{
    private const int Shift = 1, Alt = 2, Ctrl = 4, Super = 8, Locks = 64 + 128;
    private const string Symbols = "`-=[]\\;',./!@#$%^&*()_+|~{}:<>?";
    private const string ShiftedSymbols = "~!@#$%^&*()_+|{}:<>?";

    private static readonly string[] SpecialKeys =
    [
        "escape", "enter", "tab", "space", "backspace", "delete", "insert", "clear", "home", "end", "pageUp", "pageDown",
        "up", "down", "left", "right", "f1", "f2", "f3", "f4", "f5", "f6", "f7", "f8", "f9", "f10", "f11", "f12",
    ];

    private static readonly FrozenDictionary<string, string> KeyNames = SpecialKeys.Select(key => (Alias: key, Key: key))
        .Append(("esc", "escape")).Append(("return", "enter")).ToFrozenDictionary(pair => pair.Item1, pair => pair.Item2, StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether the terminal confirmed the Kitty protocol. Then ambiguous legacy bytes are no longer read as other keys.</summary>
    public static bool KittyProtocolActive { get; internal set; }

    private static readonly FrozenDictionary<string, string> LegacySequences = BuildLegacySequences();

    private static FrozenDictionary<string, string> BuildLegacySequences()
    {
        var map = new Dictionary<string, string>
        {
            ["\x1b"] = "escape", ["\t"] = "tab", ["\r"] = "enter", ["\x1bOM"] = "enter", [" "] = "space", ["\x7f"] = "backspace",
            ["\0"] = "ctrl+space", ["\x1c"] = "ctrl+\\", ["\x1d"] = "ctrl+]", ["\x1e"] = "ctrl+^", ["\x1f"] = "ctrl+-", ["\x1b[Z"] = "shift+tab",
            ["\x1b\x1b"] = "ctrl+alt+[", ["\x1b\x1c"] = "ctrl+alt+\\", ["\x1b\x1d"] = "ctrl+alt+]", ["\x1b\x1f"] = "ctrl+alt+-",
            ["\x1b\x7f"] = "alt+backspace", ["\x1b\b"] = "alt+backspace",
        };
        void Add(string key, params string[] sequences) { foreach (var sequence in sequences) map["\x1b" + sequence] = key; }
        // The first three are arrow-style: CSI and SS3 when plain, lower case CSI with shift and lower case SS3 with ctrl (rxvt).
        foreach (var (key, letter) in new[] { ("up", 'A'), ("down", 'B'), ("right", 'C'), ("left", 'D'), ("clear", 'E') })
        {
            Add(key, "[" + letter, "O" + letter);
            Add("shift+" + key, "[" + char.ToLowerInvariant(letter));
            Add("ctrl+" + key, "O" + char.ToLowerInvariant(letter));
        }
        foreach (var (key, number) in new[] { ("insert", 2), ("delete", 3), ("pageUp", 5), ("pageDown", 6), ("home", 7), ("end", 8) })
        {
            Add(key, $"[{number}~");
            Add("shift+" + key, $"[{number}$");
            Add("ctrl+" + key, $"[{number}^");
        }
        Add("home", "[H", "OH", "[1~");
        Add("end", "[F", "OF", "[4~");
        Add("pageUp", "[[5~");
        Add("pageDown", "[[6~");
        for (var i = 0; i < 4; i++) Add($"f{i + 1}", $"O{(char)('P' + i)}", $"[{11 + i}~");
        for (var i = 0; i < 5; i++) Add($"f{i + 1}", $"[[{(char)('A' + i)}");
        foreach (var (key, number) in new[] { ("f5", 15), ("f6", 17), ("f7", 18), ("f8", 19), ("f9", 20), ("f10", 21), ("f11", 23), ("f12", 24) })
            Add(key, $"[{number}~");
        for (var c = 1; c <= 26; c++)
        {
            var letter = (char)(c + 96);
            map.TryAdd(((char)c).ToString(), "ctrl+" + letter);
            map.TryAdd("\x1b" + (char)c, "ctrl+alt+" + letter);
        }
        for (var c = '!'; c <= '~'; c++)
        {
            if (c is '[' or ']' or 'O' or 'P' or '_') continue; // These start longer sequences; handled below when alone.
            map.TryAdd("\x1b" + c, char.IsAsciiLetterUpper(c) ? "shift+alt+" + char.ToLowerInvariant(c) : "alt+" + c);
        }
        Add("alt+[", "["); Add("alt+]", "]"); Add("alt+_", "_"); Add("shift+alt+o", "O"); Add("shift+alt+p", "P");
        map["\x1b "] = "alt+space";
        map["\x1b\r"] = "alt+enter";
        return map.ToFrozenDictionary();
    }

    /// <summary>
    /// Other names of a key that legacy terminals cannot tell apart from it: for example, Alt+Left arrives as Alt+B on some of them,
    /// and Ctrl+J is the same byte as a line feed.
    /// </summary>
    private static string? LegacyAlias(string key) => key switch
    {
        "ctrl+j" => "enter",
        "enter" => "ctrl+m",
        "tab" => "ctrl+i",
        "escape" => "ctrl+[",
        "ctrl+h" => "backspace",
        "ctrl+-" => "ctrl+_",
        "alt+b" or "shift+alt+b" => "alt+left",
        "alt+f" or "shift+alt+f" => "alt+right",
        "alt+p" => "alt+up",
        "alt+n" => "alt+down",
        _ => null,
    };

    /// <summary>Whether a key press is the key named by <paramref name="keyId"/>, for example <c>ctrl+shift+p</c>. The order of modifiers does not matter.</summary>
    public static bool Matches(this KeyEvent key, string keyId) => MatchesNormalized(key, Normalize(keyId));

    internal static bool MatchesNormalized(KeyEvent key, string normalizedId)
    {
        if (key.IsPaste || key.Key.Length == 0) return false;
        if (key.Key == normalizedId) return true;
        return !KittyProtocolActive && LegacyAlias(key.Key) == normalizedId;
    }

    /// <summary>Writes a key id the way <see cref="KeyEvent.Key"/> does: modifiers in a fixed order, full key names, lower case letters.</summary>
    public static string Normalize(string keyId)
    {
        var modifiers = 0;
        var rest = keyId.AsSpan().Trim();
        while (rest.IndexOf('+') is > 0 and var plus)
        {
            var bit = rest[..plus].Trim() switch
            {
                var m when m.Equals("ctrl", StringComparison.OrdinalIgnoreCase) || m.Equals("control", StringComparison.OrdinalIgnoreCase) => Ctrl,
                var m when m.Equals("shift", StringComparison.OrdinalIgnoreCase) => Shift,
                var m when m.Equals("alt", StringComparison.OrdinalIgnoreCase) || m.Equals("option", StringComparison.OrdinalIgnoreCase) => Alt,
                var m when m.Equals("super", StringComparison.OrdinalIgnoreCase) || m.Equals("cmd", StringComparison.OrdinalIgnoreCase) => Super,
                _ => 0,
            };
            if (bit == 0) break;
            modifiers |= bit;
            rest = rest[(plus + 1)..].TrimStart();
        }
        var key = rest.ToString();
        return Format(KeyNames.GetValueOrDefault(key) ?? key.ToLowerInvariant(), modifiers);
    }

    private static string Format(string key, int modifiers)
    {
        if ((modifiers & (Shift | Alt | Ctrl | Super)) == 0) return key;
        return ((modifiers & Ctrl) != 0 ? "ctrl+" : "") + ((modifiers & Shift) != 0 ? "shift+" : "")
            + ((modifiers & Alt) != 0 ? "alt+" : "") + ((modifiers & Super) != 0 ? "super+" : "") + key;
    }

    // Kitty: ESC [ code : shifted : base ; modifiers : event u
    [GeneratedRegex(@"^\x1b\[(\d+)(?::(\d*))?(?::(\d+))?(?:;(\d+))?(?::(\d+))?u$")]
    private static partial Regex KittyKey { get; }

    // Functional keys with modifiers: ESC [ 1 ; modifiers : event letter, and ESC [ number ; modifiers : event ~
    [GeneratedRegex(@"^\x1b\[(?:1;(\d+)(?::(\d+))?)?([ABCDEHFPQS])$")]
    private static partial Regex ModifiedLetterKey { get; }

    [GeneratedRegex(@"^\x1b\[(\d+)(?:;(\d+))?(?::(\d+))?~$")]
    private static partial Regex ModifiedTildeKey { get; }

    [GeneratedRegex(@"^\x1b\[27;(\d+);(\d+)~$")]
    private static partial Regex ModifyOtherKeysKey { get; }

    private static int Number(Group group, int missing) =>
        group.Length > 0 && int.TryParse(group.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : missing;

    private static KeyPhase Phase(Group group) => Number(group, 1) switch { 2 => KeyPhase.Repeat, 3 => KeyPhase.Release, _ => KeyPhase.Press };

    /// <summary>Decodes one complete input sequence. Returns null for sequences that are no key.</summary>
    public static KeyEvent? Decode(string data)
    {
        if (data.Length == 0) return null;
        if (data[0] == '\x1b' && data.Length > 2)
        {
            if (KittyKey.Match(data) is { Success: true } kitty)
                return FromCodePoint(Number(kitty.Groups[1], -1), Number(kitty.Groups[2], -1), Number(kitty.Groups[3], -1), Number(kitty.Groups[4], 1) - 1, Phase(kitty.Groups[5]));
            if (ModifiedLetterKey.Match(data) is { Success: true } letter)
            {
                var name = letter.Groups[3].ValueSpan[0] switch
                {
                    'A' => "up", 'B' => "down", 'C' => "right", 'D' => "left", 'E' => "clear", 'H' => "home", 'F' => "end", 'P' => "f1", 'Q' => "f2", _ => "f4",
                };
                return new(Format(name, Number(letter.Groups[1], 1) - 1), Phase: Phase(letter.Groups[2]));
            }
            if (ModifyOtherKeysKey.Match(data) is { Success: true } other)
            {
                int modifiers = Number(other.Groups[1], 1) - 1, code = Number(other.Groups[2], -1);
                // The code is the produced character, so a shifted symbol already contains its Shift.
                if ((modifiers & Shift) != 0 && code is > 32 and < 127 && ShiftedSymbols.Contains((char)code))
                    return new(Format(((char)code).ToString(), modifiers & ~Shift), Text(code, modifiers));
                return FromCodePoint(code, -1, -1, modifiers, KeyPhase.Press);
            }
            if (ModifiedTildeKey.Match(data) is { Success: true } tilde && TildeKey(Number(tilde.Groups[1], 0)) is { } tildeKey)
                return new(Format(tildeKey, Number(tilde.Groups[2], 1) - 1), Phase: Phase(tilde.Groups[3]));
        }

        if (KittyProtocolActive)
        {
            // With the protocol on, these are what terminal configurations map Shift+Enter to.
            if (data is "\x1b\r" or "\n") return new("shift+enter");
        }
        if (data == "\b") return new(Env.IsLocalWindowsTerminal ? "ctrl+backspace" : KittyProtocolActive ? "backspace" : "ctrl+h");
        if (LegacySequences.TryGetValue(data, out var key)) return new(key, data == " " ? " " : null);
        if (data[0] == '\x1b' || char.IsControl(data[0])) return null;
        return new(char.IsAsciiLetterUpper(data[0]) && data.Length == 1 ? "shift+" + data.ToLowerInvariant() : data, data);
    }

    private static string? TildeKey(int number) => number switch
    {
        1 or 7 => "home", 2 => "insert", 3 => "delete", 4 or 8 => "end", 5 => "pageUp", 6 => "pageDown",
        >= 11 and <= 15 => $"f{number - 10}", >= 17 and <= 21 => $"f{number - 11}", 23 or 24 => $"f{number - 12}",
        _ => null,
    };

    private static KeyEvent? FromCodePoint(int code, int shifted, int baseLayout, int modifiers, KeyPhase phase)
    {
        if (modifiers < 0) modifiers = 0;
        var text = Text((modifiers & Shift) != 0 && shifted > 0 ? shifted : code, modifiers);

        // "+" is Shift with the physical "=" key. Bindings name the produced symbol, so that Shift is part of it.
        var shiftedSymbol = NormalizeKeypad(shifted);
        if ((modifiers & Shift) != 0 && shiftedSymbol is > 32 and < 127 && Symbols.Contains((char)shiftedSymbol))
            return new(Format(((char)shiftedSymbol).ToString(), modifiers & ~Shift), text, Phase: phase);

        code = NormalizeKeypad(code);
        if (code is >= 'A' and <= 'Z' && (modifiers & Shift) != 0) code += 32;
        // The base layout key only names keys of other scripts: Ctrl+С (Cyrillic) is Ctrl+C. A Latin letter is what it says, also on Dvorak.
        var name = KeyName(code) ?? KeyName(baseLayout);
        if (name is null)
        {
            if (text is null) return null;
            name = text;
            modifiers &= ~Shift;
        }
        return new(Format(name, modifiers), text, Phase: phase);
    }

    private static string? KeyName(int code) => code switch
    {
        27 => "escape", 9 => "tab", 13 or 57414 => "enter", 32 => "space", 127 => "backspace",
        57417 => "left", 57418 => "right", 57419 => "up", 57420 => "down", 57421 => "pageUp", 57422 => "pageDown",
        57423 => "home", 57424 => "end", 57425 => "insert", 57426 => "delete", 57427 => "clear",
        > 32 and < 127 when char.IsAsciiLetterLower((char)code) || char.IsAsciiDigit((char)code) || Symbols.Contains((char)code) => ((char)code).ToString(),
        _ => null,
    };

    private static int NormalizeKeypad(int code) => code switch
    {
        >= 57399 and <= 57408 => code - 57399 + '0',
        57409 => '.', 57410 => '/', 57411 => '*', 57412 => '-', 57413 => '+', 57415 => '=', 57416 => ',',
        _ => code,
    };

    /// <summary>The character a key types: only without Ctrl, Alt and Super, and never for the protocol's private codes of functional keys.</summary>
    private static string? Text(int code, int modifiers)
    {
        if ((modifiers & ~(Shift | Locks)) != 0) return null;
        code = NormalizeKeypad(code);
        if (code < 32 || code is >= 0x7f and <= 0x9f or >= 57344 and <= 63743 || !Rune.IsValid(code)) return null;
        return new Rune(code).ToString();
    }
}
