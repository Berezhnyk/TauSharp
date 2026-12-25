namespace TauSharp.Tui.Diagrams;

/// <summary>
/// Ranks are columns, and edges go right. Most boxes are three rows high, so every edge uses the middle row, and edges
/// back go through lanes below the diagram.
/// </summary>
internal sealed class HorizontalLayout : GraphLayout
{
    private const int GapX = 4;
    private const int GapY = 1;

    private readonly int[] _centers;
    /// <summary>The edge skips ranks, and no box is in its way.</summary>
    private readonly bool[] _isStraight;
    /// <summary>Labels in lanes wait until all edges are drawn, to find a place without crossings.</summary>
    private readonly List<(string Text, int Y, int Start, int End)> _laneLabels = [];

    public HorizontalLayout(Graph graph, BoxContent[] contents) : base(graph, contents)
    {
        _centers = GraphRanks.Positions(Rows, [.. BoxHeights.Select((height, node) => height + LoopHeights[node])], GapY, graph.Edges, Ranks);
        _isStraight = new bool[graph.Edges.Count];
    }

    private int Top(int node) => Math.Max(0, _centers[node] - (BoxHeights[node] + LoopHeights[node]) / 2);

    protected override void Place()
    {
        var edges = Graph.Edges;
        // Edges back end below their target; a straight edge through that cell would seem to end there too.
        var headRows = edges.Where(edge => Ranks[edge.To] < Ranks[edge.From]).Select(edge => Top(edge.To) + BoxHeights[edge.To]).ToHashSet();
        for (var i = 0; i < edges.Count; i++)
        {
            var row = _centers[edges[i].To];
            _isStraight[i] = IsSkip(edges[i]) && !headRows.Contains(row) && !Enumerable.Range(0, Graph.Nodes.Count)
                .Any(node => IsBetween(node, edges[i]) && Math.Abs(_centers[node] - row) <= (BoxHeights[node] + LoopHeights[node]) / 2);
        }

        var x = 0;
        for (var rank = 0; rank <= LastRank; rank++)
        {
            foreach (var node in Rows[rank]) Boxes[node] = new(x, Top(node), BoxWidths[node], BoxHeights[node], rank);
            x += Rows[rank].Max(node => BoxWidths[node]);
            RankEnds[rank] = x;
            // Only labels of edges that leave this rank need the space after it.
            var labels = edges.Where((edge, i) => Ranks[edge.From] == rank && (IsForward(edge) || _isStraight[i])).Select(LabelsWidth).DefaultIfEmpty().Max();
            if (rank < LastRank) x += Math.Max(Math.Max(GapX, labels + 3), AssignTracks(rank) + 1);
        }
        CanvasWidth = x + Rows[LastRank].Max(node => LoopLabelWidths[node] > 0 ? 2 + LoopLabelWidths[node] : 0);
        CanvasHeight = Boxes.Select((box, node) => box.Bottom + 1 + LoopHeights[node]).Max();

        var lanes = Enumerable.Range(0, edges.Count).Where(i => !edges[i].IsLoop && !IsForward(edges[i]) && !_isStraight[i])
            .Select(i => RunBetween(i, Boxes[edges[i].From].CenterX, Boxes[edges[i].To].CenterX, edges[i].FullText is not null)).ToList();
        if (lanes.Count == 0) return;
        FirstLane = CanvasHeight + 1;
        CanvasHeight = FirstLane + Tracks.Assign(lanes, EdgeLanes, shortestFirst: true);
    }

    private static int LabelsWidth(Edge edge) =>
        (edge.Label is null ? 0 : LabelWidth(edge.Label))
        + (edge.FromCardinality is null ? 0 : Labels.Width(edge.FromCardinality) + 1)
        + (edge.ToCardinality is null ? 0 : Labels.Width(edge.ToCardinality) + 1);

    private int AssignTracks(int rank) => Tracks.Assign(
        Enumerable.Range(0, Graph.Edges.Count)
            .Where(i => Graph.Edges[i] is var edge && Ranks[edge.From] == rank && (_isStraight[i] || IsForward(edge) && _centers[edge.From] != _centers[edge.To]))
            .Select(i => RunBetween(i, _centers[Graph.Edges[i].From], _centers[Graph.Edges[i].To])),
        EdgeTracks);

    protected override void Route(Canvas canvas, Edge edge, int index)
    {
        var (from, to) = (Boxes[edge.From], Boxes[edge.To]);
        if (!IsForward(edge) && !_isStraight[index])
        {
            RouteThroughLane(canvas, edge, from, to, FirstLane + EdgeLanes[index]);
            return;
        }

        var (start, end, track, headColumn) = (from.CenterY, to.CenterY, RankEnds[from.Rank] + EdgeTracks[index], to.X - 1);
        DrawTail(canvas, from.Right, start, edge.FromHead, "◄", Sides.Right);
        canvas.HorizontalLine(start, from.Right, track);
        if (start != end) canvas.VerticalLine(track, start, end);
        canvas.HorizontalLine(end, track, headColumn);
        DrawHead(canvas, headColumn, end, edge.ToHead, "▶", Sides.Right);

        var labelRow = Math.Max(0, end - 1);
        if (!IsForward(edge))
        {
            DrawLabel(canvas, edge.FullText, track + 1, labelRow);
            return;
        }
        DrawLabel(canvas, edge.Label, track + 1, labelRow);
        DrawLabel(canvas, edge.FromCardinality, from.Right + 1, Math.Max(0, start - 1));
        if (edge.ToCardinality is { } text) DrawLabel(canvas, text, Math.Max(0, headColumn - Labels.Width(text)), labelRow);
    }

    /// <summary>Out at the bottom, along a lane below the diagram, and in at the bottom.</summary>
    private void RouteThroughLane(Canvas canvas, Edge edge, Box from, Box to, int lane)
    {
        DrawTail(canvas, from.CenterX, from.Bottom, edge.FromHead, "▲", Sides.Down);
        canvas.VerticalLine(from.CenterX, from.Bottom, lane);
        canvas.HorizontalLine(lane, from.CenterX, to.CenterX);
        canvas.VerticalLine(to.CenterX, lane, to.Bottom + 1);
        DrawHead(canvas, to.CenterX, to.Bottom + 1, edge.ToHead, "▲", Sides.Down);
        if (edge.FullText is { } label)
            _laneLabels.Add(($" {Labels.Fit(label, Labels.MaxEdgeLabel)} ", lane, Math.Min(from.CenterX, to.CenterX), Math.Max(from.CenterX, to.CenterX)));
    }

    protected override void FinishRoutes(Canvas canvas)
    {
        foreach (var (text, y, start, end) in _laneLabels)
        {
            var width = Labels.Width(text);
            var (first, last) = (start + 1, end - 1 - width);
            if (last < first) continue;
            // In the middle, or at the nearest place without a crossing.
            var middle = Math.Clamp((start + end) / 2 - width / 2, first, last);
            var x = middle;
            for (var distance = 0; middle - distance >= first || middle + distance <= last; distance++)
            {
                if (middle - distance >= first && canvas.IsFree(middle - distance, y, width, Sides.Vertical)) x = middle - distance;
                else if (middle + distance <= last && canvas.IsFree(middle + distance, y, width, Sides.Vertical)) x = middle + distance;
                else continue;
                break;
            }
            canvas.TextOverLines(text, x, y, MermaidRole.EdgeLabel);
        }
    }
}
