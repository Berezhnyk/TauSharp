namespace TauSharp.Tui.Diagrams;

/// <summary>
/// Lays out nodes in ranks along the flow, and routes the edges between them. Edges to the next rank share rows ("tracks")
/// between the ranks; the others run around the diagram in lanes. Diagrams that flow up or left are laid out down or right
/// and turned at the end.
/// </summary>
internal abstract class GraphLayout
{
    protected const int NoColumn = -1;

    protected Graph Graph { get; }
    protected BoxContent[] Contents { get; }
    protected int[] Ranks { get; }
    /// <summary>The nodes of each rank in order.</summary>
    protected int[][] Rows { get; }
    protected int LastRank => Rows.Length - 1;

    protected int[] BoxWidths { get; }
    protected int[] BoxHeights { get; }
    /// <summary>Rows below a box for the loop of an edge to itself.</summary>
    protected int[] LoopHeights { get; }
    protected int[] LoopLabelWidths { get; }

    protected Box[] Boxes { get; }
    protected int CanvasWidth { get; set; }
    protected int CanvasHeight { get; set; }
    /// <summary>Where the space after each rank begins.</summary>
    protected int[] RankEnds { get; }
    /// <summary>The track of each edge in the space after its rank.</summary>
    protected int[] EdgeTracks { get; }
    /// <summary>The lane of each edge that runs around the diagram.</summary>
    protected int[] EdgeLanes { get; }
    /// <summary>Where the first lane is.</summary>
    protected int FirstLane { get; set; }

    protected GraphLayout(Graph graph, BoxContent[] contents)
    {
        (Graph, Contents) = (graph, contents);
        var count = graph.Nodes.Count;
        MergeParallelLabels(graph.Edges);

        Ranks = GraphRanks.Compute(count, graph.Edges);
        var rows = new List<int>[Ranks.Max() + 1];
        for (var i = 0; i < rows.Length; i++) rows[i] = [];
        for (var node = 0; node < count; node++) rows[Ranks[node]].Add(node);
        Rows = [.. rows.Select(row => row.ToArray())];
        GraphRanks.Order(Rows, graph.Edges, Ranks);

        // Edges leave for a lane at the end of a rank, so their nodes go last. Others there would be cut through.
        var usesLane = new bool[count];
        foreach (var edge in graph.Edges)
            if (!edge.IsLoop && !IsForward(edge) && !IsLocalReturn(edge)) usesLane[edge.From] = usesLane[edge.To] = true;
        for (var i = 0; i < Rows.Length; i++) Rows[i] = [.. Rows[i].OrderBy(node => usesLane[node])];

        LoopHeights = new int[count];
        LoopLabelWidths = new int[count];
        foreach (var edge in graph.Edges)
        {
            if (!edge.IsLoop) continue;
            LoopHeights[edge.From] = 2;
            if (edge.FullText is { } text) LoopLabelWidths[edge.From] = Math.Max(LoopLabelWidths[edge.From], LabelWidth(text));
        }
        BoxWidths = [.. contents.Select((content, node) => Math.Max(LoopHeights[node] > 0 ? 7 : 0, WidthOf(content, graph.Nodes[node].Label)))];
        BoxHeights = [.. contents.Select(HeightOf)];

        Boxes = new Box[count];
        RankEnds = new int[Rows.Length];
        EdgeTracks = new int[graph.Edges.Count];
        EdgeLanes = new int[graph.Edges.Count];
    }

    /// <summary>Draws a graph without groups. Returns null when it is empty or too large.</summary>
    public static Canvas? Draw(Graph graph) =>
        Orient(DrawUnoriented(graph, [.. graph.Nodes.Select(node => node.Sections is null ? TextContent(node) : new BoxContent(Sections: node.Sections))]), graph);

    public static BoxContent TextContent(Node node) => new(Labels.Wrap(node.Label, Labels.WrapWidth, Labels.MaxLines));

    public static Canvas? DrawUnoriented(Graph graph, BoxContent[] contents)
    {
        if (graph.Nodes.Count == 0) return null;
        GraphLayout layout = graph.Direction is Direction.Down or Direction.Up ? new VerticalLayout(graph, contents) : new HorizontalLayout(graph, contents);
        return layout.Draw();
    }

    public static Canvas? Orient(Canvas? canvas, Graph graph)
    {
        if (graph.Direction == Direction.Up) canvas?.FlipVertically();
        else if (graph.Direction == Direction.Left) canvas?.FlipHorizontally();
        return canvas;
    }

    /// <summary>Edges between the same nodes are drawn on the same cells, so the first one gets all labels.</summary>
    private static void MergeParallelLabels(List<Edge> edges)
    {
        var firsts = new Dictionary<(int, int), Edge>();
        foreach (var edge in edges)
        {
            if (edge.IsLoop || firsts.TryAdd((edge.From, edge.To), edge) || edge.Label is null) continue;
            var first = firsts[(edge.From, edge.To)];
            first.Label = first.Label is null ? edge.Label : $"{first.Label} / {edge.Label}";
            edge.Label = null;
        }
    }

    private static int WidthOf(BoxContent content, string label)
    {
        if (content.Inner is { } inner) return Math.Max(inner.Width + 2, Labels.Width(Labels.Fit(label, Labels.WrapWidth)) + 4);
        var lines = content.Sections?.SelectMany(section => section) ?? content.Lines!;
        return Math.Max(1, lines.Select(Labels.Width).DefaultIfEmpty().Max()) + BoxDrawing.Frame;
    }

