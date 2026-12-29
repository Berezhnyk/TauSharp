namespace TauSharp.Desktop.Hosting;

/// <summary>
/// Makes <c>tau</c> and <c>tausharp</c> of the Mac app known in the terminal, with one line in the file that the user's shell reads
/// at the start. That needs no administrator, unlike a link in <c>/usr/local/bin</c>.
/// </summary>
/// <param name="folder">Has the commands.</param>
/// <param name="shell">Path of the user's shell.</param>
public sealed class TerminalCommands(string folder, string shell, string home)
{
    private const string Tag = "# Added by TauSharp";

    /// <summary>Null when this is not the installed Mac app.</summary>
    public static TerminalCommands? Current { get; } = CodingAgent.Installation.Current is CodingAgent.MacApp { IsInstalled: true } app
        ? new(app.CommandFolder, Environment.GetEnvironmentVariable("SHELL") ?? "/bin/zsh", CodingAgent.AppPaths.Home) : null;

    /// <summary>The file that gets the line.</summary>
    public string Profile { get; } = Path.GetFileName(shell) switch
    {
        "fish" => Path.Combine(home, ".config/fish/conf.d/tausharp.fish"),
        // Bash reads only the first of these, so a new .bash_profile would switch off a .profile.
        "bash" => new[] { ".bash_profile", ".bash_login", ".profile" }.Select(f => Path.Combine(home, f)) is var files ? files.FirstOrDefault(File.Exists) ?? files.First() : "",
        _ => Path.Combine(Environment.GetEnvironmentVariable("ZDOTDIR") is { Length: > 0 } d ? d : home, ".zprofile"),
    };

    private string Line => (Path.GetFileName(shell) == "fish" ? $"fish_add_path --path '{folder.Replace("\\", "\\\\").Replace("'", "\\'")}'" : $"export PATH='{folder.Replace("'", "'\\''")}':\"$PATH\"") + " " + Tag;

    public bool IsOn => File.Exists(Profile) && File.ReadLines(Profile).Contains(Line);

    /// <summary>Changes only the own line. Written in place, because the file can be a link into a folder of settings.</summary>
    public void Set(bool on)
    {
        var text = File.Exists(Profile) ? File.ReadAllText(Profile) : "";
        var kept = string.Join('\n', text.Split('\n').Where(l => !l.EndsWith(Tag, StringComparison.Ordinal)));
        if (on) kept += (kept.Length > 0 && !kept.EndsWith('\n') ? "\n" : "") + Line + "\n";
        if (kept == text) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Profile)!);
        File.WriteAllText(Profile, kept);
    }
}
