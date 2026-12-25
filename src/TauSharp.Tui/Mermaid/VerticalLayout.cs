namespace TauSharp.Tui.Diagrams;

/// <summary>Ranks are rows, and edges go down.</summary>
internal sealed class VerticalLayout : GraphLayout
{
    private const int GapX = 3;
    private const int GapY = 2;

    private readonly int[] _centers;
    private readonly int[] _rankStarts;
    /// <summary>For edges over other ranks: the column where they enter the box from above.</summary>
    private readonly int[] _entries;
    /// <summary>No box is in the way of the entry column, so the edge needs no lane.</summary>
    private readonly bool[] _isStraight;
    /// <summary>For nodes: the column where edges from the previous rank enter, or <see cref="GraphLayout.NoColumn"/> for the center.</summary>
    private readonly int[] _forwardEntries;
    private readonly bool[] _isLabelLeft;
    /// <summary>Ranks with a row above them where edges come in from a lane.</summary>
    private readonly bool[] _hasLaneEntry;

    public VerticalLayout(Graph graph, BoxContent[] contents) : base(graph, contents)
    {
        var sizes = BoxWidths.Select((width, node) => width + (LoopLabelWidths[node] > 0 ? 2 * (LoopLabelWidths[node] + 3) : 0)).ToArray();
        _centers = GraphRanks.Positions(Rows, sizes, GapX, graph.Edges, Ranks);
        _rankStarts = new int[Rows.Length];
        _entries = new int[graph.Edges.Count];
        Array.Fill(_entries, NoColumn);
        _isStraight = new bool[graph.Edges.Count];
        _forwardEntries = new int[graph.Nodes.Count];
        Array.Fill(_forwardEntries, NoColumn);
        _isLabelLeft = new bool[graph.Edges.Count];
        _hasLaneEntry = new bool[Rows.Length];
    }

    protected override bool IsLocalReturn(Edge edge) => Ranks[edge.From] == Ranks[edge.To] + 1;

    private int Left(int node) => Math.Max(0, _centers[node] - BoxWidths[node] / 2);
    private int Right(int node) => Left(node) + BoxWidths[node] - 1;

    protected override void Place()
    {
        var edges = Graph.Edges;
        PlaceEntries();
        for (var i = 0; i < edges.Count; i++)
        {
            if (!IsSkip(edges[i])) continue;
            var entry = _entries[i];
            _isStraight[i] = !Enumerable.Range(0, Graph.Nodes.Count).Any(node => IsBetween(node, edges[i]) && entry >= Left(node) && entry <= Right(node));
            if (!_isStraight[i]) _hasLaneEntry[Ranks[edges[i].To]] = true;
        }

        // Cardinalities need a row each next to the label.
        var gap = edges.Exists(edge => edge.FromCardinality is not null || edge.ToCardinality is not null) ? 3 : GapY;
        var y = 0;
        for (var rank = 0; rank <= LastRank; rank++)
        {
            _rankStarts[rank] = y;
            var height = Rows[rank].Max(node => BoxHeights[node] + LoopHeights[node]);
            foreach (var node in Rows[rank])
                Boxes[node] = new(Left(node), y + (height - BoxHeights[node] - LoopHeights[node]) / 2, BoxWidths[node], BoxHeights[node], rank);
            RankEnds[rank] = y + height;
            if (rank < LastRank) y += height + Math.Max(gap, AssignTracks(rank) + 1);
        }
        CanvasHeight = RankEnds[LastRank];

        var boxesWidth = Boxes.Select((box, node) => box.Right + 1 + (LoopLabelWidths[node] > 0 ? 2 + LoopLabelWidths[node] : 0)).Max();
        CanvasWidth = Math.Max(boxesWidth, edges.Where(edge => !edge.IsLoop).Select(edge => LabelEnd(edge, boxesWidth)).DefaultIfEmpty().Max());

        var lanes = Enumerable.Range(0, edges.Count)
            .Where(i => edges[i] is { IsLoop: false } edge && !IsForward(edge) && !IsLocalReturn(edge) && !_isStraight[i])
            .Select(i => RunBetween(i, Boxes[edges[i].From].CenterY, Boxes[edges[i].To].CenterY, edges[i].FullText is not null)).ToList();
        if (lanes.Count == 0) return;
        FirstLane = CanvasWidth + 1;
        CanvasWidth = FirstLane + Tracks.Assign(lanes, EdgeLanes, shortestFirst: true);
    }

