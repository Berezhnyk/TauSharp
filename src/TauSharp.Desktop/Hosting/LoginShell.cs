using System.Diagnostics;
using System.Text;

namespace TauSharp.Desktop.Hosting;

/// <summary>
/// An app that macOS starts gets none of the variables that the user sets in files such as <c>~/.zshrc</c>. Without them the agent
/// would not find programs from Homebrew, and API keys would be missing. So this asks the user's shell for them.
/// </summary>
public static class LoginShell
{
    private const string Mark = "__tausharp_env__";
    // They describe the shell that was asked.
    private static readonly HashSet<string> Own = ["SHLVL", "PWD", "OLDPWD", "_", "TERM"];

    /// <summary>Call before anything reads the environment. A start in a terminal has everything already.</summary>
    public static void Apply()
    {
        if (!OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable("SHLVL") is not null) return;
        foreach (var (name, value) in Read(Environment.GetEnvironmentVariable("SHELL") is { Length: > 0 } s ? s : "/bin/zsh", TimeSpan.FromSeconds(5)))
            if (name == "PATH" || !Own.Contains(name) && Environment.GetEnvironmentVariable(name) is null) Environment.SetEnvironmentVariable(name, value);
    }

    /// <summary>Empty when the shell fails or takes too long. The app then starts with what it has.</summary>
    internal static Dictionary<string, string> Read(string shell, TimeSpan limit)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(shell, ["-ilc", $"printf {Mark}; /usr/bin/env -0; printf {Mark}"])
                { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = CodingAgent.AppPaths.Home })!;
            p.StandardInput.Close();
            p.ErrorDataReceived += (_, _) => { };
            p.BeginErrorReadLine();
            // Not until the end of the output: something that the user's files start in the background can keep it open.
            var read = Task.Run(async () =>
            {
                var text = new StringBuilder(); var buffer = new char[4096];
                for (int n; (n = await p.StandardOutput.ReadAsync(buffer)) > 0;)
                    if (text.Append(buffer, 0, n).ToString().Split(Mark) is { Length: > 2 } parts) return parts[1];
                return "";
            });
            var done = read.Wait(limit);
            if (!p.HasExited) p.Kill();
            return done ? Parse(read.Result) : [];
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or AggregateException) { return []; }
    }

    private static Dictionary<string, string> Parse(string text)
    {
        var found = new Dictionary<string, string>();
        foreach (var entry in text.Split('\0')) if (entry.IndexOf('=') is > 0 and var at) found[entry[..at]] = entry[(at + 1)..];
        return found;
    }
}
