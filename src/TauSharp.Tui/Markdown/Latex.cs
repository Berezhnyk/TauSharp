using System.Text;
using System.Text.RegularExpressions;

namespace TauSharp.Tui;

/// <summary>Shows LaTeX math as Unicode text.</summary>
internal static partial class Latex
{
    // Markers inside rendered text. Unicode reserves these code points for internal use, so no source text has them.
    private const char LayoutStart = '\ufdd0';
    private const char LayoutEnd = '\ufdd1';
    private const char ProtectedSpace = '\ufdd2';
    private const char OperatorStart = '\ufdd3';
    private const char OperatorEnd = '\ufdd4';
    private const string NegativeSpace = "\0";

    /// <summary>
    /// The expression as text, or null when it uses unknown or malformed syntax.
    /// With <paramref name="display"/>, fractions and limits are stacked over several lines.
    /// </summary>
    public static string? Render(string source, bool display = false)
    {
        var nodes = new List<Node>();
        if (new Parser(source, nodes, display).Render() is not { } rendered) return null;
        if (nodes.Count == 0) return rendered.Replace(ProtectedSpace, ' ');

        var lines = Arrange(rendered, nodes).Lines;
        var indentation = lines.Where(line => !Blank(line)).Select(line => line.Length - JsTrimStart(line).Length).DefaultIfEmpty(0).Min();
        return JsTrimEnd(string.Join('\n', lines.Select(line => JsTrimEnd(line[Math.Min(indentation, line.Length)..])))).Replace(ProtectedSpace, ' ');
    }

    private static bool IsSpace(char c) => AnsiText.IsWhitespace(c);
    private static bool Blank(string text) => JsTrimStart(text).Length == 0;
    private static bool IsLetter(char c) => char.IsAsciiLetter(c);

    // string.Trim treats a few characters differently from the source's renderer; these agree with IsSpace.
    private static string JsTrimStart(string text)
    {
        var start = 0;
        while (start < text.Length && IsSpace(text[start])) start++;
        return text[start..];
    }

    private static string JsTrimEnd(string text)
    {
        var end = text.Length;
        while (end > 0 && IsSpace(text[end - 1])) end--;
        return text[..end];
    }

    private static string JsTrim(string text) => JsTrimStart(JsTrimEnd(text));

    private static int RuneCount(string text)
    {
        var count = 0;
        foreach (var _ in text.EnumerateRunes()) count++;
        return count;
    }

    [GeneratedRegex(@"\s*([=+-])\s*")]
    private static partial Regex SpacedSign { get; }

    [GeneratedRegex(@"^(?:[\p{L}\p{N}.]|[\ud800-\udbff][\udc00-\udfff])+\z")]
    private static partial Regex SimpleTerm { get; }

    [GeneratedRegex(@"^[\p{N}.]+\z")]
    private static partial Regex SimpleNumber { get; }

    [GeneratedRegex(@"(?<=[\p{L}\p{N})\]}\ufdd1])\ufdd3")]
    private static partial Regex OperatorAfterTerm { get; }

    [GeneratedRegex(@"\ufdd4(?=[\p{L}\p{N}√\ufdd0])")]
    private static partial Regex OperatorBeforeTerm { get; }

    [GeneratedRegex(@"[ \t]+")]
    private static partial Regex Blanks { get; }

    [GeneratedRegex(@"\ufdd0([0-9]+)\ufdd1")]
    private static partial Regex LayoutMarker { get; }

    [GeneratedRegex(@"\ufdd0([0-9]+)\ufdd1\z")]
    private static partial Regex TrailingLayoutMarker { get; }

    [GeneratedRegex(@"[A-Z*∗]")]
    private static partial Regex TallScript { get; }

    [GeneratedRegex(@"^\\(limits|nolimits)(?![A-Za-z])")]
    private static partial Regex LimitsModifier { get; }

    [GeneratedRegex(@"\\\\(?:\[[^\]\n]*\])?")]
    private static partial Regex RowEnd { get; }

