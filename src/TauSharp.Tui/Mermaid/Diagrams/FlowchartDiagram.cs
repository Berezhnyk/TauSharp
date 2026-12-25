namespace TauSharp.Tui.Diagrams;

/// <summary>
/// <c>graph</c> and <c>flowchart</c>: chains of nodes and links, and subgraphs. A statement counts up to where it can be
/// read; the rest is dropped with a warning.
/// </summary>
internal static class FlowchartDiagram
{
    // Shape names that are not a plain rectangle. Text has three outlines only.
    private static readonly Dictionary<string, Shape> NamedShapes = new(StringComparer.OrdinalIgnoreCase);

    static FlowchartDiagram()
    {
        foreach (var name in (string[])["rounded", "stadium", "pill", "terminal", "cyl", "cylinder", "database", "db", "circle", "circ", "sm-circ", "small-circle",
            "dbl-circ", "double-circle", "fr-circ", "framed-circle", "start", "stop", "event", "delay", "cloud", "bang"]) NamedShapes[name] = Shape.Round;
        foreach (var name in (string[])["diam", "diamond", "decision", "question", "hex", "hexagon", "prepare"]) NamedShapes[name] = Shape.Diamond;
    }

    public static Drawing? Draw(string source)
    {
        var statements = Statements.Of(source);
        var graph = new Graph { Direction = Graph.ParseDirection(Statements.Words(statements[0]).ElementAtOrDefault(1) ?? "") };
        var groups = new Stack<int>();
        foreach (var statement in statements.Skip(1))
        {
            var keyword = Statements.FirstWord(statement);
            var rest = statement[keyword.Length..];
            switch (keyword.ToLowerInvariant())
            {
                case "subgraph":
                    var (id, label) = ReadGroup(rest.Trim());
                    if (graph.AddGroup(id, label, groups.Count) is not { } group) break;
                    groups.Push(group);
                    graph.CurrentGroup = group;
                    break;
                case "end":
                    groups.TryPop(out _);
                    graph.CurrentGroup = groups.TryPeek(out var outer) ? outer : null;
                    break;
                case "classdef":
                    Statements.AddClassDefinition(rest, graph.ClassDefinitions);
                    break;
                case "class":
                    if (Statements.ClassAssignment(rest) is { } assignment) graph.Assign(assignment);
                    break;
                case "click":
                    if (Statements.Href(rest) is { } link) graph.Link(link);
                    break;
                case "style" or "linkstyle" or "direction":
                    break;
                default:
                    new Reader(statement, graph).ReadChain();
                    break;
            }
            if (graph.Limit is not null) break;
        }
        return graph.Complete() ? graph.Draw(GroupLayout.Draw(graph)) : null;
    }

    /// <summary>Reads <c>id[Title]</c>, <c>"Title"</c> or <c>Title</c>.</summary>
    private static (string Id, string Label) ReadGroup(string text)
    {
        if (text.StartsWith('"') && text.IndexOf('"', 1) is > 0 and var close) return (text[1..close], Labels.DecodeEntities(text[1..close]));
        if (text.IndexOf('[') is >= 0 and var open)
        {
            var id = text[..open].Trim();
            var label = Labels.Clean(text[(open + 1)..].TrimEnd(']'));
            if (id != "" && label != "") return (id, label);
        }
        return (text, text);
    }

    private readonly record struct Link(Head Left, Head Right, LineKind Line, string? Label);

    /// <summary>Reads one statement from left to right.</summary>
    private sealed class Reader(string text, Graph graph)
    {
        private int _at;

        private char Peek(int offset = 0) => _at + offset < text.Length ? text[_at + offset] : '\0';

        private void SkipSpaces()
        {
            while (Peek() is ' ' or '\t') _at++;
        }

