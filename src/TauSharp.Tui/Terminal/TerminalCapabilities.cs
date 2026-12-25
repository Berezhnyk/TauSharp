using System.Diagnostics;

namespace TauSharp.Tui;

public enum ImageProtocol { None, Kitty, ITerm2, Sixel }

/// <summary>What the terminal can show.</summary>
public sealed record TerminalCapabilities(ImageProtocol Images, bool TrueColor, bool Hyperlinks)
{
    private static TerminalCapabilities? s_current;
    private static (ImageProtocol? Images, bool? TrueColor, bool? Hyperlinks) s_overrides;

    /// <summary>The capabilities in use: detected from the environment, with overrides applied.</summary>
    public static TerminalCapabilities Current
    {
        get
        {
            var current = s_current ??= DetectWithOverrides();
            return OnlyKittyImages && current.Images != ImageProtocol.Kitty ? current with { Images = ImageProtocol.None } : current;
        }
        set => s_current = value;
    }

    /// <summary>Set in fullscreen mode, which redraws rows one by one. Only the Kitty protocol can show an uploaded image again.</summary>
    internal static bool OnlyKittyImages { get; set; }

    private static TerminalCapabilities DetectWithOverrides()
    {
        var hyperlinks = s_overrides.Hyperlinks;
        var detected = Detect(hyperlinks is { } value ? () => value : null);
        return new(s_overrides.Images ?? detected.Images, s_overrides.TrueColor ?? detected.TrueColor, hyperlinks ?? detected.Hyperlinks);
    }

    /// <summary>Raised when the terminal itself reports more than the environment showed. Rendered output has to be made again.</summary>
    public static event Action? Changed;

    public TerminalColorMode ColorMode => TrueColor ? TerminalColorMode.TrueColor : TerminalColorMode.Indexed256;

    /// <summary>Replaces detected capabilities, for example with the user's settings. Null keeps the detected value.</summary>
    public static void SetOverrides(ImageProtocol? images = null, bool? trueColor = null, bool? hyperlinks = null)
    {
        if (s_overrides == (images, trueColor, hyperlinks)) return;
        s_overrides = (images, trueColor, hyperlinks);
        s_current = null;
        Changed?.Invoke();
    }

    /// <summary>Drops what was detected, so that the next use detects again.</summary>
    public static void Reset() => s_current = null;

    /// <summary>
    /// Uses the reply to a device attributes request: attribute 4 means Sixel graphics. Windows Terminal 1.22 and later report it.
    /// </summary>
    internal static void ApplyDeviceAttributes(string reply)
    {
        _ = Current; // Detects on first use
        var current = s_current!;
        if (current.Images != ImageProtocol.None || s_overrides.Images is not null || ImageOverride() is not null || IsMultiplexer) return;
        if (!reply.TrimStart('\x1b', '[', '?').TrimEnd('c').Split(';').Skip(1).Contains("4")) return;
        s_current = current with { Images = ImageProtocol.Sixel };
        Changed?.Invoke();
    }

    private static bool IsMultiplexer
    {
        get
        {
            var term = Env.Get("TERM") ?? "";
            return Env.Has("TMUX") || Env.Has("ZELLIJ") || term.StartsWith("tmux", StringComparison.OrdinalIgnoreCase) || term.StartsWith("screen", StringComparison.OrdinalIgnoreCase);
        }
    }

    private static ImageProtocol? ImageOverride() => Env.Setting("IMAGE_PROTOCOL")?.ToLowerInvariant() switch
    {
        "kitty" => ImageProtocol.Kitty,
        "iterm2" => ImageProtocol.ITerm2,
        "sixel" => ImageProtocol.Sixel,
        "none" or "0" => ImageProtocol.None,
        _ => null,
    };

    private static bool? Flag(string name) => Env.Setting(name) switch { "1" => true, "0" => false, _ => null };

