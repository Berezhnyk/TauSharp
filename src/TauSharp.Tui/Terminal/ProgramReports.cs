using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TauSharp.Tui;

public enum ProgramState { Idle, Working, Blocked, Done, Error, Clear }

/// <summary>What the program is doing, for terminals that show it (OSC 7501).</summary>
/// <param name="State"><see cref="ProgramState.Clear"/> removes the status.</param>
/// <param name="App">A stable program name of up to 32 letters, digits and <c>_.+-</c>. Other names are left out.</param>
/// <param name="Kind">What a blocked program waits for: <c>permission</c>, <c>question</c> or <c>auth</c>.</param>
/// <param name="Message">One line for people.</param>
/// <remarks>Specification: https://www.superlogical.com/rex/docs/build/program-status</remarks>
public sealed partial record ProgramStatus(ProgramState State, string? App = null, string? Kind = null, string? Message = null)
{
    private const int MaxMessageBytes = 2048;
    internal const string Query = "\x1b]7501;?\x1b\\";

    [GeneratedRegex(@"^\x1b\]7501;\?[^\x07\x1b]*(?:\x07|\x1b\\)$")]
    private static partial Regex Reply { get; }

    [GeneratedRegex(@"^[A-Za-z0-9_.+-]{1,32}\z")]
    private static partial Regex AppName { get; }

    internal static bool IsReply(string sequence) => sequence.StartsWith("\x1b]7501", StringComparison.Ordinal) && Reply.IsMatch(sequence);

    public string ToSequence()
    {
        var result = new StringBuilder("\x1b]7501;state=").Append(State.ToString().ToLowerInvariant());
        if (App is not null && AppName.IsMatch(App)) result.Append(":app=").Append(App);
        if (State == ProgramState.Blocked && Kind is not null && AppName.IsMatch(Kind)) result.Append(":kind=").Append(Kind);
        var message = AnsiText.ReplaceControlCharacters(Message ?? "").Trim();
        var bytes = 0;
        var end = 0;
        foreach (var rune in message.EnumerateRunes())
        {
            if ((bytes += rune.Utf8SequenceLength) > MaxMessageBytes) break;
            end += rune.Utf16SequenceLength;
        }
        if (end > 0) result.Append(":msg=").Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(message[..end])));
        return result.Append("\x1b\\").ToString();
    }
}

/// <summary>Tells the terminal which command brings this program back after the terminal restarts (OSC 7577).</summary>
/// <param name="Token">Proves that the report comes from a program the terminal started. See <see cref="TakeToken"/>.</param>
/// <param name="ProcessId">The process that reports.</param>
/// <param name="Time">Seconds since the Unix epoch.</param>
/// <remarks>Specification: https://www.superlogical.com/rex/docs/build/program-resume</remarks>
public sealed record ProgramResumeSender(string Token, int ProcessId, long Time)
{
    private const string TokenVariable = "OSC7577_TOKEN";
    private const int MaxSequenceBytes = 2048, MaxArguments = 64;

    /// <summary>
    /// Takes the token out of this process's environment. Child processes must not get it: they could register a command that later runs
    /// with all of the user's rights.
    /// </summary>
    public static string? TakeToken()
    {
        var token = Environment.GetEnvironmentVariable(TokenVariable);
        Environment.SetEnvironmentVariable(TokenVariable, null);
        return string.IsNullOrEmpty(token) ? null : token;
    }

    /// <summary>
    /// The report of a command, or null when the protocol cannot carry it. Then send <see cref="Clear"/>, so that the terminal does not run
    /// an older command instead.
    /// </summary>
    /// <param name="command">Program and arguments. The program is a name to find on the path, or an absolute path.</param>
    /// <param name="directory">Absolute directory to resume in.</param>
    public string? Report(IReadOnlyList<string> command, string? directory = null)
    {
        static bool IsReportable(string text) => !text.Any(char.IsControl) && !text.EnumerateRunes().Contains(Rune.ReplacementChar);
        static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

        if (command.Count is 0 or > MaxArguments || !command.All(IsReportable)) return null;
        var program = command[0];
        var isName = program.Length > 0 && program[0] != '-' && program.AsSpan().IndexOfAny('/', '\\') < 0;
        if (!isName && !Path.IsPathFullyQualified(program)) return null;
        if (directory is not null && !(Path.IsPathFullyQualified(directory) && IsReportable(directory))) return null;
        var sequence = Format($"argv={string.Join(',', command.Select(Encode))}{(directory is null ? "" : $":cwd={Encode(directory)}")}");
        return sequence.Length <= MaxSequenceBytes ? sequence : null;
    }

    /// <summary>The report that removes this sender's command, for example when the user quits.</summary>
    public string Clear() => Format("clear=1");

    private string Format(string pairs)
    {
        var body = $"pid={ProcessId}:time={Time}:{pairs}";
        // The specification uses a plain SHA-256 with the token at the end, so that shell scripts can report too.
        var mac = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{body}:{Token}")));
        return $"\x1b]7577;{body}:mac={mac}\x1b\\";
    }
}
