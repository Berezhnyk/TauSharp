namespace TauSharp.Tui.Diagrams;

/// <summary><c>classDiagram</c>: classes with a title, attributes and methods, and the relations between them.</summary>
internal static class ClassDiagram
{
    private const int Title = 0, Attributes = 1, Methods = 2;

    // Longer operators first.
    private static readonly (string Text, Head From, Head To, LineKind Line)[] Relations =
    [
        ("<|--", Head.Triangle, Head.None, LineKind.Solid),
        ("--|>", Head.None, Head.Triangle, LineKind.Solid),
        ("<|..", Head.Triangle, Head.None, LineKind.Dotted),
        ("..|>", Head.None, Head.Triangle, LineKind.Dotted),
        ("*--", Head.FilledDiamond, Head.None, LineKind.Solid),
        ("--*", Head.None, Head.FilledDiamond, LineKind.Solid),
        ("o--", Head.OpenDiamond, Head.None, LineKind.Solid),
        ("--o", Head.None, Head.OpenDiamond, LineKind.Solid),
        ("<--", Head.Arrow, Head.None, LineKind.Solid),
        ("-->", Head.None, Head.Arrow, LineKind.Solid),
        ("<..", Head.Arrow, Head.None, LineKind.Dotted),
        ("..>", Head.None, Head.Arrow, LineKind.Dotted),
        ("--", Head.None, Head.None, LineKind.Solid),
        ("..", Head.None, Head.None, LineKind.Dotted),
    ];

    public static Drawing? Draw(string source)
    {
        var graph = new Graph();
        // Inside of { }, statements are members. They have no class when its name could not be read.
        var inBody = false;
        Node? body = null;
        foreach (var statement in Statements.Of(source).Skip(1))
        {
            if (inBody)
            {
                if (statement == "}") inBody = false;
                else if (body is not null) AddMember(body, statement);
                continue;
            }
            var keyword = Statements.FirstWord(statement);
            var rest = statement[keyword.Length..].Trim();
            switch (keyword.ToLowerInvariant())
            {
                case "direction":
                    graph.Direction = Graph.ParseDirection(Statements.FirstWord(rest));
                    break;
                case "classdef":
                    Statements.AddClassDefinition(rest, graph.ClassDefinitions);
                    break;
                case "note" or "callback" or "style" or "namespace" or "}":
                    break;
                case "link" or "click":
                    if (Statements.Href(rest) is { } link) graph.Link(link);
                    break;
                case "cssclass":
                    if (Statements.ClassAssignment(rest.Replace("\"", "")) is { } assignment) graph.Assign(assignment);
                    else graph.Drop(statement);
                    break;
                case "class":
                    inBody = rest.EndsWith('{');
                    if (!ReadClass(inBody ? rest[..^1].Trim() : rest, graph, inBody, out body)) graph.Drop(statement);
                    break;
                default:
                    if (!(statement.StartsWith("<<", StringComparison.Ordinal) ? ReadAnnotation(statement, graph)
                        : ReadRelation(statement, graph) || ReadMember(statement, graph))) graph.Drop(statement);
                    break;
            }
            if (graph.Limit is not null) break;
        }
        return graph.Complete() ? graph.Draw(GraphLayout.Draw(graph)) : null;
    }

    /// <summary>Adds a class if it is new. Returns null when there are too many.</summary>
    private static int? Declare(string token, Graph graph)
    {
        var (id, classes) = Statements.TakeTags(token);
        if (graph.AddNode(id, null, Shape.Rectangle) is not { } node) return null;
        graph.Nodes[node].Sections ??= [[Labels.ShowGenerics(id)], [], []];
        graph.AddClasses(node, classes);
        return node;
    }

    private static bool ReadClass(string name, Graph graph, bool hasBody, out Node? node)
    {
        node = null;
        (name, var label) = TakeLabel(name);
        if (Statements.HasWhiteSpace(name))
        {
            // Names have no spaces, so this is "class A,B tag".
            if (hasBody || Statements.ClassAssignment(name) is not { } assignment) return false;
            graph.Assign(assignment);
            return true;
        }
        if (name == "") return false;
        if (Declare(name, graph) is not { } index) return true;
        node = graph.Nodes[index];
        if (label is not null)
        {
            node.Label = label;
            // An annotation may be above the name.
            node.Sections![Title][^1] = label;
        }
        return true;
    }