    private static int HeightOf(BoxContent content) =>
        content.Inner is { } inner ? inner.Height + 2
        : content.Sections is { } sections ? sections.Sum(section => section.Count) + Math.Max(0, sections.Count(section => section.Count > 0) - 1) + 2
        : content.Lines!.Count + 2;

    protected static int LabelWidth(string text) => Math.Min(Labels.Width(text), Labels.MaxEdgeLabel);

    /// <summary>The edge goes to the next rank.</summary>
    protected bool IsForward(Edge edge) => Ranks[edge.To] == Ranks[edge.From] + 1;
    /// <summary>The edge goes forward over other ranks.</summary>
    protected bool IsSkip(Edge edge) => Ranks[edge.To] > Ranks[edge.From] + 1;
    /// <summary>The edge goes back to the previous rank, and there is room to draw it right there.</summary>
    protected virtual bool IsLocalReturn(Edge edge) => false;

    /// <summary>Whether a box is in a rank between the ends of an edge.</summary>
    protected bool IsBetween(int node, Edge edge) => Ranks[node] > Ranks[edge.From] && Ranks[node] < Ranks[edge.To];

    protected Run RunBetween(int edge, int from, int to, bool hasLabel = false) =>
        new(Math.Min(from, to), Math.Max(from, to), Graph.Edges[edge].From, Graph.Edges[edge].To, edge, hasLabel);

    protected abstract void Place();
    protected abstract void Route(Canvas canvas, Edge edge, int index);
    protected virtual void FinishRoutes(Canvas canvas) { }

    private Canvas? Draw()
    {
        Place();
        if ((long)CanvasWidth * CanvasHeight > Canvas.MaxCells) return null;

        var canvas = new Canvas(CanvasWidth, CanvasHeight);
        var upsideDown = Graph.Direction == Direction.Up;
        for (var i = 0; i < Boxes.Length; i++)
        {
            var node = Graph.Nodes[i];
            canvas.Owner = node.Classes.Count == 0 && node.Href is null ? null : new(node.Classes.Count == 0 ? null : [.. node.Classes], node.Href);
            if (Contents[i].Inner is { } inner) BoxDrawing.DrawFrame(canvas, Boxes[i], node.Label, inner, upsideDown);
            else if (Contents[i].Sections is { } sections) BoxDrawing.DrawSections(canvas, Boxes[i], sections, upsideDown);
            else BoxDrawing.Draw(canvas, Boxes[i], Contents[i].Lines!, node.Shape, upsideDown);
        }
        canvas.Owner = null;

        for (var i = 0; i < Graph.Edges.Count; i++)
        {
            var edge = Graph.Edges[i];
            canvas.Stroke = edge.Line switch { LineKind.Dotted => Strokes.Dotted, LineKind.Thick => Strokes.Thick, _ => Strokes.Solid };
            if (edge.IsLoop) RouteLoop(canvas, edge);
            else Route(canvas, edge, i);
        }
        FinishRoutes(canvas);
        canvas.ResolveLines();
        return canvas;
    }

    /// <summary>Draws the end of an edge next to a box; an edge without a head leaves the cell on the given side.</summary>
    protected static void DrawHead(Canvas canvas, int x, int y, Head head, string arrow, Sides side)
    {
        if (head == Head.None) canvas.AddSides(x, y, side);
        else canvas.Set(x, y, Glyphs.Head(head, arrow), MermaidRole.Edge);
    }

    /// <summary>Lets an edge start at the border of a box.</summary>
    protected static void DrawTail(Canvas canvas, int x, int y, Head head, string arrow, Sides side)
    {
        canvas.Join(x, y, side);
        if (head != Head.None) canvas.Set(x, y, Glyphs.Head(head, arrow), MermaidRole.Edge);
    }

    protected static void DrawLabel(Canvas canvas, string? label, int x, int y)
    {
        if (label is not null) canvas.TextUntilBlocked(Labels.Fit(label, Labels.MaxEdgeLabel), x, y, MermaidRole.EdgeLabel);
    }

    private void RouteLoop(Canvas canvas, Edge edge)
    {
        var box = Boxes[edge.From];
        var (start, end, bottom) = (box.CenterX + 1, box.Right - 1, box.Bottom);
        if (end <= start || bottom + 2 >= canvas.Height) return;
        var glyphs = edge.Line switch { LineKind.Dotted => "╎╌╰╯", LineKind.Thick => "┃━┗┛", _ => "│─╰╯" };
        canvas.Join(start, bottom, Sides.Down);
        canvas.Set(start, bottom + 1, glyphs[..1], MermaidRole.Edge);
        canvas.Set(start, bottom + 2, glyphs[2..3], MermaidRole.Edge);
        for (var x = start + 1; x < end; x++) canvas.Set(x, bottom + 2, glyphs[1..2], MermaidRole.Edge);
        canvas.Set(end, bottom + 2, glyphs[3..], MermaidRole.Edge);
        canvas.Set(end, bottom + 1, Glyphs.Head(edge.ToHead, "▲"), MermaidRole.Edge);
        DrawLabel(canvas, edge.FullText, box.Right + 2, bottom + 1);
    }
}
