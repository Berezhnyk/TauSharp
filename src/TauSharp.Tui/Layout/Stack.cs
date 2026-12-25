namespace TauSharp.Tui;

public enum StackAlign { Stretch, Start, Center, End }

/// <summary>How much room a component gets in a stack.</summary>
/// <param name="Basis">The size before growing and shrinking. By default the size of the content.</param>
/// <param name="Grow">Share of the free space.</param>
/// <param name="Shrink">Share of what is missing, weighted by size.</param>
/// <param name="Visible">Decides from the width and height of the terminal whether the component shows.</param>
public sealed record StackEntry(IComponent Component, int? Basis = null, int Grow = 0, int Shrink = 1, int MinSize = 0, int MaxSize = int.MaxValue, Func<int, int, bool>? Visible = null)
{
    private int Clamp(int size) => Math.Max(MinSize, Math.Min(Math.Max(MinSize, MaxSize), Math.Max(0, size)));

    internal static List<StackEntry> VisibleOf(IReadOnlyList<StackEntry> entries, int width, int height) =>
        [.. entries.Where(entry => entry.Visible?.Invoke(width, height) ?? true)];

    /// <summary>Divides the available size. Null means that there is no limit.</summary>
    internal static int[] Allocate(IReadOnlyList<StackEntry> entries, IReadOnlyList<int> contentSizes, int? available, int gap)
    {
        var sizes = entries.Select((entry, i) => entry.Clamp(entry.Basis ?? contentSizes[i])).ToArray();
        if (available is not { } limit) return sizes;
        var target = Math.Max(0, limit - Math.Max(0, entries.Count - 1) * gap);
        var total = sizes.Sum();
        if (total != target) Distribute(sizes, entries, Math.Abs(target - total), total < target);
        return sizes;
    }

    private static void Distribute(int[] sizes, IReadOnlyList<StackEntry> entries, int remaining, bool grow)
    {
        while (remaining > 0)
        {
            var candidates = Enumerable.Range(0, sizes.Length)
                .Where(i => grow ? entries[i].Grow > 0 && sizes[i] < entries[i].MaxSize : entries[i].Shrink > 0 && sizes[i] > entries[i].MinSize).ToArray();
            if (candidates.Length == 0) return;
            long Weight(int i) => grow ? entries[i].Grow : (long)entries[i].Shrink * Math.Max(1, sizes[i]);
            var totalWeight = candidates.Sum(Weight);
            var amount = remaining;
            foreach (var i in candidates)
            {
                if (remaining <= 0) break;
                var proposed = Math.Max(1, (int)(remaining * Weight(i) / totalWeight));
                var delta = Math.Min(Math.Min(remaining, proposed), grow ? entries[i].MaxSize - sizes[i] : sizes[i] - entries[i].MinSize);
                if (delta <= 0) continue;
                sizes[i] += grow ? delta : -delta;
                remaining -= delta;
            }
            if (remaining == amount) return;
        }
    }
}

/// <summary>
/// Places components next to or below each other. In fullscreen mode, as (part of) the layout root, a stack fills the screen and its
/// entries grow and shrink to fit.
/// </summary>
public abstract class Stack : Container
{
    private readonly List<StackEntry> _entries = [];

    private protected Stack(IEnumerable<StackEntry> children, int gap, StackAlign align)
    {
        (Gap, Align) = (Math.Max(0, gap), align);
        foreach (var entry in children) AddChild(entry);
    }

    public IReadOnlyList<StackEntry> Entries => _entries;
    public int Gap { get; }
    public StackAlign Align { get; }

    public void AddChild(StackEntry entry)
    {
        base.AddChild(entry.Component);
        _entries.Add(entry);
    }

    public override void AddChild(IComponent component) => AddChild(new StackEntry(component));

    public override void InsertChild(int index, IComponent component)
    {
        base.InsertChild(index, component);
        _entries.Insert(index, new(component));
    }

    public override void RemoveChild(IComponent component)
    {
        base.RemoveChild(component);
        var index = _entries.FindIndex(entry => entry.Component == component);
        if (index >= 0) _entries.RemoveAt(index);
    }

    public override void Clear()
    {
        base.Clear();
        _entries.Clear();
    }

    private protected static int WidthOf(IReadOnlyList<string> lines)
    {
        var width = 0;
        for (var i = 0; i < lines.Count; i++) width = Math.Max(width, AnsiText.VisibleWidth(lines[i]));
        return width;
    }
}

/// <summary>Places components below each other.</summary>
public sealed class VStack(IEnumerable<StackEntry> children, int gap = 0, StackAlign align = StackAlign.Stretch) : Stack(children, gap, align)
{
    public VStack(params IEnumerable<IComponent> children) : this(children.Select(child => new StackEntry(child))) { }

    public override IReadOnlyList<string> Render(int width)
    {
        width = Math.Max(1, width);
        var entries = StackEntry.VisibleOf(Entries, width, int.MaxValue);
        var rendered = entries.ConvertAll(entry => entry.Component.Render(width));
        var sizes = StackEntry.Allocate(entries, rendered.ConvertAll(lines => lines.Count), null, Gap);
        var result = new List<string>();
        for (var i = 0; i < entries.Count; i++)
        {
            for (var gap = 0; i > 0 && gap < Gap; gap++) result.Add("");
            for (var row = 0; row < sizes[i]; row++) result.Add(row < rendered[i].Count ? rendered[i][row] : "");
        }
        return result;
    }
}

/// <summary>Places components next to each other.</summary>
public sealed class HStack(IEnumerable<StackEntry> children, int gap = 0, StackAlign align = StackAlign.Stretch) : Stack(children, gap, align)
{
    public HStack(params IEnumerable<IComponent> children) : this(children.Select(child => new StackEntry(child))) { }

    public override IReadOnlyList<string> Render(int width)
    {
        width = Math.Max(1, width);
        var entries = StackEntry.VisibleOf(Entries, width, int.MaxValue);
        if (entries.Count == 0) return [];
        var widths = StackEntry.Allocate(entries, entries.ConvertAll(entry => WidthOf(entry.Component.Render(width))), width, Gap);
        var rendered = entries.Select((entry, i) => widths[i] == 0 ? [] : entry.Component.Render(widths[i])).ToArray();
        var result = new string[rendered.Max(lines => lines.Count)];
        Array.Fill(result, "");
        var x = 0;
        for (var i = 0; i < rendered.Length; i++)
        {
            var free = result.Length - rendered[i].Count;
            var offset = Align switch { StackAlign.Center => free / 2, StackAlign.End => free, _ => 0 };
            for (var row = 0; row < rendered[i].Count; row++) result[row + offset] = LineComposer.Composite(result[row + offset], rendered[i][row], x, widths[i], width);
            x += widths[i] + Gap;
        }
        return result;
    }
}
