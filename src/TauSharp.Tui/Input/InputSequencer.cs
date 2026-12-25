using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TauSharp.Tui;

/// <summary>
/// Cuts terminal input into complete sequences. Input arrives in arbitrary chunks, so an escape sequence can be split, and several
/// keys can come at once.
/// </summary>
/// <remarks>
/// Based on the approach of OpenTUI (https://github.com/anomalyco/opentui, MIT License, Copyright (c) 2025 opentui), by way of pi.
/// </remarks>
public sealed partial class InputSequencer(IUiDispatcher dispatcher, Action<string> onSequence, Action<string> onPaste) : IDisposable
{
    private const string PasteStart = "\x1b[200~", PasteEnd = "\x1b[201~";

    // Replies to our own queries: colors, program status, XTVersion and Kitty graphics. Until such a header is complete, the input may as
    // well be Alt keys typed quickly.
    [GeneratedRegex(@"^\x1b(?:\](?:1[01];|4;\d{1,3};|7501;\?)|P>\||_G(?:[a-z]=\d+,)*[a-z]=\d+;)")]
    private static partial Regex ReplyHeader { get; }

    [GeneratedRegex(@"^\x1b\[(\d+)(?::\d*)?(?::\d+)?u$")]
    private static partial Regex UnmodifiedKittyKey { get; }

    private string _buffer = "";
    private StringBuilder? _paste;
    private IDisposable? _timer;
    private int _pendingKittyCharacter = -1;

    /// <summary>How long a lone ESC waits for the rest of a sequence before it counts as the Escape key.</summary>
    public TimeSpan EscapeTimeout { get; init; } = TimeSpan.FromMilliseconds(10);

    /// <summary>How long any other incomplete sequence waits.</summary>
    public TimeSpan SequenceTimeout { get; init; } = TimeSpan.FromMilliseconds(50);

    /// <summary>The escape timeout for this environment. Slow connections need longer to deliver Alt+key, which is ESC and a second byte.</summary>
    public static TimeSpan DefaultEscapeTimeout =>
        double.TryParse(Env.Setting("TUI_ESC_TIMEOUT"), CultureInfo.InvariantCulture, out var configured) && configured is > 0 and < 60_000
            ? TimeSpan.FromMilliseconds(configured)
            : TimeSpan.FromMilliseconds(Env.IsSsh ? 100 : 10);

    public void Process(string data)
    {
        StopTimer();
        while (data.Length > 0)
        {
            if (_paste is not null)
            {
                // Only the new text and the few characters before it can hold the end marker.
                var searchFrom = Math.Max(0, _paste.Length - PasteEnd.Length + 1);
                _paste.Append(data);
                var found = _paste.ToString(searchFrom, _paste.Length - searchFrom).IndexOf(PasteEnd, StringComparison.Ordinal);
                if (found < 0) return;
                var end = searchFrom + found;
                var content = _paste.ToString(0, end);
                data = _paste.ToString(end + PasteEnd.Length, _paste.Length - end - PasteEnd.Length);
                _paste = null;
                _pendingKittyCharacter = -1;
                onPaste(content);
                continue;
            }

            _buffer += data;
            data = "";
            var start = _buffer.IndexOf(PasteStart, StringComparison.Ordinal);
            var input = start < 0 ? _buffer : _buffer[..start];
            var rest = start < 0 ? "" : _buffer[(start + PasteStart.Length)..];
            _buffer = "";
            var consumed = EmitSequences(input);
            if (start >= 0)
            {
                _paste = new();
                _pendingKittyCharacter = -1;
                data = rest;
            }
            else _buffer = input[consumed..] + _buffer;
        }

        // A reply always ends with its terminator, however slow the connection. Flushing it early would type its tail as text.
        if (_buffer.Length == 0 || ReplyHeader.IsMatch(_buffer)) return;
        _timer = dispatcher.Schedule(_buffer == "\x1b" ? EscapeTimeout : SequenceTimeout, Flush);
    }

    /// <summary>Emits what is waiting for the rest of a sequence as keys.</summary>
    private void Flush()
    {
        StopTimer();
        var buffer = _buffer;
        _buffer = "";
        _pendingKittyCharacter = -1;
        if (buffer.Length > 2 && buffer[1] is ']' or 'P' or '_')
        {
            // Alt+] and similar, followed by text. Reading it again keeps the text, Enter and control keys apart.
            Emit(buffer[..2]);
            Process(buffer[2..]);
        }
        else if (buffer.Length > 0) Emit(buffer);
    }

    private int EmitSequences(string input)
    {
        var position = 0;
        while (position < input.Length)
        {
            var (length, dropped) = NextSequence(input.AsSpan(position));
            if (length == 0) break;
            if (!dropped) Emit(input.Substring(position, length));
            position += length;
        }
        return position;
    }

    /// <summary>Length of the sequence at the start, or 0 when its end has not arrived. Dropped sequences are aborted replies.</summary>
    private static (int Length, bool Dropped) NextSequence(ReadOnlySpan<char> text)
    {
        if (text[0] != '\x1b') return (text.Length > 1 && char.IsSurrogatePair(text[0], text[1]) ? 2 : 1, false);
        if (text.Length == 1) return (0, false);
        switch (text[1])
        {
            case '\x1b':
                // WezTerm sends the Escape press as a raw byte and its release as a Kitty sequence right behind it.
                return (text.Length > 2 && text[2] is '[' or ']' or 'O' or 'P' or '_' ? 1 : 2, false);
            case 'O':
                return (text.Length >= 3 ? 3 : 0, false);
            case '[':
                if (text.Length < 3) return (0, false);
                if (text[2] == 'M') return (text.Length >= 6 ? 6 : 0, false); // Old mouse reports: three raw bytes follow
                if (text[2] == '[') return (text.Length >= 4 ? (char.IsAsciiDigit(text[3]) ? (text.Length >= 5 ? 5 : 0) : 4) : 0, false); // Linux console
                var final = text[2..].IndexOfAnyInRange('@', '~');
                return (final < 0 ? 0 : final + 3, false);
            case ']' or 'P' or '_':
                var isReply = ReplyHeader.IsMatch(text);
                for (var i = 2; i < text.Length; i++)
                {
                    if (text[i] == '\a' && text[1] == ']') return (i + 1, false);
                    if (text[i] == '\x1b' && i + 1 < text.Length)
                    {
                        if (text[i + 1] == '\\') return (i + 2, false);
                        if (isReply) return (i, true); // A new sequence aborts the reply
                    }
                    if (isReply && text[i] is '\x18' or '\x1a') return (i + 1, true);
                }
                return (0, false);
            default:
                return (2, false);
        }
    }

    private void Emit(string sequence)
    {
        // Some terminals send a character both as a Kitty sequence and as plain text.
        if (sequence.Length == 1 && sequence[0] == _pendingKittyCharacter)
        {
            _pendingKittyCharacter = -1;
            return;
        }
        var match = UnmodifiedKittyKey.Match(sequence);
        _pendingKittyCharacter = match.Success && int.TryParse(match.Groups[1].ValueSpan, out var code) && code >= 32 ? code : -1;
        onSequence(sequence);
    }

    private void StopTimer()
    {
        _timer?.Dispose();
        _timer = null;
    }

    public void Dispose() => StopTimer();
}