    /// <summary>The columns that an edge needs for its texts.</summary>
    private int LabelEnd(Edge edge, int boxesWidth)
    {
        if (!IsForward(edge))
        {
            if (edge.FullText is not { } text) return 0;
            return IsLocalReturn(edge) ? Boxes[edge.To].CenterX + 2 + LabelWidth(text) : boxesWidth + LabelWidth(text) + 1;
        }
        var end = 0;
        if (edge.Label is not null) end = Boxes[edge.To].CenterX + 2 + LabelWidth(edge.Label);
        if (edge.ToCardinality is not null) end = Math.Max(end, Boxes[edge.To].CenterX + 2 + LabelWidth(edge.ToCardinality));
        if (edge.FromCardinality is not null) end = Math.Max(end, Boxes[edge.From].CenterX + 2 + Labels.Width(edge.FromCardinality));
        return end;
    }

    /// <summary>Gives the edges after a rank their rows and returns the number of rows.</summary>
    private int AssignTracks(int rank)
    {
        var returns = new List<Run>();
        var others = new List<Run>();
        var hasReturn = false;
        for (var i = 0; i < Graph.Edges.Count; i++)
        {
            var edge = Graph.Edges[i];
            var (from, to) = (_centers[edge.From], _centers[edge.To]);
            if (IsLocalReturn(edge) && Ranks[edge.To] == rank)
            {
                hasReturn = true;
                if (Math.Abs(from - to) > 1) returns.Add(RunBetween(i, from, to));
            }
            else if (Ranks[edge.From] != rank) continue;
            else if (IsForward(edge) && Math.Abs(from - to) > 1) others.Add(RunBetween(i, from, to));
            // Edges to a lane share the row of the others that leave the node.
            else if (IsSkip(edge)) others.Add(RunBetween(i, from, _isStraight[i] ? _entries[i] : 1 << 29));
        }
        var tracks = 0;
        if (returns.Count + others.Count > 0)
        {
            // The heads of returning edges are in the first row, their tracks right below, then the edges that go down.
            // As returns are attached beside the center, both directions between two nodes don't cross.
            tracks = hasReturn ? 1 : 0;
            tracks += Tracks.Assign(returns, EdgeTracks, tracks);
            tracks += Tracks.Assign(others, EdgeTracks, tracks);
        }
        return tracks + (_hasLaneEntry[rank + 1] ? 1 : 0);
    }