    /// <summary>Detects capabilities from environment variables.</summary>
    /// <param name="tmuxForwardsHyperlinks">Asks tmux by default.</param>
    public static TerminalCapabilities Detect(Func<bool>? tmuxForwardsHyperlinks = null)
    {
        var hyperlinks = Flag("HYPERLINKS");
        var detected = DetectFromEnvironment(hyperlinks is { } value ? () => value : tmuxForwardsHyperlinks ?? AskTmuxForHyperlinks);
        return new(ImageOverride() ?? detected.Images, Flag("TRUE_COLOR") ?? detected.TrueColor, hyperlinks ?? detected.Hyperlinks);
    }

    private static TerminalCapabilities DetectFromEnvironment(Func<bool> tmuxForwardsHyperlinks)
    {
        static string Lower(string name) => Env.Get(name)?.ToLowerInvariant() ?? "";
        string program = Lower("TERM_PROGRAM"), term = Lower("TERM"), colorTerm = Lower("COLORTERM");
        var trueColorHint = colorTerm is "truecolor" or "24bit" || term.EndsWith("-direct", StringComparison.Ordinal);
        TerminalCapabilities kitty = new(ImageProtocol.Kitty, true, true), modern = new(ImageProtocol.None, true, true);

        // Image protocols are unreliable below a multiplexer. tmux drops hyperlinks unless it says that it forwards them.
        if (Env.Has("TMUX") || term.StartsWith("tmux", StringComparison.Ordinal)) return new(ImageProtocol.None, trueColorHint, tmuxForwardsHyperlinks());
        // screen drops 24-bit color unless an option is set, which an inherited COLORTERM cannot tell.
        if (term.StartsWith("screen", StringComparison.Ordinal)) return new(ImageProtocol.None, term.EndsWith("-direct", StringComparison.Ordinal), false);
        // Before the outer terminals, whose variables leak into its panes.
        if (program == "herdr") return kitty with { TrueColor = trueColorHint };
        if (program is "rex" or "kitty" or "ghostty" or "wezterm" or "warpterminal"
            || program == "orca" && Env.Get("ORCA_IMAGE_PROTOCOL") == "kitty"
            || Env.Has("KITTY_WINDOW_ID") || term.Contains("ghostty") || Env.Has("GHOSTTY_RESOURCES_DIR") || Env.Has("WEZTERM_PANE")
            || Env.Has("WARP_SESSION_ID") || Env.Has("WARP_TERMINAL_SESSION_UUID"))
            return kitty;
        if (Env.Has("ITERM_SESSION_ID") || program == "iterm.app") return kitty with { Images = ImageProtocol.ITerm2 };
        // Windows Terminal: Sixel support is found through its device attributes, because older versions lack it.
        if (Env.Has("WT_SESSION")) return modern;
        if (program is "alacritty" or "vscode" or "zed" || term.StartsWith("alacritty", StringComparison.Ordinal) || Env.Has("ALACRITTY_WINDOW_ID")) return modern;
        if (Lower("TERMINAL_EMULATOR") == "jetbrains-jediterm") return modern with { Hyperlinks = false };
        // Windows consoles know 24-bit color, also when WT_SESSION is not set.
        if (OperatingSystem.IsWindows()) return modern with { Hyperlinks = false };
        // Unknown terminals may swallow a hyperlink, and its address with it.
        return new(ImageProtocol.None, trueColorHint, false);
    }

    private static bool AskTmuxForHyperlinks()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("tmux", ["display-message", "-p", "#{client_termfeatures}"])
            {
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true,
            });
            if (process is null) return false;
            if (!process.WaitForExit(250)) { process.Kill(); return false; }
            return process.StandardOutput.ReadToEnd().Split(',', StringSplitOptions.TrimEntries).Contains("hyperlinks");
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return false; }
    }

    // Wrapping repeats the address on every line, so a huge one would grow without bounds. Real addresses are far shorter.
    private const int MaxHyperlinkLength = 8192;

    /// <summary>Makes text a clickable link (OSC 8).</summary>
    public static string Hyperlink(string text, string url) => url.Length > MaxHyperlinkLength ? text : $"\x1b]8;;{url}\x1b\\{text}\x1b]8;;\x1b\\";
}
