namespace TauSharp.Tui.Diagrams;

internal enum Shape { Rectangle, Round, Diamond }
internal enum Head { None, Arrow, Circle, Cross, Triangle, FilledDiamond, OpenDiamond }
internal enum LineKind { Solid, Dotted, Thick }
internal enum Direction { Down, Up, Right, Left }

internal sealed class Node(string label, Shape shape)
{
    public string Label { get; set; } = label;
    public Shape Shape { get; set; } = shape;
    /// <summary>The compartments of a class or an entity: title, attributes, methods. One string for each row.</summary>
    public List<string>[]? Sections { get; set; }
    public List<string> Classes { get; init; } = [];
    public string? Href { get; set; }
}

internal sealed record Edge(int From, int To)
{
    public string? Label { get; set; }
    /// <summary>The cardinality at the start.</summary>
    public string? FromCardinality { get; init; }
    /// <summary>The cardinality at the end.</summary>
    public string? ToCardinality { get; init; }
    public Head FromHead { get; init; }
    public Head ToHead { get; init; }
    public LineKind Line { get; init; }

    public bool IsLoop => From == To;

    /// <summary>All texts in one, for routes without a place for each.</summary>
    public string? FullText => Statements.NullIfEmpty(string.Join(' ', new[] { FromCardinality, Label, ToCardinality }.Where(text => !string.IsNullOrEmpty(text))));
}

/// <summary>A frame around nodes.</summary>
internal sealed class Group(string id, string label, int? parent)
{
    public string Id => id;
    public string Label => label;
    public int? Parent { get; set; } = parent;
}

/// <summary>
/// Nodes and edges, filled by the parsers of flowcharts, states, classes and entities. When a limit is reached, parsing
/// stops and the first part is drawn: a diagram that is still being written never gets smaller again.
/// </summary>
internal sealed class Graph
{
    public const int MaxNodes = 128;
    public const int MaxEdges = 512;
    private const int MaxGroups = 24;
    private const int MaxGroupDepth = 6;
    /// <summary>Attributes or methods listed for each box.</summary>
    public const int MaxMembers = 8;

    private readonly List<string> _warnings = [];
    private readonly List<(string[] Ids, string[] Classes)> _classAssignments = [];
    private readonly List<(string Id, string Url)> _links = [];

    public List<Node> Nodes { get; init; } = [];
    public List<Edge> Edges { get; init; } = [];
    public Dictionary<string, int> Index { get; } = [];
    public List<Group> Groups { get; } = [];
    /// <summary>The innermost group of each node.</summary>
    public List<int?> NodeGroups { get; } = [];
    public int? CurrentGroup { get; set; }
    public Direction Direction { get; set; }
    public Dictionary<string, IReadOnlyDictionary<string, string>> ClassDefinitions { get; } = [];
    public IReadOnlyList<string> Warnings => _warnings;

    /// <summary>The limit that was reached.</summary>
    public string? Limit { get; private set; }

    public static Direction ParseDirection(string token) => token.ToUpperInvariant() switch
    {
        "LR" => Direction.Right,
        "RL" => Direction.Left,
        "BT" => Direction.Up,
        _ => Direction.Down,
    };

    /// <summary>
    /// The index of a node, which is added when it is new. A label replaces the one of an earlier mention.
    /// Returns null when there are too many nodes.
    /// </summary>
    public int? AddNode(string id, string? label, Shape shape)
    {
        if (Index.TryGetValue(id, out var existing))
        {
            if (label is not null) (Nodes[existing].Label, Nodes[existing].Shape) = (label, shape);
            return existing;
        }
        if (Nodes.Count >= MaxNodes)
        {
            Limit ??= $"node cap ({MaxNodes}) reached";
            return null;
        }
        Index[id] = Nodes.Count;
        Nodes.Add(new(label ?? id, shape));
        NodeGroups.Add(CurrentGroup);
        return Nodes.Count - 1;
    }

    /// <summary>Labels a node and keeps its shape.</summary>
    public int? LabelNode(string id, string label)
    {
        if (!Index.TryGetValue(id, out var existing)) return AddNode(id, label, Shape.Round);
        Nodes[existing].Label = label;
        return existing;
    }

    public void AddClasses(int node, IEnumerable<string> classes)
    {
        foreach (var name in classes) if (!Nodes[node].Classes.Contains(name)) Nodes[node].Classes.Add(name);
    }

    public bool AddEdge(Edge edge)
    {
        if (Edges.Count >= MaxEdges)
        {
            Limit ??= $"edge cap ({MaxEdges}) reached";
            return false;
        }
        Edges.Add(edge);
        return true;
    }

    /// <summary>Adds a group in the current one, unless there are too many.</summary>
    public int? AddGroup(string? id, string label, int depth, string idPrefix = "")
    {
        if (Groups.Count >= MaxGroups || depth >= MaxGroupDepth)
        {
            Limit ??= $"subgraph cap ({MaxGroups} groups, depth {MaxGroupDepth}) reached";
            return null;
        }
        Groups.Add(new(id ?? $"{idPrefix} {Groups.Count}", label, CurrentGroup));
        return Groups.Count - 1;
    }

    /// <summary>Classes and links may be written before the nodes they are for, so they wait for <see cref="Complete"/>.</summary>
    public void Assign((string[] Ids, string[] Classes) assignment) => _classAssignments.Add(assignment);
    public void Link((string Id, string Url) link) => _links.Add(link);

    public void Warn(string warning)
    {
        // What fails after a limit was reached is not the author's mistake.
        if (Limit is null) _warnings.Add(warning);
    }

    public void Drop(string statement) => Warn(Statements.Unreadable(statement));

    /// <summary>Finishes parsing. Returns false when there is nothing to draw.</summary>
    public bool Complete()
    {
        foreach (var (ids, classes) in _classAssignments)
            foreach (var id in ids)
                if (Index.TryGetValue(id, out var node)) AddClasses(node, classes);
        foreach (var (id, url) in _links) if (Index.TryGetValue(id, out var node)) Nodes[node].Href = url;
        if (Limit is not null) _warnings.Add($"diagram truncated: {Limit}");
        return Nodes.Count > 0;
    }

    public Drawing? Draw(Canvas? canvas) => canvas is null ? null : new(canvas, Warnings, ClassDefinitions);
}
