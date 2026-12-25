using System.Text;

namespace TauSharp.Tui.Diagrams;

/// <summary><c>erDiagram</c>: entities with attributes, and relationships with cardinalities.</summary>
internal static class EntityDiagram
{
    private const int Title = 0, Attributes = 1;

    public static Drawing? Draw(string source)
    {
        var graph = new Graph();
        // Inside of { }, statements are attributes. They have no entity when its name could not be read.
        var inBody = false;
        Node? body = null;
        foreach (var statement in Statements.Of(source).Skip(1))
        {
            if (inBody)
            {
                if (statement == "}") inBody = false;
                else if (body is not null) AddAttribute(body, statement);
                continue;
            }
            var split = Statements.SplitOnce(statement, ":");
            var tokens = Tokens(split?.Head ?? statement);
            if (tokens.Exists(token => ReadOperator(token) is not null))
            {
                if (!ReadRelationship(tokens, split?.Tail, graph)) graph.Drop(statement);
            }
            else
            {
                inBody = statement.EndsWith('{');
                var declaration = inBody ? statement[..^1].Trim() : statement;
                var node = Tokens(declaration).Count == 1 ? Declare(declaration, graph) : null;
                body = node is null ? null : graph.Nodes[node.Value];
                if (Tokens(declaration).Count != 1) graph.Drop(statement);
            }
            if (graph.Limit is not null) break;
        }
        return graph.Complete() ? graph.Draw(GraphLayout.Draw(graph)) : null;
    }

    private static bool ReadRelationship(List<string> tokens, string? label, Graph graph)
    {
        if (tokens.Count != 3 || ReadOperator(tokens[1]) is not var (from, to, line)) return false;
        if (Declare(tokens[0], graph) is not { } source || Declare(tokens[2], graph) is not { } target) return false;
        graph.AddEdge(new(source, target)
        {
            Label = label is null ? null : Statements.NullIfEmpty(Labels.Clean(label)),
            FromCardinality = from,
            ToCardinality = to,
            Line = line,
        });
        return true;
    }

    /// <summary>Adds the entity <c>NAME</c>, <c>"Quoted name"</c> or <c>id[Label]</c>, or updates its title.</summary>
    private static int? Declare(string token, Graph graph)
    {
        int? node;
        if (token.StartsWith('"'))
        {
            var label = Labels.Clean(token);
            if (label == "") return null;
            node = graph.AddNode(token, label, Shape.Rectangle);
        }
        else if (Statements.SplitOnce(token, "[") is var (id, alias))
        {
            if (!alias.EndsWith(']')) graph.Warn($"entity \"{id}\": alias is missing its closing `]`");
            var label = Labels.Clean(alias.TrimEnd(']'));
            if (id == "" || label == "") return null;
            node = graph.LabelNode(id, label);
        }
        else node = graph.AddNode(token, null, Shape.Rectangle);

        if (node is not { } index) return null;
        var entity = graph.Nodes[index];
        entity.Sections ??= [[], []];
        entity.Sections[Title] = [Labels.ShowGenerics(entity.Label)];
        return index;
    }

    /// <summary>Adds <c>type name</c>. A comment in quotes is left out.</summary>
    private static void AddAttribute(Node entity, string statement)
    {
        var words = Statements.Words(statement).TakeWhile(word => !word.StartsWith('"')).ToArray();
        if (words.Length > 0) ClassDiagram.AddRow(entity.Sections![Attributes], Labels.DecodeEntities(string.Join(' ', words)));
    }

    /// <summary>Splits at spaces outside of quotes.</summary>
    private static List<string> Tokens(string text)
    {
        var tokens = new List<string>();
        var token = new StringBuilder();
        var inQuotes = false;
        foreach (var c in text)
        {
            if (c == '"') inQuotes = !inQuotes;
            if (inQuotes || !char.IsWhiteSpace(c)) token.Append(c);
            else if (token.Length > 0)
            {
                tokens.Add(token.ToString());
                token.Clear();
            }
        }
        if (token.Length > 0) tokens.Add(token.ToString());
        return tokens;
    }

    /// <summary>Reads two cardinalities around <c>--</c> or <c>..</c>.</summary>
    private static (string From, string To, LineKind Line)? ReadOperator(string token)
    {
        if (token.Length != 6 || token[2..4] is not ("--" or "..")) return null;
        return Cardinality(token[..2]) is { } from && Cardinality(token[4..]) is { } to ? (from, to, token[2] == '-' ? LineKind.Solid : LineKind.Dotted) : null;
    }

    private static string? Cardinality(string token) => token switch
    {
        "|o" or "o|" => "0..1",
        "||" => "1",
        "}o" or "o{" => "*",
        "}|" or "|{" => "1..*",
        _ => null,
    };
}