    [GeneratedRegex(@"^\s*\{[^}]*\}")]
    private static partial Regex LeadingGroup { get; }

    [GeneratedRegex(@",\s*\z")]
    private static partial Regex TrailingComma { get; }

    [GeneratedRegex(@"^(?:if|when|for|otherwise)(?![A-Za-z0-9_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConditionWord { get; }

    private static string TrimScript(string value) => SpacedSign.Replace(JsTrim(value), "$1");

    private static string? UnicodeScript(string value, bool sub)
    {
        var table = sub ? Subscripts : Superscripts;
        var result = new StringBuilder();
        foreach (var rune in TrimScript(value).EnumerateRunes())
        {
            if (!table.TryGetValue(rune.ToString(), out var replacement)) return null;
            result.Append(replacement);
        }
        return result.ToString();
    }

    private static string FormatScript(string value, bool sub)
    {
        value = TrimScript(value);
        if (UnicodeScript(value, sub) is { } unicode) return unicode;
        var prefix = sub ? '_' : '^';
        return RuneCount(value) == 1 || sub && value.Length > 0 && value.All(IsLetter) ? $"{prefix}{value}" : $"{prefix}({value})";
    }

    private static string FormatFraction(string numerator, string denominator)
    {
        numerator = JsTrim(numerator);
        denominator = JsTrim(denominator);
        var top = SimpleTerm.IsMatch(numerator) ? numerator : $"({numerator})";
        var bottom = SimpleNumber.IsMatch(denominator) || RuneCount(denominator) == 1 ? denominator : $"({denominator})";
        return $"{top}/{bottom}";
    }

    private static string FormatRoot(string value, string symbol = "√")
    {
        value = JsTrim(value);
        return SimpleTerm.IsMatch(value) ? symbol + value : $"{symbol}({value})";
    }

    private static string Normalize(string value)
    {
        value = OperatorAfterTerm.Replace(value, " ").Replace(OperatorStart.ToString(), "");
        value = OperatorBeforeTerm.Replace(value, " ").Replace(OperatorEnd.ToString(), "");
        var lines = value.Split('\n').Select(line => JsTrim(Blanks.Replace(line, " "))).ToArray();
        return JsTrim(string.Join('\n', lines.Where((line, index) => line.Length > 0 || index > 0 && index < lines.Length - 1)));
    }

    // ---- Two-dimensional layout ----

    private abstract record Node;
    private sealed record Fraction(string Numerator, string Denominator) : Node;
    private sealed record Operator(string Symbol, string? Lower, string? Upper) : Node;
    private sealed record Script(string? Lower, string? Upper) : Node;
    private sealed record Matrix(string[] Lines, int Baseline) : Node;

    /// <summary>Lines of text that sit on the line around them at the baseline row.</summary>
    private sealed record Block(IReadOnlyList<string> Lines, int Width, int Baseline)
    {
        public static Block OfText(string text) => new([text], AnsiText.VisibleWidth(text), 0);
    }

    private static string Pad(string line, int width, bool centered = false)
    {
        var padding = Math.Max(0, width - AnsiText.VisibleWidth(line));
        var left = centered ? padding / 2 : 0;
        return new string(' ', left) + line + new string(' ', padding - left);
    }

    private static Block Join(List<Block> blocks)
    {
        if (blocks.Count == 0) return new Block([""], 0, 0);
        var baseline = blocks.Max(block => block.Baseline);
        var below = blocks.Max(block => block.Lines.Count - block.Baseline - 1);
        var lines = new List<string>();
        for (var row = 0; row <= baseline + below; row++)
        {
            var line = new StringBuilder();
            foreach (var block in blocks)
            {
                var source = row - baseline + block.Baseline;
                line.Append(source >= 0 && source < block.Lines.Count ? Pad(block.Lines[source], block.Width) : new string(' ', block.Width));
            }
            lines.Add(JsTrimEnd(line.ToString()));
        }
        return new Block(lines, blocks.Sum(block => block.Width), baseline);
    }

    private static Block Arrange(string source, List<Node> nodes)
    {
        var lines = new List<string>();
        var firstBaseline = 0;
        foreach (var sourceLine in source.Split('\n'))
        {
            var blocks = new List<Block>();
            var position = 0;
            Node? previous = null;
            foreach (Match match in LayoutMarker.Matches(sourceLine))
            {
                var node = nodes[int.Parse(match.Groups[1].ValueSpan)];
                if (match.Index > position)
                {
                    var between = sourceLine[position..match.Index];
                    var text = JsTrimEnd(previous is null ? between : JsTrimStart(between));
                    // Matrices keep a space to their neighbors; the other blocks bring their own margins.
                    var before = previous is Matrix && IsSpace(between[0]) ? " " : "";
                    var after = node is Matrix && IsSpace(between[^1]) ? " " : "";
                    blocks.Add(Block.OfText(text.Length > 0 ? before + text + after : before.Length > 0 ? before : after));
                }
                blocks.Add(Arrange(node, nodes));
                position = match.Index + match.Length;
                previous = node;
            }
            if (position < sourceLine.Length)
            {
                var rest = sourceLine[position..];
                var text = previous is null ? rest : JsTrimStart(rest);
                blocks.Add(Block.OfText(previous is Matrix && IsSpace(rest[0]) ? " " + text : text));
            }
            var joined = Join(blocks);
            if (lines.Count == 0) firstBaseline = joined.Baseline;
            lines.AddRange(joined.Lines);
        }
        return new Block(lines, lines.Max(AnsiText.VisibleWidth), firstBaseline);
    }

    private static Block Arrange(Node node, List<Node> nodes)
    {
        switch (node)
        {
            case Fraction fraction:
            {
                var numerator = Arrange(fraction.Numerator, nodes);
                var denominator = Arrange(fraction.Denominator, nodes);
                var content = Math.Max(Math.Max(numerator.Width, denominator.Width), 1);
                return new Block(
                    [
                        .. numerator.Lines.Select(line => Pad(line, content + 2, centered: true)),
                        $" {new string('─', content)} ",
                        .. denominator.Lines.Select(line => Pad(line, content + 2, centered: true)),
                    ],
                    content + 2,
                    numerator.Lines.Count);
            }
            case Operator @operator:
            {
                var upper = @operator.Upper is null ? null : Arrange(@operator.Upper, nodes);
                var lower = @operator.Lower is null ? null : Arrange(@operator.Lower, nodes);
                var width = Math.Max(AnsiText.VisibleWidth(@operator.Symbol), Math.Max(upper?.Width ?? 0, lower?.Width ?? 0));
                return new Block(
                    [.. (upper?.Lines ?? []).Append(@operator.Symbol).Concat(lower?.Lines ?? []).Select(line => Pad(line, width, centered: true) + " ")],
                    width + 1,
                    upper?.Lines.Count ?? 0);
            }
            case Script script:
            {
                var upper = script.Upper is null ? null : Arrange(script.Upper, nodes);
                var lower = script.Lower is null ? null : Arrange(script.Lower, nodes);
                var width = Math.Max(upper?.Width ?? 0, lower?.Width ?? 0);
                return new Block(
                    [
                        .. (upper?.Lines ?? []).Select(line => Pad(line, width)),
                        new string(' ', width),
                        .. (lower?.Lines ?? []).Select(line => Pad(line, width)),
                    ],
                    width,
                    upper?.Lines.Count ?? 0);
            }
            case Matrix matrix:
            {
                var width = matrix.Lines.Max(AnsiText.VisibleWidth);
                return new Block([.. matrix.Lines.Select(line => Pad(line, width))], width, matrix.Baseline);
            }
            default:
                throw new InvalidOperationException();
        }
    }

    // ---- Parser ----

    private sealed class Parser(string source, List<Node> nodes, bool display)
    {
        // Deeper nesting is not math, and would run out of stack.
        private const int MaxDepth = 200;

        private int _position;
        private int _depth;
        private int _scriptDepth;
        private bool _supported = true;
        private bool _stackFractions = true;

        public string? Render()
        {
            var rendered = ParseSequence();
            return _supported && _position == source.Length ? Normalize(rendered) : null;
        }

        private char Current => _position < source.Length ? source[_position] : '\0';

        private string AddNode(Node node)
        {
            nodes.Add(node);
            return $"{LayoutStart}{nodes.Count - 1}{LayoutEnd}";
        }

        private string Unsupported()
        {
            _supported = false;
            return "";
        }

        private void SkipSpace(bool lines = true)
        {
            while (_position < source.Length && (lines ? IsSpace(Current) : Current is ' ' or '\t')) _position++;
        }

        private string ParseSequence(bool inGroup = false)
        {
            if (++_depth > MaxDepth)
            {
                _depth--;
                _position = source.Length;
                return Unsupported();
            }
            try
            {
                return ParseSequenceCore(inGroup);
            }
            finally
            {
                _depth--;
            }
        }

        private string ParseSequenceCore(bool inGroup)
        {
            var result = "";
            while (_position < source.Length)
            {
                var c = source[_position];
                switch (c)
                {
                    case '}':
                        if (inGroup) _position++;
                        else _supported = false;
                        return result;
                    case '{':
                        _position++;
                        result += ParseSequence(inGroup: true);
                        continue;
                    case '\\':
                        var command = ParseCommand();
                        if (command == NegativeSpace)
                        {
                            result = JsTrimEnd(result);
                            if (result.EndsWith(OperatorEnd)) result = result[..^1];
                        }
                        else
                        {
                            result += command;
                        }
                        continue;
                    case '^' or '_':
                        _position++;
                        result = JsTrimEnd(result);
                        var script = ParseScripts(c);
                        result = result.EndsWith(OperatorEnd) ? result[..^1] + script + OperatorEnd : result + script;
                        continue;
                    case '=' or '<' or '>':
                        result = $"{JsTrimEnd(result)} {c} ";
                        break;
                    case '&':
                        break;
                    case '~':
                        result += " ";
                        break;
                    // A period after a matrix belongs to its last row.
                    case '.' when TrailingLayoutMarker.Match(result) is { Success: true } marker && nodes[int.Parse(marker.Groups[1].ValueSpan)] is Matrix matrix:
                        matrix.Lines[^1] += ".";
                        break;
                    default:
                        if (IsSpace(c))
                        {
                            SkipSpace();
                            result += " ";
                            continue;
                        }
                        result += c;
                        break;
                }
                _position++;
            }
            if (inGroup) _supported = false;
            return result;
        }

        private string ParseScripts(char marker)
        {
            string? sub = null, sup = null;
            Parse(marker);
            var next = _position;
            while (next < source.Length && IsSpace(source[next])) next++;
            var second = next < source.Length && source[next] is '^' or '_' && source[next] != marker;
            if (second)
            {
                var other = source[next];
                _position = next + 1;
                Parse(other);
            }

            var subText = sub is null ? null : UnicodeScript(sub, sub: true);
            var supText = sup is null ? null : UnicodeScript(sup, sub: false);
            var needsLayout = display && FitsLayout(sub) && FitsLayout(sup)
                && (_scriptDepth > 0 || sub is not null && subText is null || sup is not null && supText is null);
            if (needsLayout) return AddNode(new Script(sub is null ? null : Normalize(sub), sup is null ? null : Normalize(sup)));

            subText ??= sub is null ? "" : FormatScript(sub, sub: true);
            supText ??= sup is null ? "" : FormatScript(sup, sub: false);
            return marker == '_' ? subText + supText : supText + subText;

            void Parse(char kind)
            {
                _scriptDepth++;
                var value = ParseArgument(stackFractions: false);
                _scriptDepth--;
                if (kind == '_') sub = value;
                else sup = value;
            }

            static bool FitsLayout(string? value) =>
                value is null || !value.Contains('/') && (value.Contains(LayoutStart) || RuneCount(value) <= 1 || TallScript.IsMatch(value));
        }

        private string ParseCommand()
        {
            _position++;
            if (_position >= source.Length) return Unsupported();
            var start = _position;
            if (Current is '\n' or '\r')
            {
                if (source[_position++] == '\r' && Current == '\n') _position++;
                return " ";
            }
            if (IsLetter(Current))
            {
                while (IsLetter(Current)) _position++;
            }
            else
            {
                _position++;
            }
            var command = source[start.._position];

            switch (command)
            {
                case "\\":
                    return "\n";
                case "{" or "}" or "$" or "%" or "#" or "_" or "&":
                    return command;
                case "|":
                    return "‖";
                case "not":
                {
                    var value = JsTrim(ParseArgument(stackFractions: false));
                    if (NegatedSymbols.TryGetValue(value, out var negated)) return $" {negated} ";
                    if (value.Length == 0) return Unsupported();
                    var first = char.IsHighSurrogate(value[0]) && value.Length > 1 ? 2 : 1;
                    return $" {value[..first]}\u0338{value[first..]} ";
                }
                case "left" or "middle" or "right":
                    if (Current == '.') _position++;
                    return "";
                case "frac" or "dfrac" or "tfrac":
                {
                    var stack = display && _stackFractions && command != "tfrac";
                    var numerator = ParseArgument(!stack);
                    var denominator = ParseArgument(!stack);
                    return stack ? AddNode(new Fraction(Normalize(numerator), Normalize(denominator))) : FormatFraction(numerator, denominator);
                }
                case "sqrt":
                {
                    var degree = ParseOptionalArgument();
                    if (degree is not null) degree = JsTrim(degree);
                    var value = ParseArgument();
                    return degree switch
                    {
                        null or "2" => FormatRoot(value),
                        "3" => FormatRoot(value, "∛"),
                        "4" => FormatRoot(value, "∜"),
                        _ => FormatScript(degree, sub: false) + FormatRoot(value),
                    };
                }
                case "boxed" or "fbox":
                    return $"[{JsTrim(ParseArgument())}]";
                case "binom" or "dbinom" or "tbinom":
                {
                    var top = ParseArgument();
                    return $"({top} choose {ParseArgument()})";
                }
                case "mathbb":
                    return string.Concat(ParseArgument().EnumerateRunes().Select(rune => Blackboard.GetValueOrDefault(rune.ToString(), rune.ToString())));
                case "operatorname":
                {
                    var starred = Current == '*';
                    if (starred) _position++;
                    return ParseOperator(Normalize(ParseArgument()), bracketLower: true, displayLimits: starred, spaced: true);
                }
                case "mod" or "bmod":
                    return " mod ";
                case "pmod":
                    return $" (mod {JsTrim(ParseArgument())})";
                case "pod":
                    return $" ({JsTrim(ParseArgument())})";
                case "overset" or "stackrel" or "underset":
                {
                    var script = ParseArgument();
                    return JsTrim(ParseArgument()) + FormatScript(script, sub: command == "underset");
                }
                case "begin":
                    return ParseEnvironment();
            }

            if (SpacingCommands.Contains(command)) return " ";
            if (NegativeSpacingCommands.Contains(command)) return NegativeSpace;
            if (FontSwitchCommands.Contains(command))
            {
                SkipSpace();
                return "";
            }
            if (IgnoredCommands.Contains(command) || SizeCommands.Contains(command)) return "";
            if (LimitOperators.Contains(command)) return ParseOperator(command, bracketLower: true, displayLimits: true, spaced: true);
            if (Symbols.TryGetValue(command, out var symbol))
            {
                if (DisplayLimitSymbols.Contains(command)) return ParseOperator(symbol, bracketLower: false, displayLimits: true);
                return command is "cdot" or "times" || RelationCommands.Contains(command) ? $" {symbol} " : symbol;
            }
            if (NamedOperators.Contains(command)) return OperatorStart + command + OperatorEnd;
            if (Accents.TryGetValue(command, out var accent))
            {
                var value = ParseArgument();
                return RuneCount(value) == 1 ? value + accent : $"{command}({value})";
            }
            if (PlainWrappers.Contains(command))
            {
                var value = ParseArgument();
                return command == "mbox" || command.StartsWith("text", StringComparison.Ordinal) ? value : JsTrim(value);
            }
            return Unsupported();
        }

        private string ParseOperator(string symbol, bool bracketLower, bool displayLimits, bool spaced = false)
        {
            var afterSpace = _position;
            while (afterSpace < source.Length && source[afterSpace] is ' ' or '\t') afterSpace++;
            if (LimitsModifier.Match(source, afterSpace, source.Length - afterSpace) is { Success: true } modifier)
            {
                displayLimits = modifier.Groups[1].ValueSpan is "limits";
                _position = afterSpace + modifier.Length;
            }

            string? lower = null, upper = null;
            while (true)
            {
                var start = _position;
                SkipSpace(lines: false);
                var kind = Current;
                if (kind is not ('_' or '^'))
                {
                    _position = start;
                    break;
                }
                _position++;
                var value = Normalize(ParseArgument(stackFractions: false)).Replace(" ", "");
                if ((kind == '_' ? lower : upper) is not null) _supported = false;
                if (kind == '_') lower = value;
                else upper = value;
            }

            if (display && displayLimits && (lower is not null || upper is not null)) return AddNode(new Operator(symbol, lower, upper));

            var rendered = symbol;
            if (lower is not null) rendered += bracketLower ? $"[{lower}]" : FormatScript(lower, sub: true);
            if (upper is not null) rendered += FormatScript(upper, sub: false);
            return spaced ? $" {rendered} " : rendered;
        }

        private string ParseArgument(bool stackFractions = true)
        {
            var previous = _stackFractions;
            _stackFractions = previous && stackFractions;
            if (++_depth > MaxDepth) _position = source.Length;
            var value = ParseValue();
            _depth--;
            _stackFractions = previous;
            return value;

            string ParseValue()
            {
                SkipSpace();
                if (_position >= source.Length) return Unsupported();
                if (Current == '{')
                {
                    _position++;
                    return ParseSequence(inGroup: true);
                }
                return Current == '\\' ? ParseCommand() : source[_position++].ToString();
            }
        }

        private string? ParseOptionalArgument()
        {
            SkipSpace(lines: false);
            if (Current != '[') return null;
            var end = source.IndexOf(']', _position + 1);
            if (end < 0)
            {
                _supported = false;
                return null;
            }
            var value = source[(_position + 1)..end];
            _position = end + 1;
            return RenderNested(value);
        }

        private string? ReadGroup()
        {
            SkipSpace(lines: false);
            if (Current == '{')
            {
                var start = ++_position;
                for (var depth = 1; _position < source.Length; _position++)
                {
                    if (Current == '\\') _position++;
                    else if (Current == '{') depth++;
                    else if (Current == '}' && --depth == 0) return source[start.._position++];
                }
                _position = source.Length;
            }
            _supported = false;
            return null;
        }

        private string ParseEnvironment()
        {
            if (ReadGroup() is not { Length: > 0 } name) return "";
            var endMarker = $"\\end{{{name}}}";
            var end = source.IndexOf(endMarker, _position, StringComparison.Ordinal);
            if (end < 0) return Unsupported();
            var body = source[_position..end];
            _position = end + endMarker.Length;

            switch (name)
            {
                case "equation" or "equation*" or "displaymath":
                    return JsTrim(RenderNested(body));
                case "aligned" or "align" or "align*" or "gather" or "gathered" or "multline" or "multline*" or "split":
                    return RenderRows(body, row => row.Replace("&", ""));
                case "alignedat" or "alignat" or "alignat*":
                    return RenderRows(LeadingGroup.Replace(body, ""), row => string.Join(' ', row.Split('&').Chunk(2).Select(pair => string.Concat(pair))));
                case "cases" or "cases*":
                    return RenderCases(body);
                case "matrix" or "smallmatrix" or "pmatrix" or "bmatrix" or "Bmatrix" or "vmatrix" or "Vmatrix":
                    return RenderMatrix(name, body);
                case "array":
                    return RenderMatrix(name, LeadingGroup.Replace(body, ""));
                default:
                    return Unsupported();
            }
        }

        private string RenderRows(string body, Func<string, string> joinCells) =>
            string.Join('\n', RowEnd.Split(body).Select(row => JsTrim(RenderNested(joinCells(row)))).Where(row => row.Length > 0));

        private List<string[]> RenderCells(string body) =>
            RowEnd.Split(body)
                .Select(row => row.Split('&').Select(cell => JsTrim(RenderNested(cell, stackFractions: false))).ToArray())
                .Where(row => row.Any(cell => cell.Length > 0))
                .ToList();

        private string RenderCases(string body)
        {
            var rows = RenderCells(body);
            if (rows.Count == 0) return "";
            foreach (var row in rows) row[0] = TrailingComma.Replace(row[0], "");
            var valueWidth = rows.Max(row => AnsiText.VisibleWidth(row[0]));
            var contents = rows.Select(row =>
            {
                if (row.Length < 2 || row[1].Length == 0) return row[0];
                var padding = new string(ProtectedSpace, valueWidth - AnsiText.VisibleWidth(row[0]));
                return $"{row[0]}{padding}{(ConditionWord.IsMatch(row[1]) ? " " : " if ")}{row[1]}";
            }).ToList<string?>();
            if (contents.Count == 1) return $"⎧ {contents[0]}";

            var middle = contents.Count / 2;
            if (contents.Count % 2 == 0) contents.Insert(middle, null);
            var lines = contents.Select((content, index) =>
            {
                var brace = index == 0 ? "⎧" : index == contents.Count - 1 ? "⎩" : "⎨";
                return content is null ? brace : $"{brace} {content}";
            });
            return AddNode(new Matrix([.. lines], middle));
        }

        private string RenderMatrix(string name, string body)
        {
            var cells = RenderCells(body);
            if (cells.Count == 0) return "";
            var widths = new int[cells.Max(row => row.Length)];
            foreach (var row in cells)
            {
                for (var i = 0; i < row.Length; i++) widths[i] = Math.Max(widths[i], AnsiText.VisibleWidth(row[i]));
            }
            var lines = cells.Select(row => string.Join(" │ ", widths.Select((width, i) =>
            {
                var cell = i < row.Length ? row[i] : "";
                return cell + new string(ProtectedSpace, width - AnsiText.VisibleWidth(cell));
            }))).ToArray();

            // Left and right delimiters of the first, middle and last row.
            var delimiters = name switch
            {
                "pmatrix" => "⎛⎞⎜⎟⎝⎠",
                "bmatrix" => "⎡⎤⎢⎥⎣⎦",
                "Bmatrix" => "⎧⎫⎨⎬⎩⎭",
                "vmatrix" => "││││││",
                "Vmatrix" => "║║║║║║",
                _ => null,
            };
            if (delimiters is not null)
            {
                for (var i = 0; i < lines.Length; i++)
                {
                    var pair = i == 0 ? 0 : i == lines.Length - 1 ? 4 : 2;
                    lines[i] = $"{delimiters[pair]} {lines[i]} {delimiters[pair + 1]}";
                }
            }
            return lines.Length == 1 ? lines[0] : AddNode(new Matrix(lines, 0));
        }

        private string RenderNested(string nested, bool stackFractions = true)
        {
            var parser = new Parser(nested, nodes, display && stackFractions) { _depth = _depth + 1 };
            if (_depth < MaxDepth && parser.Render() is { } rendered) return rendered;
            _supported = false;
            return nested;
        }
    }
}
