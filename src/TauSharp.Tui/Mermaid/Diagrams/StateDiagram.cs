namespace TauSharp.Tui.Diagrams;

/// <summary><c>stateDiagram</c>: states, transitions, and states with an inside, which are drawn as frames.</summary>
internal static class StateDiagram
{
    /// <summary>An open state with an inside, and its current region when <c>--</c> divided it.</summary>
    private sealed class Frame(int group)
    {
        public int Group => group;
        public int? Region { get; set; }
    }

    public static Drawing? Draw(string source)
    {
        var graph = new Graph();
        var frames = new Stack<Frame>();
        var inNote = false;
        foreach (var statement in Statements.Of(source).Skip(1))
        {
            if (inNote)
            {
                inNote = !statement.Equals("end note", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            var keyword = Statements.FirstWord(statement);
            var rest = statement[keyword.Length..].Trim();
            switch (keyword.ToLowerInvariant())
            {
                case "direction":
                    graph.Direction = Graph.ParseDirection(Statements.FirstWord(rest));
                    break;
                case "note":
                    // A note on one line has no end.
                    inNote = !statement.Contains(':');
                    break;
                case "state" when rest.EndsWith('{'):
                    // The bracket must be closed also when the name can't be read.
                    var name = ReadFrameName(rest[..^1].Trim());
                    if (name is null) graph.Drop(statement);
                    if (graph.AddGroup(name?.Id, name?.Label ?? "", frames.Count, "anon") is not { } group) break;
                    frames.Push(new(group));
                    graph.CurrentGroup = group;
                    break;
                case "state":
                    if (!ReadDeclaration(rest, graph)) graph.Drop(statement);
                    break;
                case "}":
                    frames.TryPop(out _);
                    graph.CurrentGroup = frames.TryPeek(out var outer) ? outer.Region ?? outer.Group : null;
                    break;
                case "--":
                    if (frames.TryPeek(out var frame)) StartRegion(graph, frame, frames.Count);
                    break;
                case "classdef":
                    Statements.AddClassDefinition(rest, graph.ClassDefinitions);
                    break;
                case "class":
                    if (Statements.ClassAssignment(rest) is { } assignment) graph.Assign(assignment);
                    break;
                case "hide" or "scale":
                    break;
                default:
                    if (!(statement.Contains("-->") ? ReadTransitions(statement, graph) : ReadDescription(statement, graph))) graph.Drop(statement);
                    break;
            }
            if (graph.Limit is not null) break;
        }
        return graph.Complete() ? graph.Draw(GroupLayout.Draw(graph)) : null;
    }

    /// <summary>Starts the next region of a frame. At the first divider, what is in the frame moves to a region of its own.</summary>
    private static void StartRegion(Graph graph, Frame frame, int depth)
    {
        if (frame.Region is null && graph.AddGroup(null, "", depth, "region") is { } first)
        {
            for (var i = 0; i < graph.NodeGroups.Count; i++) if (graph.NodeGroups[i] == frame.Group) graph.NodeGroups[i] = first;
            foreach (var (index, group) in graph.Groups.Index()) if (index != first && group.Parent == frame.Group) group.Parent = first;
        }
        graph.CurrentGroup = frame.Group;
        frame.Region = graph.AddGroup(null, "", depth, "region");
        graph.CurrentGroup = frame.Region ?? frame.Group;
    }

    /// <summary>Reads what is after a quoted label: <c>as id</c>. Without an id, the label is the id.</summary>
    private static (string Label, string Id, string[] Classes)? ReadQuotedName(string text)
    {
        var close = text.IndexOf('"', 1);
        if (close < 0) return null;
        var label = text[1..close];
        var rest = text[(close + 1)..].Trim();
        var (id, classes) = Statements.TakeTags(rest.StartsWith("as", StringComparison.Ordinal) ? rest[2..].Trim() : label);
        return (Labels.DecodeEntities(label), id, classes);
    }

    private static (string Id, string Label)? ReadFrameName(string text)
    {
        if (text.StartsWith('"')) return ReadQuotedName(text) is ({ } label, not "" and var id, _) ? (id, label) : null;
        var name = Statements.TakeTags(text.Split("<<")[0].Trim()).Id;
        return name == "" || Statements.HasWhiteSpace(name) ? null : (name, name);
    }

    /// <summary>Reads <c>"Label" as id</c> or <c>id &lt;&lt;choice&gt;&gt;</c>.</summary>
    private static bool ReadDeclaration(string text, Graph graph)
    {
        if (text == "") return true;
        int? node;
        string[] classes;
        if (text.StartsWith('"'))
        {
            if (ReadQuotedName(text) is not var (label, quotedId, quotedClasses)) return false;
            node = graph.LabelNode(quotedId, label);
            classes = quotedClasses;
        }
        else
        {
            var stereotype = Statements.SplitOnce(text, "<<");
            (var id, classes) = Statements.TakeTags(stereotype is null ? text : stereotype.Value.Head.Trim());
            if (id == "" || Statements.HasWhiteSpace(id)) return false;
            var isChoice = stereotype is var (_, kind) && (kind.EndsWith(">>", StringComparison.Ordinal) ? kind[..^2] : kind).Trim() == "choice";
            node = graph.AddNode(id, stereotype is null ? null : id, isChoice ? Shape.Diamond : Shape.Round);
        }
        if (node is null) return false;
        graph.AddClasses(node.Value, classes);
        return true;
    }

    /// <summary>Reads <c>A --> B: label</c> or a chain <c>A --> B --> C</c>.</summary>
    private static bool ReadTransitions(string statement, Graph graph)
    {
        int? previous = null;
        while (Statements.SplitOnce(statement, "-->") is var (left, right))
        {
            var (fromId, fromClasses) = Statements.TakeTags(left.TrimEnd().TrimEnd('-').Trim());
            // Inside a chain the previous target is the source.
            if (fromId == "" == previous is null) return false;
            var source = previous ?? AddEnd(graph, fromId, "start");
            if (source is null) return false;
            if (previous is null) graph.AddClasses(source.Value, fromClasses);

            // After the colon everything is the label, also arrows.
            var arrow = right.IndexOf("-->", StringComparison.Ordinal);
            var (target, label, rest) = Statements.SplitAtColon(right) is var (head, text) && (arrow < 0 || head.Length < arrow)
                ? (head, Statements.NullIfEmpty(Labels.DecodeEntities(text.Trim())), "")
                : arrow < 0 ? (right, null, "") : (right[..arrow], null, right[arrow..]);
            var (toId, toClasses) = Statements.TakeTags(target.TrimStart().TrimStart('>').TrimEnd().TrimEnd('-').Trim());
            if (toId == "" || AddEnd(graph, toId, "end") is not { } to) return false;
            graph.AddClasses(to, toClasses);
            if (!graph.AddEdge(new(source.Value, to) { Label = label, ToHead = Head.Arrow })) return true;
            previous = to;
            statement = rest;
        }
        return true;
    }

    /// <summary>Adds the state at an end of a transition. <c>[*]</c> is the start or the end of the frame that it is in.</summary>
    private static int? AddEnd(Graph graph, string id, string side) =>
        id == "[*]" ? graph.AddNode($"[*]{side} {graph.CurrentGroup}", "●", Shape.Round) : graph.AddNode(id, null, Shape.Round);

    /// <summary>Reads <c>id: description</c> or a name. More descriptions for the same state are added up.</summary>
    private static bool ReadDescription(string statement, Graph graph)
    {
        var split = Statements.SplitAtColon(statement);
        var (id, classes) = Statements.TakeTags((split?.Head ?? statement).Trim());
        if (id == "" || Statements.HasWhiteSpace(id)) return false;
        int? node;
        if (split is null) node = graph.AddNode(id, null, Shape.Round);
        else
        {
            var text = Labels.DecodeEntities(split.Value.Tail.Trim());
            if (text == "") return false;
            var earlier = graph.Index.TryGetValue(id, out var existing) ? graph.Nodes[existing].Label : id;
            node = graph.LabelNode(id, earlier == id ? text : $"{earlier} {text}");
        }
        if (node is null) return false;
        graph.AddClasses(node.Value, classes);
        return true;
    }
}