    /// <summary>
    /// Spreads the edges that enter a box from above: the ones from the previous rank together, and each edge that skips
    /// ranks. If the first come straight down they keep the center, so that chains have no kinks.
    /// </summary>
    private void PlaceEntries()
    {
        var edges = Graph.Edges;
        var skipsTo = edges.Index().Where(item => IsSkip(item.Item)).ToLookup(item => item.Item.To, item => item.Index);
        var forwardTo = edges.Index().Where(item => IsForward(item.Item)).ToLookup(item => item.Item.To, item => item.Index);
        foreach (var target in skipsTo)
        {
            var node = target.Key;
            int[] skips = [.. target];
            int[] forward = [.. forwardTo[node]];
            var (center, left, right) = (_centers[node], Left(node), Right(node));
            var isAligned = forward.Any(i => Math.Abs(_centers[edges[i].From] - center) <= 1);
            var spreadStart = isAligned ? center : left;
            var hasSlot = forward.Length > 0 && !isAligned ? 1 : 0;

            var entries = new List<(int Slot, int LabelWidth, int[] Edges)>();
            if (forward.Length > 0) entries.Add((isAligned ? center : Slot(0), forward.Max(LabelWidthAt), forward));
            for (var i = 0; i < skips.Length; i++) entries.Add((Slot(i + hasSlot), LabelWidthAt(skips[i]), [skips[i]]));

            if (PlaceInOrder(entries, left, right) is { } placed)
            {
                for (var i = 0; i < entries.Count; i++)
                {
                    var isForward = forward.Length > 0 && i == 0;
                    if (isForward) _forwardEntries[node] = placed[i].X;
                    foreach (var edge in entries[i].Edges)
                    {
                        if (!isForward) _entries[edge] = placed[i].X;
                        _isLabelLeft[edge] = placed[i].IsLabelLeft;
                    }
                }
                continue;
            }

            // Too narrow: the edges from the previous rank keep the center, the others go right of their labels or left.
            var labelEnd = forward.Length > 0 ? Math.Max(center, center + 1 + forward.Max(LabelWidthAt)) : NoColumn;
            foreach (var skip in skips)
            {
                var entry = Math.Min(forward.Length > 0 ? labelEnd + 2 : center + 2, right - 1);
                _isLabelLeft[skip] = entry <= Math.Max(center, labelEnd);
                _entries[skip] = _isLabelLeft[skip] ? Math.Max(left + 1, center - 2) : entry;
            }

            int Slot(int index) => spreadStart + (int)Math.Floor((double)((right - spreadStart) * (index + 1)) / (skips.Length + hasSlot + 1) + 0.5);
        }

        // -1 without a label
        int LabelWidthAt(int edge) => Math.Max(edges[edge].Label is { } label ? LabelWidth(label) : -1, edges[edge].ToCardinality is { } text ? LabelWidth(text) : -1);
    }

    /// <summary>
    /// Places entries from left to right, each at its slot or after the label before it. A label goes to the left of its
    /// arrow when only there is room. Returns null when they don't fit.
    /// </summary>
    private static (int X, bool IsLabelLeft)[]? PlaceInOrder(List<(int Slot, int LabelWidth, int[] Edges)> entries, int left, int right)
    {
        var result = new (int X, bool IsLabelLeft)[entries.Count];
        var free = left;
        for (var i = 0; i < entries.Count; i++)
        {
            var x = Math.Max(entries[i].Slot, free);
            if (x > right - 1) return null;
            var next = i + 1 < entries.Count ? entries[i + 1].Slot : int.MaxValue;
            var width = entries[i].LabelWidth;
            var isLeft = width >= 0 && x + width + 2 > next && x - free >= width;
            free = isLeft || width < 0 ? x + 2 : x + width + 2;
            result[i] = (x, isLeft);
        }
        return result;
    }

    protected override void Route(Canvas canvas, Edge edge, int index)
    {
        var (from, to) = (Boxes[edge.From], Boxes[edge.To]);
        var lane = FirstLane + EdgeLanes[index];
        if (IsLocalReturn(edge)) RouteReturn(canvas, edge, from, to, RankEnds[to.Rank] + EdgeTracks[index]);
        else if (IsForward(edge)) RouteForward(canvas, edge, index, from, to, RankEnds[from.Rank] + EdgeTracks[index]);
        else if (IsSkip(edge)) RouteSkip(canvas, edge, index, from, to, RankEnds[from.Rank] + EdgeTracks[index], lane);
        else RouteThroughLane(canvas, edge, from, to, lane);
    }

    private static int LabelStart(int column, string label, bool isLeft) => isLeft ? Math.Max(0, column - LabelWidth(label)) : column + 1;

