namespace TauSharp.Tui.Diagrams;

/// <summary>The part of an edge that runs along other edges and needs a row or column of its own.</summary>
/// <param name="Edge">The index of the edge.</param>
/// <param name="HasLabel">The run carries the label, which would seem to belong to every edge that shares the track.</param>
internal readonly record struct Run(int Start, int End, int From, int To, int Edge, bool HasLabel = false)
{
    /// <summary>Two runs can share a track when they are apart, or when they start or end at the same node.</summary>
    public bool CanShare(Run other) =>
        End + 2 <= other.Start || other.End + 2 <= Start || (From == other.From || To == other.To) && !HasLabel && !other.HasLabel;
}

internal static class Tracks
{
    /// <summary>Packs runs into few parallel tracks, writes the track of each edge, and returns their number.</summary>
    /// <param name="shortestFirst">Gives runs inside of others the inner track, so that their ends cross nothing.</param>
    public static int Assign(IEnumerable<Run> runs, int[] trackOfEdge, int offset = 0, bool shortestFirst = false)
    {
        var tracks = new List<List<Run>>();
        foreach (var run in runs.OrderBy(run => (shortestFirst ? run.End - run.Start : 0, run.Start, run.End, run.From, run.To, run.Edge)))
        {
            var track = tracks.FindIndex(others => others.TrueForAll(run.CanShare));
            if (track < 0)
            {
                track = tracks.Count;
                tracks.Add([]);
            }
            tracks[track].Add(run);
            trackOfEdge[run.Edge] = offset + track;
        }
        return tracks.Count;
    }
}