        public void ReadChain()
        {
            if (ReadNodes() is not { } sources)
            {
                graph.Warn($"dropped, does not start with a node: \"{text}\"");
                return;
            }
            while (true)
            {
                SkipSpaces();
                if (_at >= text.Length) return;
                var start = _at;
                if (ReadLink() is not { } link)
                {
                    graph.Warn($"dropped, expected a link: \"{text[start..]}\"");
                    return;
                }
                SkipSpaces();
                if (ReadNodes() is not { } targets)
                {
                    graph.Warn($"dropped, link has no target: \"{text}\"");
                    return;
                }
                // An arrow that points only to the left is an edge in the other direction.
                var isReversed = link.Left == Head.Arrow && link.Right != Head.Arrow;
                foreach (var source in sources)
                {
                    foreach (var target in targets)
                    {
                        var edge = isReversed
                            ? new Edge(target, source) { ToHead = Head.Arrow, FromHead = link.Right, Label = link.Label, Line = link.Line }
                            : new Edge(source, target) { ToHead = link.Right, FromHead = link.Left, Label = link.Label, Line = link.Line };
                        if (!graph.AddEdge(edge)) return;
                    }
                }
                sources = targets;
            }
        }

        /// <summary>Reads nodes joined by <c>&amp;</c>. Each of them gets the links before and after.</summary>
        private List<int>? ReadNodes()
        {
            var nodes = new List<int>();
            while (true)
            {
                if (ReadNode() is not { } node) return null;
                nodes.Add(node);
                var end = _at;
                SkipSpaces();
                if (Peek() != '&')
                {
                    _at = end;
                    return nodes;
                }
                _at++;
            }
        }

        private int? ReadNode()
        {
            SkipSpaces();
            var id = ReadIdentifier();
            if (id == "") return null;
            var (shape, label, missing) = Peek() == '@' && Peek(1) == '{' ? ReadNamedShape() : ReadBracketShape();
            if (missing is not null) graph.Warn($"node \"{id}\": label is missing its closing `{missing}`");
            if (graph.AddNode(id, label, shape) is not { } node) return null;

            if (text.AsSpan(_at).StartsWith(":::"))
            {
                var start = _at + 3;
                var end = start;
                while (end < text.Length && (text[end] == '-' ? 1 : Labels.IdentifierLength(text, end)) is > 0 and var length) end += length;
                // In A:::hot-->B the dashes are the link.
                while (end > start && text[end - 1] == '-') end--;
                if (end > start)
                {
                    graph.AddClasses(node, [text[start..end]]);
                    _at = end;
                }
            }
            return node;
        }

        private string ReadIdentifier()
        {
            var start = _at;
            while (true)
            {
                // A dash belongs to the name only when the name goes on, otherwise it starts a link.
                var length = Labels.IdentifierLength(text, _at);
                if (length == 0 && Peek() == '-' && Labels.IdentifierLength(text, _at + 1) > 0) length = 1;
                if (length == 0) return text[start.._at];
                _at += length;
            }
        }

        private (Shape Shape, string? Label, string? Missing) ReadBracketShape()
        {
            var (shape, open, close) = (Peek(), Peek(1)) switch
            {
                ('[', '[') => (Shape.Rectangle, 2, "]]"),
                ('[', '(') => (Shape.Round, 2, ")]"),
                ('[', _) => (Shape.Rectangle, 1, "]"),
                ('(', '(') => (Shape.Round, 2, "))"),
                ('(', '[') => (Shape.Round, 2, "])"),
                ('(', _) => (Shape.Round, 1, ")"),
                ('{', '{') => (Shape.Diamond, 2, "}}"),
                ('{', _) => (Shape.Diamond, 1, "}"),
                ('>', _) => (Shape.Rectangle, 1, "]"),
                _ => (Shape.Rectangle, 0, ""),
            };
            if (open == 0) return (shape, null, null);
            _at += open;
            var start = _at;
            SkipSpaces();
            // In a label that starts with a quote, brackets are text until the quote ends.
            var isQuoted = Peek() == '"';
            var inQuotes = false;
            for (_at = start; _at < text.Length; _at++)
            {
                if (isQuoted && text[_at] == '"') inQuotes = !inQuotes;
                else if (!inQuotes && string.CompareOrdinal(text, _at, close, 0, close.Length) == 0)
                {
                    var label = Labels.Clean(text[start.._at]);
                    _at += close.Length;
                    return (shape, label, null);
                }
            }
            return (shape, Labels.Clean(text[start..]), close);
        }