    private void RouteForward(Canvas canvas, Edge edge, int index, Box from, Box to, int track)
    {
        var end = _forwardEntries[edge.To] == NoColumn ? to.CenterX : _forwardEntries[edge.To];
        // A step of one column looks like a kink.
        var start = Math.Abs(from.CenterX - end) <= 1 ? end : from.CenterX;
        var headRow = to.Y - 1;

        DrawTail(canvas, start, from.Bottom, edge.FromHead, "▲", Sides.Down);
        canvas.VerticalLine(start, from.Bottom, track);
        if (start != end) canvas.HorizontalLine(track, start, end);
        canvas.VerticalLine(end, track, headRow);
        DrawHead(canvas, end, headRow, edge.ToHead, "▼", Sides.Up);

        if (edge.FromCardinality is null && edge.ToCardinality is null)
        {
            if (edge.Label is { } label) DrawLabel(canvas, label, LabelStart(end, label, _isLabelLeft[index]), headRow);
            return;
        }
        // Cardinalities are at their ends, and the label is above the head if there is a row.
        var firstRow = from.Bottom + 1;
        DrawLabel(canvas, edge.FromCardinality, start + 1, firstRow);
        DrawLabel(canvas, edge.ToCardinality, end + 1, headRow);
        if (headRow - 1 > firstRow) DrawLabel(canvas, edge.Label, (headRow - 1 > track ? end : start) + 1, headRow - 1);
        else DrawLabel(canvas, edge.Label, end + 1 + (edge.ToCardinality is null ? 0 : Labels.Width(edge.ToCardinality) + 1), headRow);
    }

    /// <summary>A short edge up, right of the center where the edges down are.</summary>
    private static void RouteReturn(Canvas canvas, Edge edge, Box from, Box to, int track)
    {
        var end = Math.Min(to.Right - 1, to.CenterX + 2);
        var start = Math.Min(from.Right - 1, from.CenterX + 2);
        if (Math.Abs(start - end) <= 1) start = end;
        var headRow = to.Bottom + 1;

        DrawTail(canvas, start, from.Y, edge.FromHead, "▼", Sides.Up);
        if (start == end) canvas.VerticalLine(start, headRow, from.Y);
        else
        {
            canvas.VerticalLine(start, track, from.Y);
            canvas.HorizontalLine(track, start, end);
            canvas.VerticalLine(end, headRow, track);
        }
        DrawHead(canvas, end, headRow, edge.ToHead, "▲", Sides.Down);
        DrawLabel(canvas, edge.FullText, end + 1, headRow);
    }

    /// <summary>Down over other ranks: straight if nothing is in the way, or through a lane and in above the box.</summary>
    private void RouteSkip(Canvas canvas, Edge edge, int index, Box from, Box to, int track, int lane)
    {
        var (start, end, headRow) = (from.CenterX, _entries[index], to.Y - 1);
        DrawTail(canvas, start, from.Bottom, edge.FromHead, "▲", Sides.Down);
        canvas.VerticalLine(start, from.Bottom, track);
        if (_isStraight[index])
        {
            canvas.HorizontalLine(track, start, end);
            canvas.VerticalLine(end, track, headRow);
        }
        else
        {
            var entryRow = _rankStarts[to.Rank] - 2;
            canvas.HorizontalLine(track, start, lane);
            canvas.VerticalLine(lane, track, entryRow);
            canvas.HorizontalLine(entryRow, end, lane);
            canvas.VerticalLine(end, entryRow, headRow);
        }
        DrawHead(canvas, end, headRow, edge.ToHead, "▼", Sides.Down);
        if (edge.FullText is { } label) DrawLabel(canvas, label, LabelStart(end, label, _isLabelLeft[index]), headRow);
    }

    /// <summary>Back over other ranks or within one: out on the right side, along a lane, and in on the right side.</summary>
    private static void RouteThroughLane(Canvas canvas, Edge edge, Box from, Box to, int lane)
    {
        DrawTail(canvas, from.Right, from.CenterY, edge.FromHead, "◄", Sides.Right);
        canvas.HorizontalLine(from.CenterY, from.Right, lane);
        canvas.VerticalLine(lane, from.CenterY, to.CenterY);
        canvas.HorizontalLine(to.CenterY, to.Right + 1, lane);
        DrawHead(canvas, to.Right + 1, to.CenterY, edge.ToHead, "◄", Sides.Right);
        if (edge.FullText is { } label) DrawLabel(canvas, label, Math.Max(0, lane - Labels.Width(label) - 1), Math.Max(0, to.CenterY - 1));
    }
}
