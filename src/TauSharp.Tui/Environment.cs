namespace TauSharp.Tui;

/// <summary>Environment variables that describe the terminal. Tests replace the lookup.</summary>
internal static class Env
{
    internal static Func<string, string?>? Override { get; set; }

    public static string? Get(string name) => Override is null ? Environment.GetEnvironmentVariable(name) : Override(name);

    /// <summary>A setting of this library: <c>TAUSHARP_X</c>, or <c>PI_X</c> so that a setup made for pi keeps working.</summary>
    public static string? Setting(string name) => Get("TAUSHARP_" + name) ?? Get("PI_" + name);

    public static bool Has(string name) => !string.IsNullOrEmpty(Get(name));

    public static bool IsSsh => Has("SSH_CONNECTION") || Has("SSH_CLIENT") || Has("SSH_TTY");

    /// <summary>Windows Terminal on this computer. Over SSH the variable describes another machine.</summary>
    public static bool IsLocalWindowsTerminal => Has("WT_SESSION") && !IsSsh;
}