        /// <summary>Reads <c>@{shape: cyl, label: "..."}</c>.</summary>
        private (Shape Shape, string? Label, string? Missing) ReadNamedShape()
        {
            _at += 2;
            var start = _at;
            var depth = 0;
            var inQuotes = false;
            for (; _at < text.Length; _at++)
            {
                if (text[_at] == '"') inQuotes = !inQuotes;
                else if (inQuotes) continue;
                else if (text[_at] == '{') depth++;
                else if (text[_at] == '}' && depth-- == 0) break;
            }
            var shape = Shape.Rectangle;
            string? label = null;
            foreach (var pair in Statements.SplitAtCommas(text[start.._at]))
            {
                if (Statements.SplitOnce(pair, ":") is not var (key, value)) continue;
                if (key.Trim().Equals("shape", StringComparison.OrdinalIgnoreCase)) shape = NamedShapes.GetValueOrDefault(value.Trim());
                else if (key.Trim().Equals("label", StringComparison.OrdinalIgnoreCase)) label = Statements.NullIfEmpty(Labels.Clean(value));
            }
            if (_at >= text.Length) return (shape, label, "}");
            _at++;
            return (shape, label, null);
        }

        private static bool IsLinkCharacter(char c) => c is '-' or '.' or '=' or '<' or '>';

        private string ReadOperator()
        {
            var start = _at;
            while (IsLinkCharacter(Peek())) _at++;
            return text[start.._at];
        }

        /// <summary>Reads a link with its label: <c>--&gt;|text|</c> or <c>-- text --&gt;</c>.</summary>
        private Link? ReadLink()
        {
            var left = Head.None;
            if (Peek() is 'o' or 'x' && Peek(1) is '-' or '.' or '=')
            {
                left = Peek() == 'o' ? Head.Circle : Head.Cross;
                _at++;
            }
            var link = ReadOperator();
            if (link == "") return null;
            if (left == Head.None && link.StartsWith('<')) left = Head.Arrow;
            var line = LineOf(link);
            var right = link.Contains('>') ? Head.Arrow : ReadTrailingHead();

            if (Peek() == '|')
            {
                var start = ++_at;
                for (var inQuotes = false; _at < text.Length && (inQuotes || text[_at] != '|'); _at++) if (text[_at] == '"') inQuotes = !inQuotes;
                var label = text[start.._at];
                if (_at < text.Length) _at++;
                return new(left, right, line, Statements.NullIfEmpty(Labels.Clean(label)));
            }
            if (right != Head.None) return new(left, right, line, null);

            var end = _at;
            SkipSpaces();
            var labelStart = _at;
            // The label ends at two link characters; one alone and all in quotes are text.
            while (_at < text.Length && !(IsLinkCharacter(Peek()) && IsLinkCharacter(Peek(1))))
            {
                if (Peek() == '"') _at = text.IndexOf('"', _at + 1) is >= 0 and var close ? close : text.Length - 1;
                _at++;
            }
            if (_at >= text.Length || _at == labelStart || Peek() == '<')
            {
                _at = end;
                return new(left, right, line, null);
            }
            var inner = Labels.Clean(text[labelStart.._at]);
            link = ReadOperator();
            right = link.Contains('>') ? Head.Arrow : ReadTrailingHead();
            return new(left, right, line == LineKind.Solid ? LineOf(link) : line, Statements.NullIfEmpty(inner));
        }

        private static LineKind LineOf(string link) => link.Contains('=') ? LineKind.Thick : link.Contains('.') ? LineKind.Dotted : LineKind.Solid;

        /// <summary>Reads <c>o</c> or <c>x</c> after a link, if it is not the start of a name.</summary>
        private Head ReadTrailingHead()
        {
            if (Peek() is not ('o' or 'x') || Peek(1) is not ('\0' or ' ' or '\t' or '|' or '&' or ';')) return Head.None;
            return text[_at++] == 'o' ? Head.Circle : Head.Cross;
        }
    }
}
