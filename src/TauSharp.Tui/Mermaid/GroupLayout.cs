namespace TauSharp.Tui.Diagrams;

/// <summary>
/// Lays out diagrams with groups. The inside of each group is laid out on its own and becomes a frame outside. An edge
/// belongs to the innermost group with both ends; if an end is in a group further inside, the edge ends at its frame.
/// </summary>
internal sealed class GroupLayout
{
    private readonly record struct Item(bool IsGroup, int Index);

    private readonly Graph _graph;
    // The outermost level has the key -1.
    private readonly ILookup<int, (Item From, Item To, Edge Edge)> _edges;
    private readonly ILookup<int, int> _nodes;
    private readonly ILookup<int, int> _groups;

    private GroupLayout(Graph graph)
    {
        _graph = graph;
        // A node with the name of a group stands for the group.
        var groupOfNode = new Dictionary<int, int>();
        foreach (var (index, group) in graph.Groups.Index()) if (graph.Index.TryGetValue(group.Id, out var node)) groupOfNode[node] = index;

        var edges = new List<(int Level, Item From, Item To, Edge Edge)>();
        var isReferenced = new bool[graph.Groups.Count];
        foreach (var edge in graph.Edges)
        {
            var (from, fromPath) = EndOf(edge.From);
            var (to, toPath) = EndOf(edge.To);
            var shared = 0;
            while (shared < fromPath.Count && shared < toPath.Count && fromPath[shared] == toPath[shared]) shared++;
            if (fromPath.Count > shared) from = new(true, fromPath[shared]);
            if (toPath.Count > shared) to = new(true, toPath[shared]);
            if (from.IsGroup) isReferenced[from.Index] = true;
            if (to.IsGroup) isReferenced[to.Index] = true;
            edges.Add((shared == 0 ? -1 : fromPath[shared - 1], from, to, edge));
        }
        _edges = edges.ToLookup(item => item.Level, item => (item.From, item.To, item.Edge));
        _nodes = Enumerable.Range(0, graph.Nodes.Count).Where(node => !groupOfNode.ContainsKey(node)).ToLookup(node => graph.NodeGroups[node] ?? -1);

        // Empty groups are left out, unless an edge ends there.
        var children = graph.Groups.Index().ToLookup(item => item.Item.Parent ?? -1, item => item.Index);
        var isKept = new bool[graph.Groups.Count];
        foreach (var group in children[-1]) Visit(group);
        _groups = Enumerable.Range(0, graph.Groups.Count).Where(group => isKept[group]).ToLookup(group => graph.Groups[group].Parent ?? -1);

        bool Visit(int group)
        {
            var isNeeded = isReferenced[group] || _nodes[group].Any();
            foreach (var child in children[group]) isNeeded |= Visit(child);
            return isKept[group] = isNeeded;
        }

        (Item Item, List<int> Path) EndOf(int node) =>
            groupOfNode.TryGetValue(node, out var group) ? (new(true, group), PathTo(graph.Groups[group].Parent)) : (new(false, node), PathTo(graph.NodeGroups[node]));

        List<int> PathTo(int? group)
        {
            var path = new List<int>();
            for (; group is { } index; group = graph.Groups[index].Parent) path.Add(index);
            path.Reverse();
            return path;
        }
    }

    public static Canvas? Draw(Graph graph) =>
        graph.Groups.Count == 0 ? GraphLayout.Draw(graph) : GraphLayout.Orient(new GroupLayout(graph).DrawLevel(-1), graph);

    private Canvas? DrawLevel(int level)
    {
        var positions = new Dictionary<Item, int>();
        var nodes = new List<Node>();
        var contents = new List<BoxContent>();
        foreach (var index in _nodes[level])
        {
            positions[new(false, index)] = nodes.Count;
            nodes.Add(_graph.Nodes[index]);
            contents.Add(GraphLayout.TextContent(_graph.Nodes[index]));
        }
        foreach (var index in _groups[level])
        {
            if (DrawLevel(index) is not { } inner) return null;
            positions[new(true, index)] = nodes.Count;
            nodes.Add(new(_graph.Groups[index].Label, Shape.Rectangle));
            contents.Add(new(Inner: inner));
        }
        if (nodes.Count == 0) return new Canvas(1, 1);

        var edges = new List<Edge>();
        foreach (var (from, to, edge) in _edges[level])
            if (positions.TryGetValue(from, out var start) && positions.TryGetValue(to, out var end)) edges.Add(edge with { From = start, To = end });
        return GraphLayout.DrawUnoriented(new() { Direction = _graph.Direction, Nodes = nodes, Edges = edges }, [.. contents]);
    }
}
