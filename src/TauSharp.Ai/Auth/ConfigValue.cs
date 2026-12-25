using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace TauSharp.Ai;

/// <summary>
/// Configuration strings for keys and headers: a literal, <c>$NAME</c>/<c>${NAME}</c> interpolation, or <c>!command</c>,
/// whose output is used. <c>$$</c> and <c>$!</c> escape.
/// </summary>
public static class ConfigValue
{
    static readonly ConcurrentDictionary<string, string?> Commands = [];

    static bool NameStart(char c) => char.IsAsciiLetter(c) || c == '_';
    static bool NameChar(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    /// <summary>Returns the value, or null when a variable is missing or the command fails.</summary>
    public static string? Resolve(string value, IReadOnlyDictionary<string, string>? env = null, bool cache = true)
    {
        if (value.StartsWith('!')) return cache ? Commands.GetOrAdd(value, v => Run(v[1..])) : Run(value[1..]);
        var ok = true;
        var text = Expand(value, n => Lookup(n, env) ?? (Fail(ref ok)));
        return ok ? text : null;
        static string Fail(ref bool ok) { ok = false; return ""; }
    }

    /// <summary>The value as far as it is known without running a command.</summary>
    public static string? Known(string value) => value.StartsWith('!') ? Commands.GetValueOrDefault(value) : Resolve(value);

    public static string ResolveOrThrow(string value, string what, IReadOnlyDictionary<string, string>? env = null)
    {
        if (Resolve(value, env, false) is { } r) return r;
        if (value.StartsWith('!')) throw new ProviderException($"Failed to resolve {what} from shell command: {value[1..]}");
        throw new ProviderException($"Failed to resolve {what} from environment variable: {string.Join(", ", Variables(value).Where(n => Lookup(n, env) is null))}");
    }

    /// <summary>Whether the value can probably be resolved. Does not run commands.</summary>
    public static bool IsConfigured(string value, IReadOnlyDictionary<string, string>? env = null) =>
        value.StartsWith('!') ? !Commands.TryGetValue(value, out var v) || v is not null : Variables(value).All(n => Lookup(n, env) is not null);

    public static List<string> Variables(string value) { var names = new List<string>(); if (!value.StartsWith('!')) Expand(value, n => { names.Add(n); return ""; }); return names; }
    public static void Forget(string value) => Commands.TryRemove(value, out _);

    static string? Lookup(string name, IReadOnlyDictionary<string, string>? env) =>
        env is not null && env.TryGetValue(name, out var v) && v.Length > 0 ? v : Environment.GetEnvironmentVariable(name) is { Length: > 0 } e ? e : null;

    static string Expand(string s, Func<string, string> lookup)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] != '$' || i + 1 >= s.Length) { sb.Append(s[i]); continue; }
            var n = s[i + 1];
            if (n is '$' or '!') { sb.Append(n); i++; continue; }
            if (n == '{' && s.IndexOf('}', i + 2) is var end and > 0)
            {
                var name = s[(i + 2)..end];
                sb.Append(name.Length > 0 && NameStart(name[0]) && name.All(NameChar) ? lookup(name) : s[i..(end + 1)]);
                i = end;
                continue;
            }
            if (!NameStart(n)) { sb.Append('$'); continue; }
            var j = i + 1;
            while (j < s.Length && NameChar(s[j])) j++;
            sb.Append(lookup(s[(i + 1)..j]));
            i = j - 1;
        }
        return sb.ToString();
    }

    static string? Run(string command)
    {
        var psi = new ProcessStartInfo { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
        if (OperatingSystem.IsWindows()) { psi.FileName = "cmd.exe"; psi.Arguments = "/d /s /c \"" + command + "\""; }
        else { psi.FileName = "/bin/sh"; psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(command); }
        try
        {
            using var p = Process.Start(psi)!;
            p.StandardInput.Close();
            p.ErrorDataReceived += (_, _) => { };
            p.BeginErrorReadLine();
            var output = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(10_000)) { p.Kill(true); return null; }
            var text = output.GetAwaiter().GetResult().Trim();
            return p.ExitCode == 0 && text.Length > 0 ? text : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
    }
}
