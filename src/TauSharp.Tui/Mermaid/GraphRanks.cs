namespace TauSharp.Tui.Diagrams;

/// <summary>Decides which row or column each node goes to, the order there, and the position across the flow.</summary>
internal static class GraphRanks
{
    private const int OrderSweeps = 8;
    private const int PositionSweeps = 10;

    /// <summary>The longest path to each node. Edges that close a cycle don't count.</summary>
    public static int[] Compute(int count, List<Edge> edges)
    {
        var targets = Lists(count);
        var hasSource = new bool[count];
        foreach (var edge in edges)
        {
            if (edge.IsLoop) continue;
            targets[edge.From].Add(edge.To);
            hasSource[edge.To] = true;
        }

        const byte open = 1, done = 2;
        var state = new byte[count];
        var forward = Lists(count);
        var finished = new List<int>(count);
        var stack = new Stack<(int Node, int Next)>();
        // Nodes without a source first, so that ranks grow from natural starts.
        foreach (var start in Enumerable.Range(0, count).OrderBy(node => hasSource[node]))
        {
            if (state[start] != 0) continue;
            state[start] = open;
            stack.Push((start, 0));
            while (stack.TryPop(out var frame))
            {
                var (node, next) = frame;
                if (next == targets[node].Count)
                {
                    state[node] = done;
                    finished.Add(node);
                    continue;
                }
                stack.Push((node, next + 1));
                var target = targets[node][next];
                if (state[target] == open) continue;
                forward[node].Add(target);
                if (state[target] == done) continue;
                state[target] = open;
                stack.Push((target, 0));
            }
        }

        var ranks = new int[count];
        for (var i = finished.Count - 1; i >= 0; i--)
            foreach (var target in forward[finished[i]]) ranks[target] = Math.Max(ranks[target], ranks[finished[i]] + 1);
        return ranks;
    }

    /// <summary>Orders the nodes in each rank so that fewer edges cross: each moves toward the middle of its neighbors.</summary>
    public static void Order(int[][] rows, List<Edge> edges, int[] ranks)
    {
        if (rows.Length < 2 || ranks.Length < 3) return;
        var (sources, targets) = Neighbors(edges, ranks);
        var positions = new int[ranks.Length];
        foreach (var row in rows) Number(row);

        var fewest = CountCrossings(edges, ranks, positions);
        if (fewest == 0) return;
        var best = Copy();
        for (var sweep = 0; sweep < OrderSweeps && fewest > 0; sweep++)
        {
            var isDown = sweep % 2 == 0;
            var neighbors = isDown ? sources : targets;
            for (var i = 1; i < rows.Length; i++)
            {
                var row = rows[isDown ? i : rows.Length - 1 - i];
                int[] sorted = [.. row.OrderBy(node => neighbors[node].Count == 0 ? positions[node] : neighbors[node].Average(other => positions[other]))];
                sorted.CopyTo(row, 0);
                Number(row);
            }
            var crossings = CountCrossings(edges, ranks, positions);
            if (crossings >= fewest) continue;
            fewest = crossings;
            best = Copy();
        }
        best.CopyTo(rows, 0);

        int[][] Copy() => [.. rows.Select(row => row.ToArray())];
        void Number(int[] row)
        {
            for (var i = 0; i < row.Length; i++) positions[row[i]] = i;
        }
    }

    private static int CountCrossings(List<Edge> edges, int[] ranks, int[] positions)
    {
        var adjacent = edges.Where(edge => ranks[edge.To] == ranks[edge.From] + 1)
            .Select(edge => (Rank: ranks[edge.From], From: positions[edge.From], To: positions[edge.To])).ToArray();
        var crossings = 0;
        for (var i = 0; i < adjacent.Length; i++)
        {
            for (var j = i + 1; j < adjacent.Length; j++)
            {
                var (a, b) = (adjacent[i], adjacent[j]);
                if (a.Rank == b.Rank && Math.Sign(a.From - b.From) * Math.Sign(a.To - b.To) < 0) crossings++;
            }
        }
        return crossings;
    }

    /// <summary>
    /// Finds the center of each node across the flow. Nodes move toward the average of their neighbors, but keep their
    /// order and a distance of <paramref name="gap"/>.
    /// </summary>
    public static int[] Positions(int[][] rows, int[] sizes, int gap, List<Edge> edges, int[] ranks)
    {
        var (sources, targets) = Neighbors(edges, ranks);
        var positions = new double[sizes.Length];
        foreach (var row in rows)
        {
            var x = 0.0;
            foreach (var node in row)
            {
                positions[node] = x + sizes[node] / 2.0;
                x += sizes[node] + gap;
            }
        }
        for (var sweep = 0; sweep < PositionSweeps; sweep++)
        {
            var isDown = sweep % 2 == 0;
            for (var i = 0; i < rows.Length; i++) Relax(rows[isDown ? i : rows.Length - 1 - i], isDown ? sources : targets, positions, sizes, gap);
        }
        var start = positions.Select((position, node) => position - sizes[node] / 2.0).DefaultIfEmpty(0).Min();
        return [.. positions.Select(position => Math.Max(0, (int)Math.Floor(position - start + 0.5)))];
    }

    private static void Relax(int[] row, List<int>[] neighbors, double[] positions, int[] sizes, int gap)
    {
        if (row.Length == 0) return;
        // The middle between the tightest rows that respect the order from the left and from the right.
        var wanted = Array.ConvertAll(row, node => neighbors[node].Count == 0 ? positions[node] : neighbors[node].Sum(other => positions[other]) / neighbors[node].Count);
        var left = (double[])wanted.Clone();
        for (var i = 1; i < row.Length; i++) left[i] = Math.Max(wanted[i], left[i - 1] + Half(i - 1) + gap + Half(i));
        var right = (double[])wanted.Clone();
        for (var i = row.Length - 2; i >= 0; i--) right[i] = Math.Min(wanted[i], right[i + 1] - Half(i + 1) - gap - Half(i));
        for (var i = 0; i < row.Length; i++) positions[row[i]] = (left[i] + right[i]) / 2;
        for (var i = 1; i < row.Length; i++) positions[row[i]] = Math.Max(positions[row[i]], positions[row[i - 1]] + Half(i - 1) + gap + Half(i));

        double Half(int i) => sizes[row[i]] / 2.0;
    }

    private static (List<int>[] Sources, List<int>[] Targets) Neighbors(List<Edge> edges, int[] ranks)
    {
        var (sources, targets) = (Lists(ranks.Length), Lists(ranks.Length));
        foreach (var edge in edges)
        {
            if (ranks[edge.To] <= ranks[edge.From]) continue;
            sources[edge.To].Add(edge.From);
            targets[edge.From].Add(edge.To);
        }
        return (sources, targets);
    }

    private static List<int>[] Lists(int count) => [.. Enumerable.Range(0, count).Select(_ => new List<int>())];
}