    /// <summary>Takes the label from <c>A["Label"]:::tag</c>.</summary>
    private static (string Name, string? Label) TakeLabel(string text)
    {
        var open = text.Length > 0 ? text.IndexOf('[', 1) : -1;
        var close = text.EndsWith(']') ? text.Length - 1 : text.LastIndexOf("]:::", StringComparison.Ordinal);
        if (open < 0 || close <= open + 1 || Statements.HasWhiteSpace(text[..open]) || Statements.HasWhiteSpace(text[close..])) return (text, null);
        return (text[..open] + text[(close + 1)..], Statements.NullIfEmpty(Labels.Clean(text[(open + 1)..close])));
    }

    private static bool ReadAnnotation(string statement, Graph graph)
    {
        if (Statements.SplitOnce(statement[2..], ">>") is not var (annotation, name)) return false;
        name = name.Trim();
        if (name == "" || Statements.HasWhiteSpace(name)) return false;
        if (Declare(name, graph) is { } node) Annotate(graph.Nodes[node], annotation);
        return true;
    }

    private static void Annotate(Node node, string annotation) => node.Sections![Title] = [$"«{annotation.Trim()}»", Labels.ShowGenerics(node.Label)];

    /// <summary>Reads <c>Class : member</c>.</summary>
    private static bool ReadMember(string statement, Graph graph)
    {
        if (Statements.SplitAtColon(statement) is not var (id, member)) return false;
        (id, member) = (id.Trim(), member.Trim());
        if (id == "" || member == "" || Statements.HasWhiteSpace(id)) return false;
        if (Declare(id, graph) is { } node) AddMember(graph.Nodes[node], member);
        return true;
    }

    private static void AddMember(Node node, string member)
    {
        if (member.StartsWith("<<", StringComparison.Ordinal))
        {
            if (Statements.SplitOnce(member[2..], ">>") is var (annotation, _)) Annotate(node, annotation);
            return;
        }
        member = Labels.DecodeEntities(Labels.ShowGenerics(member));
        AddRow(node.Sections![member.Contains('(') ? Methods : Attributes], member);
    }

    /// <summary>Adds a row to a compartment, up to a limit.</summary>
    public static void AddRow(List<string> section, string row)
    {
        if (section.Count <= Graph.MaxMembers) section.Add(section.Count == Graph.MaxMembers ? "…" : row);
    }

    /// <summary>Reads <c>A "1" --> "*" B : label</c>.</summary>
    private static bool ReadRelation(string statement, Graph graph)
    {
        if (FindRelation(statement) is not var (at, relation)) return false;
        var (from, fromCardinality) = TakeCardinalityAtEnd(statement[..at].Trim());
        var (right, toCardinality) = TakeCardinalityAtStart(statement[(at + relation.Text.Length)..].Trim());
        var split = Statements.SplitAtColon(right);
        var to = (split?.Head ?? right).Trim();
        if (from == "" || to == "" || Statements.HasWhiteSpace(from) || Statements.HasWhiteSpace(to)) return false;
        if (Declare(from, graph) is not { } source || Declare(to, graph) is not { } target) return true;
        graph.AddEdge(new(source, target)
        {
            Label = split is var (_, label) ? Statements.NullIfEmpty(Labels.DecodeEntities(label.Trim())) : null,
            FromCardinality = Statements.NullIfEmpty(fromCardinality),
            ToCardinality = Statements.NullIfEmpty(toCardinality),
            FromHead = relation.From,
            ToHead = relation.To,
            Line = relation.Line,
        });
        return true;
    }

    private static (int At, (string Text, Head From, Head To, LineKind Line) Relation)? FindRelation(string statement)
    {
        // The dots in a cardinality such as "0..*" are not a relation.
        var isQuoted = Statements.QuoteMask(statement);
        for (var at = 0; at < statement.Length; at++)
        {
            if (isQuoted[at]) continue;
            foreach (var relation in Relations)
            {
                if (string.CompareOrdinal(statement, at, relation.Text, 0, relation.Text.Length) != 0) continue;
                // An "o" may be a part of a name.
                if (relation.Text.StartsWith('o') && Labels.IdentifierEndsAt(statement, at)) continue;
                if (relation.Text.EndsWith('o') && Labels.IdentifierLength(statement, at + relation.Text.Length) > 0) continue;
                return (at, relation);
            }
        }
        return null;
    }

    private static (string Name, string Cardinality) TakeCardinalityAtEnd(string text)
    {
        if (!text.EndsWith('"') || text.Length < 2 || text.LastIndexOf('"', text.Length - 2) is not (>= 0 and var open)) return (text, "");
        return (text[..open].TrimEnd(), text[(open + 1)..^1]);
    }

    private static (string Name, string Cardinality) TakeCardinalityAtStart(string text)
    {
        if (!text.StartsWith('"') || text.IndexOf('"', 1) is not (>= 0 and var close)) return (text, "");
        return (text[(close + 1)..].TrimStart(), text[1..close]);
    }
}
